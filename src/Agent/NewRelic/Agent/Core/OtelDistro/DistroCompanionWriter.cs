// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Writes, in memory, a companion assembly: a real PE image holding one OTel CallTarget integration type per attributed
/// customer method. The OTel native profiler rewrites each customer method to call its integration type, and each type
/// forwards to the call target (the plugin's <c>DistroCallTarget</c>) with its site index.
/// </summary>
/// <remarks>
/// Each type has the shape the build-time generator emits as C# (<c>IntegrationSourceEmitter</c>) and upstream
/// <c>IntegrationMapper</c> requires, with exactly one <c>OnMethodBegin</c>:
/// <code>
/// public abstract class NrAttr_X
/// {
///     public static CallTargetState OnMethodBegin&lt;TTarget, TArg1..TArgN&gt;(TTarget instance, ref TArg1 arg1, ...)
///         => CallTarget.Begin&lt;NrAttr_X, TTarget, TArg1..TArgN&gt;(SiteIndex, instance, arg1, ...);
///     public static CallTargetReturn OnMethodEnd&lt;TTarget&gt;(TTarget instance, Exception exception, in CallTargetState state)
///     { CallTarget.End(in state, exception); return CallTargetReturn.GetDefault(); }
///     public static CallTargetReturn&lt;TReturn&gt; OnMethodEnd&lt;TTarget, TReturn&gt;(TTarget instance, TReturn returnValue, Exception exception, in CallTargetState state)
///     { CallTarget.End&lt;TReturn&gt;(in state, returnValue, exception); return new CallTargetReturn&lt;TReturn&gt;(returnValue); }
/// }
/// </code>
/// The IL is what the C# compiler produces for that source; <c>SiteIndex</c> is an IL constant. Two things the compiler
/// adds are left out, as nothing reads them: the protected constructor (nothing instantiates the type), and the
/// <c>IsReadOnlyAttribute</c> on the <c>state</c> parameter (it is <c>[in] CallTargetState&amp;</c>, which is all
/// <c>IntegrationMapper</c> checks; C# source compiled against a companion would see <c>ref</c>). The core library
/// reference is the running runtime's own (<c>mscorlib</c> on .NET Framework, <c>System.Private.CoreLib</c> on .NET), which
/// is right because a companion is only ever loaded into the process that wrote it.
/// </remarks>
public static class DistroCompanionWriter
{
    private const string CallTargetNamespace = "OpenTelemetry.AutoInstrumentation.CallTarget";
    private const string BeginMethodName = "Begin";
    private const string EndMethodName = "End";
    private const string OnMethodBeginName = "OnMethodBegin";
    private const string OnMethodEndName = "OnMethodEnd";
    private const TypeAttributes IntegrationTypeAttributes =
        TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.BeforeFieldInit | TypeAttributes.AutoLayout | TypeAttributes.AnsiClass | TypeAttributes.Class;
    private const MethodAttributes IntegrationMethodAttributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;

    private static readonly Version CompanionVersion = new Version(1, 0, 0, 0);

    /// <summary>Writes the companion's PE image.</summary>
    /// <param name="assemblyName">The companion's simple name (see <see cref="DistroAttributeNames.CompanionName"/>); its version is 1.0.0.0.</param>
    /// <param name="types">The integration types, in emit order. Names must be distinct.</param>
    /// <param name="callTarget">The class the integration methods forward to.</param>
    /// <param name="otelAssemblyFullName">The display name of the assembly that defines <c>CallTargetState</c>, <c>CallTargetReturn</c> and <c>CallTargetReturn&lt;T&gt;</c>.</param>
    /// <param name="signer">
    /// Strong-name signs the image with its key; null writes an unsigned image. On .NET Framework a signed companion binds
    /// only to strong-named assemblies, so the call target and OTel assemblies must be strong-named (the plugin and
    /// OpenTelemetry.AutoInstrumentation are).
    /// </param>
    /// <exception cref="ArgumentNullException">An argument or a type is null.</exception>
    /// <exception cref="ArgumentException">Two types have the same name.</exception>
    public static byte[] Write(string assemblyName, IReadOnlyList<DistroCompanionType> types, DistroCallTargetReference callTarget, string otelAssemblyFullName, DistroStrongNameSigner signer)
    {
        if (assemblyName == null)
        {
            throw new ArgumentNullException(nameof(assemblyName));
        }

        if (types == null)
        {
            throw new ArgumentNullException(nameof(types));
        }

        if (callTarget == null)
        {
            throw new ArgumentNullException(nameof(callTarget));
        }

        if (otelAssemblyFullName == null)
        {
            throw new ArgumentNullException(nameof(otelAssemblyFullName));
        }

        var metadata = new MetadataBuilder();
        var references = new References(metadata, callTarget, otelAssemblyFullName);

        metadata.AddModule(0, metadata.GetOrAddString(assemblyName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(
            metadata.GetOrAddString(assemblyName),
            CompanionVersion,
            default,
            signer == null ? default : metadata.GetOrAddBlob(signer.PublicKey),
            signer == null ? 0 : AssemblyFlags.PublicKey,
            AssemblyHashAlgorithm.Sha1);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

        var il = new BlobBuilder();
        var bodies = new MethodBodyStreamEncoder(il);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var methodCount = 0;
        foreach (var type in types)
        {
            if (type == null)
            {
                throw new ArgumentNullException(nameof(types), "A companion type is null.");
            }

            if (!names.Add(type.TypeName))
            {
                throw new ArgumentException("The companion type " + type.TypeName + " is listed more than once.", nameof(types));
            }

            SplitName(type.TypeName, out var ns, out var name);
            var typeHandle = metadata.AddTypeDefinition(
                IntegrationTypeAttributes,
                metadata.GetOrAddString(ns),
                metadata.GetOrAddString(name),
                references.Object,
                MetadataTokens.FieldDefinitionHandle(1),
                MetadataTokens.MethodDefinitionHandle(methodCount + 1));

            AddOnMethodBegin(metadata, bodies, references, typeHandle, type);
            AddOnMethodEndVoid(metadata, bodies, references);
            AddOnMethodEndValue(metadata, bodies, references);
            methodCount += 3;
        }

        var peBuilder = new ManagedPEBuilder(
            new PEHeaderBuilder(machine: Machine.I386, imageCharacteristics: Characteristics.Dll | Characteristics.ExecutableImage | Characteristics.LargeAddressAware),
            new MetadataRootBuilder(metadata),
            il,
            flags: CorFlags.ILOnly | (signer == null ? 0 : CorFlags.StrongNameSigned),
            strongNameSignatureSize: signer == null ? 0 : signer.SignatureSize);

        var image = new BlobBuilder();
        peBuilder.Serialize(image);
        if (signer != null)
        {
            peBuilder.Sign(image, signer.Sign);
        }

        return image.ToArray();
    }

    private static void AddOnMethodBegin(MetadataBuilder metadata, MethodBodyStreamEncoder bodies, References references, TypeDefinitionHandle typeHandle, DistroCompanionType type)
    {
        var arity = type.Arity;

        // CallTargetState OnMethodBegin<TTarget, TArg1..TArgN>(TTarget instance, ref TArg1 arg1, ...)
        var signature = new BlobBuilder();
        new BlobEncoder(signature)
            .MethodSignature(genericParameterCount: arity + 1)
            .Parameters(
                arity + 1,
                returnType => returnType.Type().Type(references.CallTargetState, isValueType: true),
                parameters =>
                {
                    parameters.AddParameter().Type().GenericMethodTypeParameter(0);
                    for (var i = 1; i <= arity; i++)
                    {
                        parameters.AddParameter().Type(isByRef: true).GenericMethodTypeParameter(i);
                    }
                });

        // ldc.i4 siteIndex; ldarg.0; (ldarg.i; ldobj !!i)...; call Begin<NrAttr_X, !!0..!!N>; ret
        var code = new InstructionEncoder(new BlobBuilder());
        code.LoadConstantI4(type.SiteIndex);
        code.LoadArgument(0);
        for (var i = 1; i <= arity; i++)
        {
            code.LoadArgument(i);
            code.OpCode(ILOpCode.Ldobj);
            code.Token(references.MethodTypeParameter(i));
        }

        code.Call(references.BeginInstantiation(typeHandle, arity));
        code.OpCode(ILOpCode.Ret);

        var method = AddMethod(metadata, bodies, OnMethodBeginName, signature, code, maxStack: arity + 2);
        AddGenericParameters(metadata, method, arity + 1, position => position == 0 ? "TTarget" : "TArg" + position);
        AddParameter(metadata, 1, "instance");
        for (var i = 1; i <= arity; i++)
        {
            AddParameter(metadata, i + 1, "arg" + i);
        }
    }

    private static void AddOnMethodEndVoid(MetadataBuilder metadata, MethodBodyStreamEncoder bodies, References references)
    {
        // CallTargetReturn OnMethodEnd<TTarget>(TTarget instance, Exception exception, in CallTargetState state)
        var signature = new BlobBuilder();
        new BlobEncoder(signature)
            .MethodSignature(genericParameterCount: 1)
            .Parameters(
                3,
                returnType => returnType.Type().Type(references.CallTargetReturn, isValueType: true),
                parameters =>
                {
                    parameters.AddParameter().Type().GenericMethodTypeParameter(0);
                    parameters.AddParameter().Type().Type(references.Exception, isValueType: false);
                    parameters.AddParameter().Type(isByRef: true).Type(references.CallTargetState, isValueType: true);
                });

        // ldarg.2; ldarg.1; call End(CallTargetState&, Exception); call CallTargetReturn.GetDefault(); ret
        var code = new InstructionEncoder(new BlobBuilder());
        code.LoadArgument(2);
        code.LoadArgument(1);
        code.Call(references.EndVoid);
        code.Call(references.GetDefault);
        code.OpCode(ILOpCode.Ret);

        var method = AddMethod(metadata, bodies, OnMethodEndName, signature, code, maxStack: 2);
        AddGenericParameters(metadata, method, 1, _ => "TTarget");
        AddParameter(metadata, 1, "instance");
        AddParameter(metadata, 2, "exception");
        AddParameter(metadata, 3, "state", ParameterAttributes.In);
    }

    private static void AddOnMethodEndValue(MetadataBuilder metadata, MethodBodyStreamEncoder bodies, References references)
    {
        // CallTargetReturn<TReturn> OnMethodEnd<TTarget, TReturn>(TTarget instance, TReturn returnValue, Exception exception, in CallTargetState state)
        var signature = new BlobBuilder();
        new BlobEncoder(signature)
            .MethodSignature(genericParameterCount: 2)
            .Parameters(
                4,
                returnType => returnType.Type().GenericInstantiation(references.CallTargetReturnOfT, 1, isValueType: true).AddArgument().GenericMethodTypeParameter(1),
                parameters =>
                {
                    parameters.AddParameter().Type().GenericMethodTypeParameter(0);
                    parameters.AddParameter().Type().GenericMethodTypeParameter(1);
                    parameters.AddParameter().Type().Type(references.Exception, isValueType: false);
                    parameters.AddParameter().Type(isByRef: true).Type(references.CallTargetState, isValueType: true);
                });

        // ldarg.3; ldarg.1; ldarg.2; call End<!!1>(CallTargetState&, !!0, Exception); ldarg.1; newobj CallTargetReturn<!!1>(!0); ret
        var code = new InstructionEncoder(new BlobBuilder());
        code.LoadArgument(3);
        code.LoadArgument(1);
        code.LoadArgument(2);
        code.Call(references.EndValueInstantiation);
        code.LoadArgument(1);
        code.OpCode(ILOpCode.Newobj);
        code.Token(references.CallTargetReturnOfTConstructor);
        code.OpCode(ILOpCode.Ret);

        var method = AddMethod(metadata, bodies, OnMethodEndName, signature, code, maxStack: 3);
        AddGenericParameters(metadata, method, 2, position => position == 0 ? "TTarget" : "TReturn");
        AddParameter(metadata, 1, "instance");
        AddParameter(metadata, 2, "returnValue");
        AddParameter(metadata, 3, "exception");
        AddParameter(metadata, 4, "state", ParameterAttributes.In);
    }

    /// <summary>
    /// Adds a method whose parameter rows are added next (<see cref="AddParameter"/>), so its parameter list starts at
    /// the next Param row.
    /// </summary>
    private static MethodDefinitionHandle AddMethod(MetadataBuilder metadata, MethodBodyStreamEncoder bodies, string name, BlobBuilder signature, InstructionEncoder code, int maxStack)
    {
        var bodyOffset = bodies.AddMethodBody(code, maxStack);
        return metadata.AddMethodDefinition(
            IntegrationMethodAttributes,
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            metadata.GetOrAddString(name),
            metadata.GetOrAddBlob(signature),
            bodyOffset,
            MetadataTokens.ParameterHandle(metadata.GetRowCount(TableIndex.Param) + 1));
    }

    // Generic parameters are added owner by owner, in number order, which is the order the GenericParam table must have.
    private static void AddGenericParameters(MetadataBuilder metadata, MethodDefinitionHandle method, int count, Func<int, string> name)
    {
        for (var i = 0; i < count; i++)
        {
            metadata.AddGenericParameter(method, GenericParameterAttributes.None, metadata.GetOrAddString(name(i)), i);
        }
    }

    private static void AddParameter(MetadataBuilder metadata, int sequence, string name, ParameterAttributes attributes = ParameterAttributes.None) =>
        metadata.AddParameter(attributes, metadata.GetOrAddString(name), sequence);

    private static void SplitName(string fullName, out string ns, out string name)
    {
        var dot = fullName.LastIndexOf('.');
        ns = dot < 0 ? string.Empty : fullName.Substring(0, dot);
        name = dot < 0 ? fullName : fullName.Substring(dot + 1);
    }

    /// <summary>
    /// The companion's references to other assemblies' types and members. Every row is added once and shared by all
    /// integration types (the C# compiler does the same), except the per-type <c>Begin</c> instantiation.
    /// </summary>
    private sealed class References
    {
        private readonly MetadataBuilder _metadata;
        private readonly Dictionary<string, AssemblyReferenceHandle> _assemblies = new Dictionary<string, AssemblyReferenceHandle>(StringComparer.OrdinalIgnoreCase);
        private readonly EntityHandle _callTarget;
        private readonly Dictionary<int, MemberReferenceHandle> _begins = new Dictionary<int, MemberReferenceHandle>();
        private readonly Dictionary<int, TypeSpecificationHandle> _methodTypeParameters = new Dictionary<int, TypeSpecificationHandle>();

        public References(MetadataBuilder metadata, DistroCallTargetReference callTarget, string otelAssemblyFullName)
        {
            _metadata = metadata;

            var coreLibrary = AddAssemblyReference(typeof(object).Assembly.GetName());
            Object = AddTypeReference(coreLibrary, "System.Object");
            Exception = AddTypeReference(coreLibrary, "System.Exception");

            var otel = AddAssemblyReference(new AssemblyName(otelAssemblyFullName));
            CallTargetState = AddTypeReference(otel, CallTargetNamespace + ".CallTargetState");
            CallTargetReturn = AddTypeReference(otel, CallTargetNamespace + ".CallTargetReturn");
            CallTargetReturnOfT = AddTypeReference(otel, CallTargetNamespace + ".CallTargetReturn`1");

            _callTarget = AddTypeReference(AddAssemblyReference(new AssemblyName(callTarget.AssemblyFullName)), callTarget.TypeFullName);

            // static CallTargetReturn CallTargetReturn::GetDefault()
            GetDefault = AddMemberReference(CallTargetReturn, "GetDefault", 0, false, 0, r => r.Type().Type(CallTargetReturn, isValueType: true), _ => { });

            // static void End(in CallTargetState, Exception)
            EndVoid = AddMemberReference(_callTarget, EndMethodName, 0, false, 2, r => r.Void(), p =>
            {
                p.AddParameter().Type(isByRef: true).Type(CallTargetState, isValueType: true);
                p.AddParameter().Type().Type(Exception, isValueType: false);
            });

            // static void End<TReturn>(in CallTargetState, TReturn, Exception), instantiated End<!!1>
            var endValue = AddMemberReference(_callTarget, EndMethodName, 1, false, 3, r => r.Void(), p =>
            {
                p.AddParameter().Type(isByRef: true).Type(CallTargetState, isValueType: true);
                p.AddParameter().Type().GenericMethodTypeParameter(0);
                p.AddParameter().Type().Type(Exception, isValueType: false);
            });
            var instantiation = new BlobBuilder();
            new BlobEncoder(instantiation).MethodSpecificationSignature(1).AddArgument().GenericMethodTypeParameter(1);
            EndValueInstantiation = metadata.AddMethodSpecification(endValue, metadata.GetOrAddBlob(instantiation));

            // instance void CallTargetReturn`1<!!1>::.ctor(!0)
            var returnOfT = new BlobBuilder();
            new BlobEncoder(returnOfT).TypeSpecificationSignature().GenericInstantiation(CallTargetReturnOfT, 1, isValueType: true).AddArgument().GenericMethodTypeParameter(1);
            var returnOfTSpec = metadata.AddTypeSpecification(metadata.GetOrAddBlob(returnOfT));
            CallTargetReturnOfTConstructor = AddMemberReference(returnOfTSpec, ".ctor", 0, true, 1, r => r.Void(), p => p.AddParameter().Type().GenericTypeParameter(0));
        }

        public TypeReferenceHandle Object { get; }

        public TypeReferenceHandle Exception { get; }

        public TypeReferenceHandle CallTargetState { get; }

        public TypeReferenceHandle CallTargetReturn { get; }

        public TypeReferenceHandle CallTargetReturnOfT { get; }

        public MemberReferenceHandle GetDefault { get; }

        public MemberReferenceHandle EndVoid { get; }

        public MethodSpecificationHandle EndValueInstantiation { get; }

        public MemberReferenceHandle CallTargetReturnOfTConstructor { get; }

        /// <summary>The type spec <c>!!position</c>, the operand of <c>ldobj</c> for a by-ref argument.</summary>
        public TypeSpecificationHandle MethodTypeParameter(int position)
        {
            if (!_methodTypeParameters.TryGetValue(position, out var handle))
            {
                var blob = new BlobBuilder();
                new BlobEncoder(blob).TypeSpecificationSignature().GenericMethodTypeParameter(position);
                handle = _metadata.AddTypeSpecification(_metadata.GetOrAddBlob(blob));
                _methodTypeParameters.Add(position, handle);
            }

            return handle;
        }

        /// <summary><c>Begin&lt;NrAttr_X, !!0, !!1..!!arity&gt;</c> of the call target's <c>Begin</c> with <paramref name="arity"/> arguments.</summary>
        public MethodSpecificationHandle BeginInstantiation(TypeDefinitionHandle integrationType, int arity)
        {
            // static CallTargetState Begin<TIntegration, TTarget, TArg1..TArgN>(int, TTarget, TArg1, ...)
            if (!_begins.TryGetValue(arity, out var begin))
            {
                begin = AddMemberReference(_callTarget, BeginMethodName, arity + 2, false, arity + 2, r => r.Type().Type(CallTargetState, isValueType: true), p =>
                {
                    p.AddParameter().Type().Int32();
                    for (var i = 1; i <= arity + 1; i++)
                    {
                        p.AddParameter().Type().GenericMethodTypeParameter(i);
                    }
                });
                _begins.Add(arity, begin);
            }

            var instantiation = new BlobBuilder();
            var arguments = new BlobEncoder(instantiation).MethodSpecificationSignature(arity + 2);
            arguments.AddArgument().Type(integrationType, isValueType: false);
            for (var i = 0; i <= arity; i++)
            {
                arguments.AddArgument().GenericMethodTypeParameter(i);
            }

            return _metadata.AddMethodSpecification(begin, _metadata.GetOrAddBlob(instantiation));
        }

        private AssemblyReferenceHandle AddAssemblyReference(AssemblyName name)
        {
            var key = name.FullName;
            if (!_assemblies.TryGetValue(key, out var handle))
            {
                var token = name.GetPublicKeyToken();
                handle = _metadata.AddAssemblyReference(
                    _metadata.GetOrAddString(name.Name),
                    name.Version ?? new Version(0, 0, 0, 0),
                    string.IsNullOrEmpty(name.CultureName) ? default : _metadata.GetOrAddString(name.CultureName),
                    token == null || token.Length == 0 ? default : _metadata.GetOrAddBlob(token),
                    default,
                    default);
                _assemblies.Add(key, handle);
            }

            return handle;
        }

        private TypeReferenceHandle AddTypeReference(AssemblyReferenceHandle assembly, string fullName)
        {
            SplitName(fullName, out var ns, out var name);
            return _metadata.AddTypeReference(assembly, _metadata.GetOrAddString(ns), _metadata.GetOrAddString(name));
        }

        private MemberReferenceHandle AddMemberReference(
            EntityHandle parent,
            string name,
            int genericParameterCount,
            bool isInstanceMethod,
            int parameterCount,
            Action<ReturnTypeEncoder> returnType,
            Action<ParametersEncoder> parameters)
        {
            var signature = new BlobBuilder();
            new BlobEncoder(signature).MethodSignature(genericParameterCount: genericParameterCount, isInstanceMethod: isInstanceMethod).Parameters(parameterCount, returnType, parameters);
            return _metadata.AddMemberReference(parent, _metadata.GetOrAddString(name), _metadata.GetOrAddBlob(signature));
        }
    }
}
