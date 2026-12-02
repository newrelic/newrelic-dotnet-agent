// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The reflection check on the LOADED method that backs up the metadata scan: a ref struct defined in a third assembly
/// cannot be told from a plain struct by metadata alone, but the loaded type can.
/// </summary>
[TestFixture]
public class DistroLoadedMethodCheckTests
{
    private const string Source = @"
namespace Acme
{
    public ref struct Local { public int Value; }

    public unsafe class Shapes
    {
        public void Plain(int a, string b) { }
        public void Pointer(int* p) { }
        public int* PointerReturn() => null;
        public void PointerByRef(ref int* p) { }
        public void RefStruct(Local value) { }
        public void RefStructByRef(ref Local value) { }
        public Local RefStructReturn() => default;
        SPAN
        public void Generic<T>(T value) { }
    }

    public class Repo<T>
    {
        public void Save(T item) { }
    }

    public ref struct Holder
    {
        public void Run() { }
    }
}";

#if NET
    private const string SpanMethod = "public void Span(System.Span<int> span) { }";
#else
    private const string SpanMethod = "";
#endif

    private DistroCompanionTestLoader _loader;
    private Assembly _assembly;
    private byte[] _image;

    [SetUp]
    public void SetUp()
    {
        _loader = new DistroCompanionTestLoader();
        _image = DistroAttributeFixtureCompiler.Compile(Source.Replace("SPAN", SpanMethod), "LoadedCheck_" + Guid.NewGuid().ToString("N"));
        _assembly = _loader.Load(_image);
    }

    [TearDown]
    public void TearDown() => _loader.Dispose();

    private MethodBase Method(string typeName, string methodName) =>
        _assembly.GetType(typeName, true).GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);

    [TestCase("Plain", null)]
    [TestCase("Pointer", "pointer parameter")]
    [TestCase("PointerReturn", "pointer return type")]
    [TestCase("PointerByRef", "pointer parameter")]
    [TestCase("RefStruct", "ref struct parameter")]
    [TestCase("RefStructByRef", "ref struct parameter")]
    [TestCase("RefStructReturn", "ref struct return type")]
    [TestCase("Generic", null)]
    public void GetSkipReason_Shapes(string methodName, string expected)
    {
        Assert.That(DistroLoadedMethodCheck.GetSkipReason(Method("Acme.Shapes", methodName)), Is.EqualTo(expected));
    }

#if NET
    // System.Memory is not referenced by the .NET Framework fixture; the runtime's own Span<T> is a ref struct on .NET.
    [Test]
    public void GetSkipReason_RuntimeSpan_RefStructParameter()
    {
        Assert.That(DistroLoadedMethodCheck.GetSkipReason(Method("Acme.Shapes", "Span")), Is.EqualTo("ref struct parameter"));
    }
#endif

    [Test]
    public void GetSkipReason_DeclaringRefStruct_Skipped()
    {
        Assert.That(DistroLoadedMethodCheck.GetSkipReason(Method("Acme.Holder", "Run")), Is.EqualTo("declaring type is a ref struct"));
    }

    // Kept on purpose: the site's argument signature lets the resolver pick the right method of a generic type even when
    // OTel passes a non-generic base as TTarget (see DistroAttributeInstrumenterTests).
    [Test]
    public void GetSkipReason_GenericDeclaringType_Kept()
    {
        Assert.That(DistroLoadedMethodCheck.GetSkipReason(Method("Acme.Repo`1", "Save")), Is.Null);
    }

    [Test]
    public void GetSkipReason_Constructor_HasNoReturnTypeCheck()
    {
        var constructor = _assembly.GetType("Acme.Repo`1", true).GetConstructors().Single();

        Assert.That(DistroLoadedMethodCheck.GetSkipReason(constructor), Is.Null);
    }

    [Test]
    public void Verify_ScannedMethod_MatchesLoaded()
    {
        var scanned = Scanned("Plain");

        Assert.That(DistroLoadedMethodCheck.Verify(_assembly, scanned), Is.Null);
    }

    [Test]
    public void Verify_TokenOfAnotherMethod_Mismatch()
    {
        var plain = Scanned("Plain");
        var wrongName = new DistroAttributedMethod(plain.AssemblyName, plain.TypeName, "Other", plain.ParameterTypeNames, 0u, null, plain.MetadataToken);
        var wrongType = new DistroAttributedMethod(plain.AssemblyName, "Acme.Other", plain.MethodName, plain.ParameterTypeNames, 0u, null, plain.MetadataToken);
        var wrongArity = new DistroAttributedMethod(plain.AssemblyName, plain.TypeName, plain.MethodName, new[] { "System.Int32" }, 0u, null, plain.MetadataToken);

        Assert.Multiple(() =>
        {
            Assert.That(DistroLoadedMethodCheck.Verify(_assembly, wrongName), Is.EqualTo("the loaded assembly does not match its scanned image"));
            Assert.That(DistroLoadedMethodCheck.Verify(_assembly, wrongType), Is.EqualTo("the loaded assembly does not match its scanned image"));
            Assert.That(DistroLoadedMethodCheck.Verify(_assembly, wrongArity), Is.EqualTo("the loaded assembly does not match its scanned image"));
        });
    }

    [Test]
    public void Verify_NoToken_CannotBeChecked()
    {
        var method = new DistroAttributedMethod("Asm", "Acme.Shapes", "Plain", new[] { "System.Int32", "System.String" }, 0u, null);

        Assert.That(DistroLoadedMethodCheck.Verify(_assembly, method), Does.StartWith("the loaded method could not be checked ("));
    }

    [Test]
    public void Verify_FieldToken_Mismatch()
    {
        // A field token resolves to no method.
        var field = _assembly.GetType("Acme.Local", true).GetField("Value");
        var method = new DistroAttributedMethod("Asm", "Acme.Local", "Value", new string[0], 0u, null, field.MetadataToken);

        Assert.That(DistroLoadedMethodCheck.Verify(_assembly, method), Does.StartWith("the loaded method could not be checked ("));
    }

    // A module-level (global) method has no declaring type; C# cannot write one, other compilers can.
    [Test]
    public void Verify_GlobalMethod_Mismatch()
    {
        var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("GlobalMethod_" + Guid.NewGuid().ToString("N")), System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("GlobalMethod");
        var global = module.DefineGlobalMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        global.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
        module.CreateGlobalFunctions();
        var method = module.GetMethod("Run");
        var scanned = new DistroAttributedMethod("GlobalMethod", "<Module>", "Run", new string[0], 0u, null, method.MetadataToken);

        Assert.That(method.DeclaringType, Is.Null);
        Assert.That(DistroLoadedMethodCheck.Verify(assembly, scanned), Is.EqualTo("the loaded assembly does not match its scanned image"));
    }

    private DistroAttributedMethod Scanned(string methodName)
    {
        var loaded = Method("Acme.Shapes", methodName);
        var parameters = loaded.GetParameters().Select(p => p.ParameterType.FullName).ToArray();
        return new DistroAttributedMethod(_assembly.GetName().Name, "Acme.Shapes", methodName, parameters, 0u, null, loaded.MetadataToken);
    }
}
