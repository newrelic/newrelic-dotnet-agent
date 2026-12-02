// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The companion is checked by loading it and running it against a Roslyn-compiled stand-in for OTel's CallTarget types
/// (same names and shapes as <c>OpenTelemetry.AutoInstrumentation.CallTarget</c>, including the two ref structs) and a
/// call-target double with the plugin's <c>DistroCallTarget</c> signatures that records every call.
/// </summary>
[TestFixture]
public class DistroCompanionWriterTests
{
    private const string CallTargetTypeName = "TestDoubles.DistroCompanionTestCallTarget";
    private const string TypeA = "NewRelic.OtelDistro.Attr.NrAttr_000000000000000A";
    private const string TypeB = "NewRelic.OtelDistro.Attr.NrAttr_000000000000000B";
    private const string TypeC = "NewRelic.OtelDistro.Attr.NrAttr_000000000000000C";

    private DistroCompanionTestLoader _loader;

    [SetUp]
    public void SetUp() => _loader = new DistroCompanionTestLoader();

    [TearDown]
    public void TearDown() => _loader.Dispose();

    [Test]
    public void Write_LoadsFromBytes_TypesPresentWithOneOnMethodBegin()
    {
        var scenario = Scenario(new DistroCompanionType(TypeA, 0, 0), new DistroCompanionType(TypeB, 3, 7), new DistroCompanionType(TypeC, 8, 12));

        foreach (var (name, arity) in new[] { (TypeA, 0), (TypeB, 3), (TypeC, 8) })
        {
            var type = scenario.Companion.GetType(name, throwOnError: true);
            Assert.That(type.IsPublic && type.IsAbstract && type.IsClass, Is.True, name);

            // Upstream IntegrationMapper finds OnMethodBegin with GetMethod: a second one would make it ambiguous.
            var begins = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Where(m => m.Name == "OnMethodBegin").ToList();
            Assert.That(begins, Has.Count.EqualTo(1), name);
            var begin = begins[0];
            Assert.That(begin.IsPublic && begin.IsStatic, Is.True);
            Assert.That(begin.GetGenericArguments(), Has.Length.EqualTo(arity + 1));
            Assert.That(begin.ReturnType, Is.EqualTo(scenario.StateType));
            var beginParameters = begin.GetParameters();
            Assert.That(beginParameters, Has.Length.EqualTo(arity + 1));
            Assert.That(beginParameters[0].ParameterType.IsGenericParameter && beginParameters[0].ParameterType.GenericParameterPosition == 0, Is.True);
            for (var i = 1; i <= arity; i++)
            {
                var parameterType = beginParameters[i].ParameterType;
                Assert.That(parameterType.IsByRef, Is.True, "arg" + i);
                Assert.That(parameterType.GetElementType().GenericParameterPosition, Is.EqualTo(i));
            }

            var ends = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Where(m => m.Name == "OnMethodEnd").OrderBy(m => m.GetParameters().Length).ToList();
            Assert.That(ends, Has.Count.EqualTo(2));
            Assert.That(ends[0].GetGenericArguments(), Has.Length.EqualTo(1));
            Assert.That(ends[1].GetGenericArguments(), Has.Length.EqualTo(2));
            Assert.That(ends[0].ReturnType, Is.EqualTo(scenario.StandIn.GetType("OpenTelemetry.AutoInstrumentation.CallTarget.CallTargetReturn", true)));
            Assert.That(ends[1].ReturnType.GetGenericTypeDefinition(), Is.EqualTo(scenario.StandIn.GetType("OpenTelemetry.AutoInstrumentation.CallTarget.CallTargetReturn`1", true)));
            Assert.That(ends[1].GetParameters()[1].ParameterType.GenericParameterPosition, Is.EqualTo(1));
            foreach (var end in ends)
            {
                var parameters = end.GetParameters();
                Assert.That(parameters[parameters.Length - 2].ParameterType, Is.EqualTo(typeof(Exception)));
                var state = parameters[parameters.Length - 1];
                Assert.That(state.ParameterType.IsByRef && state.ParameterType.GetElementType() == scenario.StateType, Is.True);
                Assert.That(state.IsIn, Is.True);
            }
        }

        Assert.That(scenario.Companion.GetTypes().Select(t => t.FullName), Is.EquivalentTo(new[] { TypeA, TypeB, TypeC }));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(8)]
    public void Write_OnMethodBegin_ForwardsSiteIndexInstanceAndArgs(int arity)
    {
        var scenario = Scenario(new DistroCompanionType(TypeA, arity, 41), new DistroCompanionType(TypeB, arity, 1234567));
        var argumentTypes = new[] { typeof(int), typeof(string), typeof(long), typeof(object), typeof(Guid), typeof(string), typeof(double), typeof(int[]) }.Take(arity).ToArray();
        var arguments = new object[] { 5, "two", 3L, new object(), Guid.NewGuid(), null, 7.5, new[] { 8 } }.Take(arity).ToArray();
        var instance = new object();

        foreach (var (name, siteIndex) in new[] { (TypeA, 41), (TypeB, 1234567) })
        {
            var integration = scenario.Companion.GetType(name, throwOnError: true);
            var begin = integration.GetMethod("OnMethodBegin").MakeGenericMethod(new[] { typeof(object) }.Concat(argumentTypes).ToArray());

            var state = begin.Invoke(null, new[] { instance }.Concat(arguments).ToArray());

            var call = scenario.LastCall();
            Assert.That(call[0], Is.EqualTo("Begin"));
            Assert.That(call[1], Is.SameAs(integration));
            Assert.That(call[2], Is.EqualTo(siteIndex));
            Assert.That(call[3], Is.SameAs(instance));
            Assert.That(call[4], Is.EqualTo(arguments));
            Assert.That(call[5], Is.EqualTo(argumentTypes), "the double sees the real argument types as its type arguments");
            Assert.That(scenario.StateValue(state), Is.EqualTo("state-" + siteIndex), "the double's state is returned unchanged");
        }
    }

    [Test]
    public void Write_OnMethodEnd_VoidAndValue_Forward()
    {
        var scenario = Scenario(new DistroCompanionType(TypeA, 2, 9));

        // CallTargetReturn and CallTargetReturn<T> are ref structs, which reflection cannot return on .NET, so the end
        // methods are called from compiled code, as OTel's emitted IL does.
        var harnessSource = @"
using System;
using OpenTelemetry.AutoInstrumentation.CallTarget;
using NewRelic.OtelDistro.Attr;

public static class Harness
{
    public static void EndVoid(object instance, Exception exception, object stateValue)
    {
        var state = new CallTargetState(null, stateValue);
        CallTargetReturn result = NrAttr_000000000000000A.OnMethodEnd<object>(instance, exception, ref state);
    }

    public static object EndValue(object instance, string returnValue, Exception exception, object stateValue)
    {
        var state = new CallTargetState(null, stateValue);
        CallTargetReturn<string> result = NrAttr_000000000000000A.OnMethodEnd<object, string>(instance, returnValue, exception, ref state);
        return result.GetReturnValue();
    }

    public static object EndValueType(int returnValue, object stateValue)
    {
        var state = new CallTargetState(null, stateValue);
        return NrAttr_000000000000000A.OnMethodEnd<object, int>(null, returnValue, null, ref state).GetReturnValue();
    }
}";
        var harness = _loader.Load(DistroAttributeFixtureCompiler.Compile(
            harnessSource,
            "Harness_" + Guid.NewGuid().ToString("N"),
            extraReferences: new[] { DistroAttributeFixtureCompiler.ReferenceTo(scenario.StandInImage), DistroAttributeFixtureCompiler.ReferenceTo(scenario.CompanionImage) }))
            .GetType("Harness", throwOnError: true);
        var exception = new InvalidOperationException("boom");

        harness.GetMethod("EndVoid").Invoke(null, new object[] { new object(), exception, "void-state" });
        Assert.That(scenario.LastCall(), Is.EqualTo(new object[] { "End", "void-state", exception }));

        var returned = harness.GetMethod("EndValue").Invoke(null, new object[] { new object(), "result", null, "value-state" });
        Assert.That(returned, Is.EqualTo("result"));
        Assert.That(scenario.LastCall(), Is.EqualTo(new object[] { "End`1", "value-state", typeof(string), "result", null }));

        returned = harness.GetMethod("EndValueType").Invoke(null, new object[] { 42, "int-state" });
        Assert.That(returned, Is.EqualTo(42));
        Assert.That(scenario.LastCall(), Is.EqualTo(new object[] { "End`1", "int-state", typeof(int), 42, null }));
    }

    [Test]
    public void Write_Signed_HasPublicKeyTokenOfEmbeddedKey()
    {
        var signer = DistroStrongNameSigner.FromEmbeddedKey();
        var scenario = Scenario(signer, new DistroCompanionType(TypeA, 1, 3));

        // NewRelic.Api.Agent is signed by the C# compiler with the same key.
        var compilerSigned = typeof(global::NewRelic.Api.Agent.TraceAttribute).Assembly.GetName();
        var name = scenario.Companion.GetName();
        Assert.That(name.GetPublicKey(), Is.EqualTo(compilerSigned.GetPublicKey()));
        Assert.That(name.GetPublicKeyToken(), Is.EqualTo(compilerSigned.GetPublicKeyToken()));
        Assert.That(name.GetPublicKeyToken(), Is.EqualTo(signer.PublicKeyToken));

        using var reader = new PEReader(new MemoryStream(scenario.CompanionImage));
        Assert.That(reader.PEHeaders.CorHeader.Flags.HasFlag(CorFlags.StrongNameSigned), Is.True);
        Assert.That(reader.PEHeaders.CorHeader.StrongNameSignatureDirectory.Size, Is.EqualTo(128));

        // A signed companion still runs.
        scenario.Companion.GetType(TypeA, true).GetMethod("OnMethodBegin").MakeGenericMethod(typeof(object), typeof(int)).Invoke(null, new object[] { null, 1 });
        Assert.That(scenario.LastCall()[2], Is.EqualTo(3));
    }

    [Test]
    public void Write_Unsigned_HasNoPublicKey()
    {
        var scenario = Scenario(new DistroCompanionType(TypeA, 0, 0));

        Assert.That(scenario.Companion.GetName().GetPublicKey(), Is.Empty);
        Assert.That(scenario.Companion.GetName().GetPublicKeyToken(), Is.Empty);
        using var reader = new PEReader(new MemoryStream(scenario.CompanionImage));
        Assert.That(reader.PEHeaders.CorHeader.Flags.HasFlag(CorFlags.StrongNameSigned), Is.False);
        Assert.That(reader.PEHeaders.CorHeader.StrongNameSignatureDirectory.Size, Is.Zero);
    }

    [Test]
    public void Write_AssemblyNameAndVersion_AsGiven()
    {
        var companionName = DistroAttributeNames.CompanionName("0123456789ABCDEF", 2) + "_" + Guid.NewGuid().ToString("N");
        var scenario = Scenario(null, companionName, new DistroCompanionType(TypeA, 0, 0));

        var name = scenario.Companion.GetName();
        Assert.That(name.Name, Is.EqualTo(companionName));
        Assert.That(name.Version, Is.EqualTo(new Version(1, 0, 0, 0)));
        Assert.That(name.CultureName, Is.Empty);

        using var reader = new PEReader(new MemoryStream(scenario.CompanionImage));
        var metadata = reader.GetMetadataReader();
        Assert.That(metadata.GetString(metadata.GetModuleDefinition().Name), Is.EqualTo(companionName + ".dll"));
        Assert.That(reader.PEHeaders.IsDll, Is.True);
        Assert.That(reader.PEHeaders.CorHeader.Flags.HasFlag(CorFlags.ILOnly), Is.True);
    }

    [Test]
    public void Write_TypeWithoutNamespace_IsEmittedInTheGlobalNamespace()
    {
        var scenario = Scenario(new DistroCompanionType("NrAttr_Global", 0, 5));

        var type = scenario.Companion.GetType("NrAttr_Global", throwOnError: true);
        Assert.That(type.Namespace, Is.Null);
        type.GetMethod("OnMethodBegin").MakeGenericMethod(typeof(object)).Invoke(null, new object[] { null });
        Assert.That(scenario.LastCall()[2], Is.EqualTo(5));
    }

    [Test]
    public void Write_CallTargetAndOtelInOneAssembly_SharesOneReference()
    {
        var scenario = Scenario(new DistroCompanionType(TypeA, 0, 0));

        using var reader = new PEReader(new MemoryStream(scenario.CompanionImage));
        var metadata = reader.GetMetadataReader();
        var references = metadata.AssemblyReferences.Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name)).ToList();
        Assert.That(references, Is.EquivalentTo(new[] { typeof(object).Assembly.GetName().Name, scenario.StandIn.GetName().Name }));
    }

    [Test]
    public void Write_CallTargetInAnotherAssembly_ReferencesBoth()
    {
        var otelName = "OtherOtel_" + Guid.NewGuid().ToString("N") + ", Version=1.2.3.4, Culture=neutral, PublicKeyToken=c0c5d7ab8fe2b5d4";
        var image = DistroCompanionWriter.Write(
            "Companion", new[] { new DistroCompanionType(TypeA, 0, 0) }, new DistroCallTargetReference("Plugin, Version=5.6.7.8, Culture=neutral, PublicKeyToken=null", "Ns.CallTarget"), otelName, null);

        using var reader = new PEReader(new MemoryStream(image));
        var metadata = reader.GetMetadataReader();
        var references = metadata.AssemblyReferences.Select(h => metadata.GetAssemblyReference(h)).ToDictionary(r => metadata.GetString(r.Name));
        Assert.That(references.Keys, Is.EquivalentTo(new[] { typeof(object).Assembly.GetName().Name, "Plugin", new AssemblyName(otelName).Name }));
        Assert.That(references["Plugin"].Version, Is.EqualTo(new Version(5, 6, 7, 8)));
        Assert.That(references["Plugin"].PublicKeyOrToken.IsNil, Is.True);
        var otel = references[new AssemblyName(otelName).Name];
        Assert.That(otel.Version, Is.EqualTo(new Version(1, 2, 3, 4)));
        Assert.That(metadata.GetBlobBytes(otel.PublicKeyOrToken), Is.EqualTo(new byte[] { 0xc0, 0xc5, 0xd7, 0xab, 0x8f, 0xe2, 0xb5, 0xd4 }));
    }

    [Test]
    public void Write_ReferenceWithoutVersionOrWithCulture_IsWrittenAsGiven()
    {
        var image = DistroCompanionWriter.Write(
            "Companion", new[] { new DistroCompanionType(TypeA, 0, 0) }, new DistroCallTargetReference("Plugin", "Ns.CallTarget"), "Otel, Version=2.0.0.0, Culture=de-DE, PublicKeyToken=null", null);

        using var reader = new PEReader(new MemoryStream(image));
        var metadata = reader.GetMetadataReader();
        var references = metadata.AssemblyReferences.Select(h => metadata.GetAssemblyReference(h)).ToDictionary(r => metadata.GetString(r.Name));
        Assert.That(references["Plugin"].Version, Is.EqualTo(new Version(0, 0, 0, 0)));
        Assert.That(references["Plugin"].Culture.IsNil, Is.True);
        Assert.That(metadata.GetString(references["Otel"].Culture), Is.EqualTo("de-DE"));
        Assert.That(references["Otel"].PublicKeyOrToken.IsNil, Is.True);
    }

    [Test]
    public void Write_NullArguments_Throw()
    {
        var types = new[] { new DistroCompanionType(TypeA, 0, 0) };
        var callTarget = new DistroCallTargetReference("A", "B.C");

        Assert.Multiple(() =>
        {
            Assert.That(() => DistroCompanionWriter.Write(null, types, callTarget, "O", null), Throws.ArgumentNullException);
            Assert.That(() => DistroCompanionWriter.Write("N", null, callTarget, "O", null), Throws.ArgumentNullException);
            Assert.That(() => DistroCompanionWriter.Write("N", types, null, "O", null), Throws.ArgumentNullException);
            Assert.That(() => DistroCompanionWriter.Write("N", types, callTarget, null, null), Throws.ArgumentNullException);
            Assert.That(() => DistroCompanionWriter.Write("N", new DistroCompanionType[] { null }, callTarget, "O", null), Throws.ArgumentNullException);
        });
    }

    [Test]
    public void Write_DuplicateTypeName_Throws()
    {
        var types = new[] { new DistroCompanionType(TypeA, 0, 0), new DistroCompanionType(TypeA, 1, 1) };

        Assert.That(() => DistroCompanionWriter.Write("N", types, new DistroCallTargetReference("A", "B.C"), "O", null), Throws.ArgumentException.With.Message.Contains(TypeA));
    }

    [Test]
    public void CompanionType_KeepsValues()
    {
        var type = new DistroCompanionType(TypeA, 8, 99);

        Assert.That((type.TypeName, type.Arity, type.SiteIndex), Is.EqualTo((TypeA, 8, 99)));
    }

    [TestCase(-1)]
    [TestCase(9)]
    public void CompanionType_ArityOutOfRange_Throws(int arity)
    {
        Assert.That(() => new DistroCompanionType(TypeA, arity, 0), Throws.InstanceOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void CompanionType_EmptyName_Throws()
    {
        Assert.That(() => new DistroCompanionType(null, 0, 0), Throws.ArgumentNullException);
        Assert.That(() => new DistroCompanionType("", 0, 0), Throws.ArgumentException);
    }

    [Test]
    public void CallTargetReference_KeepsValues_AndRejectsNulls()
    {
        var reference = new DistroCallTargetReference("Asm, Version=1.0.0.0", "Ns.Type");

        Assert.That((reference.AssemblyFullName, reference.TypeFullName), Is.EqualTo(("Asm, Version=1.0.0.0", "Ns.Type")));
        Assert.That(() => new DistroCallTargetReference(null, "Ns.Type"), Throws.ArgumentNullException);
        Assert.That(() => new DistroCallTargetReference("Asm", null), Throws.ArgumentNullException);
    }

    private CompanionScenario Scenario(params DistroCompanionType[] types) => Scenario(null, types);

    private CompanionScenario Scenario(DistroStrongNameSigner signer, params DistroCompanionType[] types) =>
        Scenario(signer, "Companion_" + Guid.NewGuid().ToString("N"), types);

    private CompanionScenario Scenario(DistroStrongNameSigner signer, string companionName, params DistroCompanionType[] types)
    {
        // On .NET Framework a strong-named assembly can only bind to strong-named ones (as the real plugin and OTel are).
        var standInImage = DistroCompanionStandIn.Compile("OtelStandIn_" + Guid.NewGuid().ToString("N"), strongNamed: signer != null);
        var standIn = _loader.Load(standInImage);
        var standInName = standIn.GetName().FullName;
        var companionImage = DistroCompanionWriter.Write(companionName, types, new DistroCallTargetReference(standInName, CallTargetTypeName), standInName, signer);
        return new CompanionScenario(standInImage, standIn, companionImage, _loader.Load(companionImage));
    }

    private sealed class CompanionScenario
    {
        public CompanionScenario(byte[] standInImage, Assembly standIn, byte[] companionImage, Assembly companion)
        {
            StandInImage = standInImage;
            StandIn = standIn;
            CompanionImage = companionImage;
            Companion = companion;
            StateType = standIn.GetType("OpenTelemetry.AutoInstrumentation.CallTarget.CallTargetState", true);
        }

        public byte[] StandInImage { get; }

        public Assembly StandIn { get; }

        public byte[] CompanionImage { get; }

        public Assembly Companion { get; }

        public Type StateType { get; }

        public object[] LastCall()
        {
            var calls = (IList)StandIn.GetType(CallTargetTypeName, true).GetField("Calls").GetValue(null);
            Assert.That(calls, Is.Not.Empty, "the call target was not called");
            return (object[])calls[calls.Count - 1];
        }

        public object StateValue(object state) => StateType.GetProperty("State").GetValue(state);
    }
}
