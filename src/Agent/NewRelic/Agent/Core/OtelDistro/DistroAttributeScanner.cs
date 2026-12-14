// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using NewRelic.Agent.Core.OtelDistro.Xml;
using NewRelic.Agent.Core.Tracer;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Finds the methods carrying <c>[Transaction]</c> or <c>[Trace]</c> in an assembly by reading its metadata, without
/// loading the assembly, and reports what is needed to build OTel CallTarget definitions for them. The rules mirror agent
/// mode (profiler <c>Function.h</c>): the attribute is matched by its type full name, so a customer-defined class with
/// the same name counts, and <c>[Transaction]</c> is checked first and wins over <c>[Trace]</c>.
/// </summary>
/// <remarks>
/// Name format (the spelling OTel's native matcher compares, so a result can be used as a definition's
/// <c>TargetType</c> and signature types as is):
/// <list type="bullet">
/// <item><see cref="DistroAttributedMethod.TypeName"/> is the declaring type's metadata full name. OTel splits the
/// target type on <c>'+'</c> and finds each part with <c>FindTypeDefByName</c>, so a nested type is
/// <c>Namespace.Outer+Inner</c> (the nested part is just its own name) and a generic type keeps its arity suffix
/// (<c>Acme.Repo`1</c>).</item>
/// <item>Each <see cref="DistroAttributedMethod.ParameterTypeNames"/> entry is what OTel's <c>GetSigTypeTokName</c>
/// prints for the parameter, which is also what <see cref="DistroSignatureFormatter"/> prints: <c>Namespace.Name</c> for a
/// top-level type and only the type's own name for a nested one; <c>[]</c> for a vector; <c>[,]</c> for a rank-2 array
/// (OTel's matcher prints an empty string for a multi-dimensional array, so that name matches only the <c>"_"</c>
/// wildcard); <c>Generic`1[Arg,Arg]</c> for an instantiation; <c>!0</c>/<c>!!0</c> for a type/method generic parameter;
/// a trailing <c>&amp;</c> for by-ref and <c>*</c> for pointers.</item>
/// </list>
/// </remarks>
public static class DistroAttributeScanner
{
    private const string AttributeNamespace = "NewRelic.Api.Agent";
    private const string TransactionAttributeName = "TransactionAttribute";
    private const string TraceAttributeName = "TraceAttribute";
    private const string WebPropertyName = "Web";
    private const string ByRefLikeAttributeNamespace = "System.Runtime.CompilerServices";
    private const string ByRefLikeAttributeName = "IsByRefLikeAttribute";

    private static readonly string[] _skippedAssemblyPrefixes = { "System.", "Microsoft.", "NewRelic." };

    // Well-known ref structs a parameter or return type can have when it is a TypeRef (a type of another assembly). A ref
    // struct defined in the scanned assembly is found through its IsByRefLikeAttribute instead. A custom ref struct defined
    // in a third assembly cannot be told apart from a plain struct without resolving (loading) that assembly, so it is not
    // detected here; the distro's reflection-based check on the resolved method (Task 6) covers it.
    private static readonly HashSet<string> _knownByRefLikeTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.Span`1",
        "System.ReadOnlySpan`1",
        "System.TypedReference",
        "System.ArgIterator",
        "System.RuntimeArgumentHandle",
        "System.Buffers.SequenceReader`1",
        "System.Text.Json.Utf8JsonReader",
    };

    private static readonly SignatureProvider _provider = new SignatureProvider();

    /// <summary>
    /// The profiler does not look for the attributes in assemblies whose simple name starts with <c>System.</c>,
    /// <c>Microsoft.</c> or <c>NewRelic.</c> (this also keeps the distro's own companion assemblies out). Case-sensitive, like the profiler.
    /// </summary>
    public static bool MayHaveAttributes(string assemblySimpleName)
    {
        if (string.IsNullOrEmpty(assemblySimpleName))
        {
            return false;
        }

        foreach (var prefix in _skippedAssemblyPrefixes)
        {
            if (assemblySimpleName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns every method carrying either attribute, instrumentable or with a <see cref="DistroAttributedMethod.SkipReason"/>.
    /// An assembly with no TypeRef or TypeDef named like either attribute (checked first, so the common case never walks
    /// a method), a module with no assembly manifest, or a PE file with no managed metadata gives an empty list.
    /// </summary>
    /// <remarks>
    /// Takes the PE image as a stream rather than a <see cref="MetadataReader"/> on purpose: Core is ILRepacked, and a
    /// public member exposing System.Reflection.Metadata types would keep that library's types (and
    /// <c>ImmutableArray&lt;T&gt;</c>) public in the repacked assembly, where they clash with the framework's copies in the
    /// plugin and can never be the same type as the plugin's own.
    /// </remarks>
    /// <param name="peImage">A readable, seekable PE file (an assembly on disk or in memory). The caller keeps ownership of the stream.</param>
    /// <exception cref="BadImageFormatException">The stream is not a valid PE image.</exception>
    public static IReadOnlyList<DistroAttributedMethod> Scan(Stream peImage)
    {
        using var peReader = new PEReader(peImage, PEStreamOptions.LeaveOpen);
        return peReader.HasMetadata ? Scan(peReader.GetMetadataReader()) : Array.Empty<DistroAttributedMethod>();
    }

    private static IReadOnlyList<DistroAttributedMethod> Scan(MetadataReader reader)
    {
        if (!reader.IsAssembly || !MentionsAttributeTypes(reader))
        {
            return Array.Empty<DistroAttributedMethod>();
        }

        var assemblyName = reader.GetString(reader.GetAssemblyDefinition().Name);
        var found = new List<DistroAttributedMethod>();
        var attributed = new List<Candidate>();
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            attributed.Clear();
            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if (!TryGetTracerFlags(reader, method, out var tracerFlags))
                {
                    continue;
                }

                var signature = method.DecodeSignature(_provider, null);
                attributed.Add(new Candidate(methodHandle, reader.GetString(method.Name), PrintedParameters(signature), tracerFlags, GetSkipReason(reader, type, method, signature)));
            }

            if (attributed.Count == 0)
            {
                continue;
            }

            ApplySharedSignatureRule(reader, type, attributed);
            var typeName = FormatTypeName(reader, type);
            foreach (var candidate in attributed)
            {
                found.Add(new DistroAttributedMethod(assemblyName, typeName, candidate.Name, candidate.ParameterTypeNames, candidate.TracerFlags, candidate.SkipReason, MetadataTokens.GetToken(candidate.Handle), candidate.SharesDefinition));
            }
        }

        return found;
    }

    private static string[] PrintedParameters(MethodSignature<SigType> signature)
    {
        var names = new string[signature.ParameterTypes.Length];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = signature.ParameterTypes[i].Name;
        }

        return names;
    }

    /// <summary>
    /// The declaring type's name as OTel's <c>FindTypeDefByName</c> walks it (see <see cref="FormatTypeName"/>).
    /// Exposed for <see cref="DistroXmlPointResolver"/>, which must format a customer XML point's target type the same way.
    /// </summary>
    internal static string TypeName(MetadataReader reader, TypeDefinition type) => FormatTypeName(reader, type);

    /// <summary>
    /// The printed parameter type names of <paramref name="method"/> (in the spelling <see cref="DistroAttributedMethod.ParameterTypeNames"/>
    /// uses) and why OTel cannot or must not instrument it (the part-2 load-time eligibility rules: abstract/interface, no
    /// body, generic method, static constructor, struct restrictions, ref struct or pointer parameters/return, more than
    /// <see cref="XmlPointEligibility.MaxParameters"/> parameters), or a null skip reason when it can be instrumented.
    /// Decodes the method's signature once for both, rather than once per caller. Exposed for <see cref="DistroXmlPointResolver"/>.
    /// </summary>
    internal static (string[] ParameterTypeNames, string SkipReason) DescribeMethod(MetadataReader reader, TypeDefinition type, MethodDefinition method)
    {
        var signature = method.DecodeSignature(_provider, null);
        return (PrintedParameters(signature), GetSkipReason(reader, type, method, signature));
    }

    private static string GroupKey(string name, string[] parameterTypeNames) => name + "(" + string.Join(",", parameterTypeNames) + ")";

    /// <summary>
    /// OTel's native definition is matched by type, method name and the PRINTED parameter types, so one definition
    /// rewrites every method of the type with that name and printed signature (nested types print only their own name;
    /// a generic and a non-generic overload can print alike), attributed or not. Within such a group: if any member is not
    /// attributed, is not instrumentable, or the attributed members' tracer flags differ, no attributed member is
    /// instrumented (a definition would trace a method that is not attributed, or with another method's flags). If all
    /// members are attributed and instrumentable with the same flags, the first keeps the one shared definition and the
    /// others are marked <see cref="DistroAttributedMethod.SharesDefinition"/> (the resolver tells them apart by their
    /// real argument types).
    /// </summary>
    private static void ApplySharedSignatureRule(MetadataReader reader, TypeDefinition type, List<Candidate> attributed)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in attributed)
        {
            names.Add(candidate.Name);
        }

        // Every method of the type with an attributed method's name, attributed or not, counted by printed signature.
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        var withUnattributed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var methodHandle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            var name = reader.GetString(method.Name);
            if (!names.Contains(name))
            {
                continue;
            }

            var key = GroupKey(name, PrintedParameters(method.DecodeSignature(_provider, null)));
            sizes[key] = sizes.TryGetValue(key, out var size) ? size + 1 : 1;
            if (!TryGetTracerFlags(reader, method, out _))
            {
                withUnattributed.Add(key);
            }
        }

        var groups = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
        foreach (var candidate in attributed)
        {
            var key = GroupKey(candidate.Name, candidate.ParameterTypeNames);
            if (sizes[key] < 2)
            {
                continue;
            }

            if (!groups.TryGetValue(key, out var members))
            {
                members = new List<Candidate>();
                groups.Add(key, members);
            }

            members.Add(candidate);
        }

        foreach (var group in groups)
        {
            var members = group.Value;
            var clean = !withUnattributed.Contains(group.Key);
            foreach (var candidate in members)
            {
                clean &= candidate.SkipReason == null && candidate.TracerFlags == members[0].TracerFlags;
            }

            for (var i = 0; i < members.Count; i++)
            {
                if (clean)
                {
                    members[i].SharesDefinition = i > 0;
                }
                else if (members[i].SkipReason == null)
                {
                    members[i].SkipReason = "overloads share a printed signature (" + string.Join(",", members[i].ParameterTypeNames) + "); not instrumented";
                }
            }
        }
    }

    private static bool MentionsAttributeTypes(MetadataReader reader)
    {
        foreach (var handle in reader.TypeReferences)
        {
            var typeReference = reader.GetTypeReference(handle);
            if (IsAttributeType(reader, typeReference.Namespace, typeReference.Name))
            {
                return true;
            }
        }

        foreach (var handle in reader.TypeDefinitions)
        {
            var typeDefinition = reader.GetTypeDefinition(handle);
            if (IsAttributeType(reader, typeDefinition.Namespace, typeDefinition.Name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAttributeType(MetadataReader reader, StringHandle namespaceHandle, StringHandle nameHandle) =>
        reader.StringComparer.Equals(namespaceHandle, AttributeNamespace)
        && (reader.StringComparer.Equals(nameHandle, TransactionAttributeName) || reader.StringComparer.Equals(nameHandle, TraceAttributeName));

    /// <summary>[Transaction] first (it wins), then [Trace]. False when the method has neither.</summary>
    private static bool TryGetTracerFlags(MetadataReader reader, MethodDefinition method, out uint tracerFlags)
    {
        var hasTrace = false;
        foreach (var attributeHandle in method.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(attributeHandle);
            if (!TryGetAttributeTypeNames(reader, attribute.Constructor, out var namespaceHandle, out var nameHandle)
                || !reader.StringComparer.Equals(namespaceHandle, AttributeNamespace))
            {
                continue;
            }

            if (reader.StringComparer.Equals(nameHandle, TransactionAttributeName))
            {
                var transactionKind = IsWebTransaction(attribute) ? TracerFlags.WebTransaction : TracerFlags.OtherTransaction;
                tracerFlags = (uint)(TracerFlags.AttributeInstrumentation | transactionKind);
                return true;
            }

            hasTrace |= reader.StringComparer.Equals(nameHandle, TraceAttributeName);
        }

        tracerFlags = (uint)TracerFlags.AttributeInstrumentation;
        return hasTrace;
    }

    /// <summary>Reads the named argument <c>Web</c>. A blob that cannot be decoded is treated as the default, an other transaction.</summary>
    private static bool IsWebTransaction(CustomAttribute attribute)
    {
        try
        {
            foreach (var argument in attribute.DecodeValue(_provider).NamedArguments)
            {
                if (argument.Name == WebPropertyName && argument.Value is bool web)
                {
                    return web;
                }
            }
        }
        catch (Exception)
        {
            // The attribute type is not the shipped one and has constructor arguments the minimal decoder reads wrongly, or
            // the blob is corrupt (BadImageFormatException, or for example OutOfMemoryException for an absurd array length).
            // Whatever the failure, the method is still reported with the default transaction kind; Scan must never throw for it.
        }

        return false;
    }

    /// <summary>
    /// The namespace and name of the type a custom attribute constructor belongs to: a TypeRef (the usual case) or a
    /// TypeDef (an attribute class defined in the assembly itself). False for a constructor of a generic attribute (TypeSpec).
    /// </summary>
    private static bool TryGetAttributeTypeNames(MetadataReader reader, EntityHandle constructor, out StringHandle namespaceHandle, out StringHandle nameHandle)
    {
        if (constructor.Kind == HandleKind.MethodDefinition)
        {
            var declaringType = reader.GetTypeDefinition(reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType());
            namespaceHandle = declaringType.Namespace;
            nameHandle = declaringType.Name;
            return true;
        }

        var parent = reader.GetMemberReference((MemberReferenceHandle)constructor).Parent;
        if (parent.Kind != HandleKind.TypeReference)
        {
            namespaceHandle = default;
            nameHandle = default;
            return false;
        }

        var typeReference = reader.GetTypeReference((TypeReferenceHandle)parent);
        namespaceHandle = typeReference.Namespace;
        nameHandle = typeReference.Name;
        return true;
    }

    private static string GetSkipReason(MetadataReader reader, TypeDefinition type, MethodDefinition method, MethodSignature<SigType> signature)
    {
        var parameterTypes = signature.ParameterTypes;
        // Reject only methods with no IL body to rewrite. An abstract method (a normal interface declaration, or an
        // abstract class method) has none. A C# default interface method is non-abstract and carries a body, so it must
        // NOT be rejected merely for living on an interface type - the RelativeVirtualAddress == 0 check below is the
        // decider for the bodyless case (agent mode instruments default interface methods, and OTel CallTarget can too).
        if ((method.Attributes & MethodAttributes.Abstract) != 0)
        {
            return "abstract or interface method";
        }

        if (method.RelativeVirtualAddress == 0)
        {
            return "no method body (extern or similar)";
        }

        if (method.GetGenericParameters().Count > 0)
        {
            return "generic method";
        }

        // A type initializer runs under the CLR's type-init lock at a time the app does not choose; OTel targets none
        // (its trace-method wildcard excludes .ctor and .cctor) though it does ship instance-constructor integrations.
        if (reader.StringComparer.Equals(method.Name, ".cctor"))
        {
            return "static constructor";
        }

        if (IsStructNestedInGenericType(reader, type))
        {
            return "struct nested in a generic type";
        }

        // OTel's rewriter gives up (S_FALSE) on both (tracer_method_rewriter.cpp, CallTarget_RewriterCallback): it cannot
        // load a value-type instance for a static method, nor emit ldobj for a generic struct's open TypeDef.
        if (IsValueType(reader, type))
        {
            if ((method.Attributes & MethodAttributes.Static) != 0)
            {
                return "static method of a struct";
            }

            if (type.GetGenericParameters().Count > 0)
            {
                return "instance method of a generic struct";
            }
        }

        // CallTarget's TTarget is a generic argument, which a ref struct cannot be. The type is defined in the scanned
        // assembly, so its IsByRefLikeAttribute is the marker (the well-known name list is for TypeRefs only).
        if (HasByRefLikeAttribute(reader, type))
        {
            return "declaring type is a ref struct";
        }

        if (parameterTypes.Length > XmlPointEligibility.MaxParameters)
        {
            return "more than " + XmlPointEligibility.MaxParameters + " parameters";
        }

        foreach (var parameterType in parameterTypes)
        {
            if (parameterType.IsPointer)
            {
                return "pointer parameter";
            }

            if (parameterType.IsByRefLike)
            {
                return "ref struct parameter";
            }
        }

        // OTel's end-of-method callback takes the return value as a generic argument, which a pointer or ref struct cannot be.
        if (signature.ReturnType.IsPointer)
        {
            return "pointer return type";
        }

        if (signature.ReturnType.IsByRefLike)
        {
            return "ref struct return type";
        }

        return null;
    }

    private static bool IsStructNestedInGenericType(MetadataReader reader, TypeDefinition type)
    {
        var declaringHandle = type.GetDeclaringType();
        if (declaringHandle.IsNil || !IsValueType(reader, type))
        {
            return false;
        }

        return reader.GetTypeDefinition(declaringHandle).GetGenericParameters().Count > 0;
    }

    private static bool IsValueType(MetadataReader reader, TypeDefinition type)
    {
        if (type.BaseType.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        var baseType = reader.GetTypeReference((TypeReferenceHandle)type.BaseType);
        return reader.StringComparer.Equals(baseType.Namespace, "System") && reader.StringComparer.Equals(baseType.Name, "ValueType");
    }

    private static bool HasByRefLikeAttribute(MetadataReader reader, TypeDefinition type)
    {
        foreach (var attributeHandle in type.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(attributeHandle);
            if (TryGetAttributeTypeNames(reader, attribute.Constructor, out var namespaceHandle, out var nameHandle)
                && reader.StringComparer.Equals(namespaceHandle, ByRefLikeAttributeNamespace)
                && reader.StringComparer.Equals(nameHandle, ByRefLikeAttributeName))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The declaring type's name as OTel's <c>FindTypeDefByName</c> walks it: <c>Namespace.Outer+Inner</c>.</summary>
    private static string FormatTypeName(MetadataReader reader, TypeDefinition type)
    {
        var name = reader.GetString(type.Name);
        var declaringHandle = type.GetDeclaringType();
        if (!declaringHandle.IsNil)
        {
            return FormatTypeName(reader, reader.GetTypeDefinition(declaringHandle)) + "+" + name;
        }

        var typeNamespace = reader.GetString(type.Namespace);
        return typeNamespace.Length == 0 ? name : typeNamespace + "." + name;
    }

    /// <summary>An attributed method of the type being scanned, before it becomes a <see cref="DistroAttributedMethod"/>.</summary>
    private sealed class Candidate
    {
        public Candidate(MethodDefinitionHandle handle, string name, string[] parameterTypeNames, uint tracerFlags, string skipReason)
        {
            Handle = handle;
            Name = name;
            ParameterTypeNames = parameterTypeNames;
            TracerFlags = tracerFlags;
            SkipReason = skipReason;
        }

        public MethodDefinitionHandle Handle { get; }

        public string Name { get; }

        public string[] ParameterTypeNames { get; }

        public uint TracerFlags { get; }

        public string SkipReason { get; set; }

        public bool SharesDefinition { get; set; }
    }

    /// <summary>A decoded type: its OTel spelling plus the two properties that make a parameter untargetable.</summary>
    private readonly struct SigType
    {
        public string Name { get; }
        public bool IsPointer { get; }
        public bool IsByRefLike { get; }

        public SigType(string name, bool isPointer = false, bool isByRefLike = false)
        {
            Name = name;
            IsPointer = isPointer;
            IsByRefLike = isByRefLike;
        }

        /// <summary>The same type under a new spelling (an array of it, a by-ref to it, an instantiation of it).</summary>
        public SigType Renamed(string name) => new SigType(name, IsPointer, IsByRefLike);

        public SigType AsPointer(string name) => new SigType(name, true, IsByRefLike);
    }

    /// <summary>
    /// One provider for both decoders: method signatures (parameter spelling) and custom attribute blobs. Attribute
    /// arguments only need to be skipped correctly, so the type names it produces there are not used, and every enum
    /// is assumed to be Int32-based (the shipped attributes have no arguments).
    /// </summary>
    private sealed class SignatureProvider : ISignatureTypeProvider<SigType, object>, ICustomAttributeTypeProvider<SigType>
    {
        private const string SystemTypeName = "System.Type";

        public SigType GetPrimitiveType(PrimitiveTypeCode typeCode) =>
            new SigType("System." + typeCode, isByRefLike: typeCode == PrimitiveTypeCode.TypedReference);

        public SigType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = reader.GetString(type.Name);
            var typeNamespace = reader.GetString(type.Namespace);
            var displayName = type.GetDeclaringType().IsNil && typeNamespace.Length > 0 ? typeNamespace + "." + name : name;
            return new SigType(displayName, isByRefLike: HasByRefLikeAttribute(reader, type));
        }

        public SigType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeReference(handle);
            var name = reader.GetString(type.Name);
            if (type.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                return new SigType(name);
            }

            var typeNamespace = reader.GetString(type.Namespace);
            var fullName = typeNamespace.Length > 0 ? typeNamespace + "." + name : name;
            return new SigType(fullName, isByRefLike: _knownByRefLikeTypes.Contains(fullName));
        }

        // A class/valuetype token in a method signature is never a TypeSpec (ECMA-335 II.23.2.12); kept total for the interface.
        public SigType GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public SigType GetSZArrayType(SigType elementType) => elementType.Renamed(elementType.Name + "[]");

        public SigType GetArrayType(SigType elementType, ArrayShape shape) =>
            elementType.Renamed(elementType.Name + "[" + new string(',', shape.Rank - 1) + "]");

        public SigType GetByReferenceType(SigType elementType) => elementType.Renamed(elementType.Name + "&");

        public SigType GetPointerType(SigType elementType) => elementType.AsPointer(elementType.Name + "*");

        public SigType GetFunctionPointerType(MethodSignature<SigType> signature) => new SigType("*", isPointer: true);

        public SigType GetGenericInstantiation(SigType genericType, ImmutableArray<SigType> typeArguments)
        {
            var names = new string[typeArguments.Length];
            for (var i = 0; i < names.Length; i++)
            {
                names[i] = typeArguments[i].Name;
            }

            return genericType.Renamed(genericType.Name + "[" + string.Join(",", names) + "]");
        }

        public SigType GetGenericTypeParameter(object genericContext, int index) => new SigType("!" + index);

        public SigType GetGenericMethodParameter(object genericContext, int index) => new SigType("!!" + index);

        // Custom modifiers (modreq/modopt, e.g. on an "in" parameter of a virtual method) and pinning do not change the spelling.
        public SigType GetModifiedType(SigType modifier, SigType unmodifiedType, bool isRequired) => unmodifiedType;

        public SigType GetPinnedType(SigType elementType) => elementType;

        public SigType GetSystemType() => new SigType(SystemTypeName);

        public bool IsSystemType(SigType type) => type.Name == SystemTypeName;

        public SigType GetTypeFromSerializedName(string name) => new SigType(name);

        public PrimitiveTypeCode GetUnderlyingEnumType(SigType type) => PrimitiveTypeCode.Int32;
    }
}
