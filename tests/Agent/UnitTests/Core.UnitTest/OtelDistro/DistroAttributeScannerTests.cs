// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using NewRelic.Agent.Core.Tracer;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroAttributeScannerTests
{
    private const uint OtherTransactionFlags = (uint)(TracerFlags.AttributeInstrumentation | TracerFlags.OtherTransaction);
    private const uint WebTransactionFlags = (uint)(TracerFlags.AttributeInstrumentation | TracerFlags.WebTransaction);
    private const uint TraceFlags = (uint)TracerFlags.AttributeInstrumentation;

    private static readonly MetadataReference _apiAgentReference = MetadataReference.CreateFromFile(typeof(global::NewRelic.Api.Agent.TraceAttribute).Assembly.Location);

    private static IReadOnlyList<DistroAttributedMethod> ScanImage(byte[] image)
    {
        using var stream = new MemoryStream(image);
        return DistroAttributeScanner.Scan(stream);
    }

    // The fixture uses the real NewRelic.Api.Agent assembly, so the attributes are TypeRefs like in a customer assembly.
    private static IReadOnlyList<DistroAttributedMethod> Scan(string source, params MetadataReference[] extraReferences)
    {
        var references = new List<MetadataReference> { _apiAgentReference };
        references.AddRange(extraReferences);
        return ScanImage(DistroAttributeFixtureCompiler.Compile("using System;\nusing NewRelic.Api.Agent;\n" + source, extraReferences: references));
    }

    private static DistroAttributedMethod Single(IReadOnlyList<DistroAttributedMethod> methods, string methodName) =>
        methods.Single(m => m.MethodName == methodName);

    private static void AssertSkipped(DistroAttributedMethod method, string reasonFragment)
    {
        Assert.That(method.SkipReason, Is.Not.Null);
        Assert.That(method.SkipReason, Does.Contain(reasonFragment));
    }

    // ---- attributes and flags ----

    [Test]
    public void Scan_Transaction_SetsOtherTransactionFlags()
    {
        var methods = Scan("namespace Acme { public class Orders { [Transaction] public void Process() { } } }");

        var method = Single(methods, "Process");
        Assert.Multiple(() =>
        {
            Assert.That(methods, Has.Count.EqualTo(1));
            Assert.That(method.AssemblyName, Is.EqualTo("Fixture"));
            Assert.That(method.TypeName, Is.EqualTo("Acme.Orders"));
            Assert.That(method.Arity, Is.EqualTo(0));
            Assert.That(method.ParameterTypeNames, Is.Empty);
            Assert.That(method.TracerFlags, Is.EqualTo(OtherTransactionFlags));
            Assert.That(method.SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_TransactionWebTrue_SetsWebTransactionFlags()
    {
        var methods = Scan("public class Orders { [Transaction(Web = true)] public void Process() { } }");

        Assert.That(Single(methods, "Process").TracerFlags, Is.EqualTo(WebTransactionFlags));
    }

    [Test]
    public void Scan_TransactionWebFalse_SetsOtherTransactionFlags()
    {
        var methods = Scan("public class Orders { [Transaction(Web = false)] public void Process() { } }");

        Assert.That(Single(methods, "Process").TracerFlags, Is.EqualTo(OtherTransactionFlags));
    }

    [Test]
    public void Scan_Trace_SetsAttributeInstrumentationOnly()
    {
        var methods = Scan("public class Orders { [Trace] public void Process() { } }");

        Assert.That(Single(methods, "Process").TracerFlags, Is.EqualTo(TraceFlags));
    }

    [Test]
    public void Scan_BothAttributes_TransactionWins()
    {
        var methods = Scan(@"
public class Orders
{
    [Trace] [Transaction] public void TraceFirst() { }
    [Transaction(Web = true)] [Trace] public void TransactionFirst() { }
}");

        Assert.Multiple(() =>
        {
            Assert.That(Single(methods, "TraceFirst").TracerFlags, Is.EqualTo(OtherTransactionFlags));
            Assert.That(Single(methods, "TransactionFirst").TracerFlags, Is.EqualTo(WebTransactionFlags));
        });
    }

    [Test]
    public void Scan_CustomerDefinedSameNamedAttribute_IsMatched()
    {
        // No NewRelic.Api.Agent reference at all: the attribute types are TypeDefs in the fixture itself.
        var image = DistroAttributeFixtureCompiler.Compile(@"
using System;
namespace NewRelic.Api.Agent
{
    public class TraceAttribute : Attribute { }
    public class TransactionAttribute : Attribute { public bool Web { get; set; } }
}
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Trace] public void Traced() { }
        [NewRelic.Api.Agent.Transaction(Web = true)] public void Web() { }
    }
}");

        var methods = ScanImage(image);

        Assert.Multiple(() =>
        {
            Assert.That(Single(methods, "Traced").TracerFlags, Is.EqualTo(TraceFlags));
            Assert.That(Single(methods, "Web").TracerFlags, Is.EqualTo(WebTransactionFlags));
        });
    }

    [Test]
    public void Scan_CustomerAttributeWithoutBooleanWebArgument_IsOtherTransaction()
    {
        var image = DistroAttributeFixtureCompiler.Compile(@"
using System;
namespace NewRelic.Api.Agent
{
    public class TransactionAttribute : Attribute
    {
        public string Name { get; set; }
        public string Web { get; set; }
    }
}
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Transaction(Name = ""a"")] public void OnlyOtherArgument() { }
        [NewRelic.Api.Agent.Transaction(Web = ""yes"")] public void WebIsNotABoolean() { }
    }
}");

        var methods = ScanImage(image);

        Assert.Multiple(() =>
        {
            Assert.That(Single(methods, "OnlyOtherArgument").TracerFlags, Is.EqualTo(OtherTransactionFlags));
            Assert.That(Single(methods, "WebIsNotABoolean").TracerFlags, Is.EqualTo(OtherTransactionFlags));
        });
    }

    [Test]
    public void Scan_CustomerAttributeWithComplexConstructorArguments_StillReadsWeb()
    {
        var image = DistroAttributeFixtureCompiler.Compile(@"
using System;
namespace NewRelic.Api.Agent
{
    public enum Mode { First, Second }
    public class TransactionAttribute : Attribute
    {
        public TransactionAttribute(Type type, string[] names, DateTimeKind kind, Mode mode, object boxed) { }
        public bool Web { get; set; }
    }
}
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Transaction(typeof(string), new[] { ""a"", ""b"" }, DateTimeKind.Utc, NewRelic.Api.Agent.Mode.Second, typeof(int), Web = true)]
        public void Process() { }
    }
}");

        Assert.That(Single(ScanImage(image), "Process").TracerFlags, Is.EqualTo(WebTransactionFlags));
    }

    [Test]
    public void Scan_CustomerAttributeWhoseArgumentsCannotBeDecoded_FallsBackToOtherTransaction()
    {
        // The scanner decodes every enum argument as an Int32. A byte-based enum from another assembly makes the blob
        // shorter than that, so the decode fails; the method must still be reported, with the default transaction kind.
        var stub = DistroAttributeFixtureCompiler.Compile("namespace Stub { public enum Small : byte { A = 1 } }", "StubEnums");
        var image = DistroAttributeFixtureCompiler.Compile(
            @"
using System;
namespace NewRelic.Api.Agent
{
    public class TransactionAttribute : Attribute
    {
        public TransactionAttribute(Stub.Small small) { }
        public bool Web { get; set; }
    }
}
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Transaction(Stub.Small.A)]
        public void Process() { }
    }
}",
            extraReferences: new[] { DistroAttributeFixtureCompiler.ReferenceTo(stub) });

        var method = Single(ScanImage(image), "Process");

        Assert.Multiple(() =>
        {
            Assert.That(method.TracerFlags, Is.EqualTo(OtherTransactionFlags));
            Assert.That(method.SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_AttributeDecodeFailsWithNonBadImageFormatException_StillReturnsTheMethod()
    {
        // A customer-defined attribute whose int[] argument has its element count patched to Int32.MaxValue: the decoder
        // fails allocating the array with an OutOfMemoryException (not a BadImageFormatException). Scan must never throw.
        var image = DistroAttributeFixtureCompiler.Compile(@"
using System;
namespace NewRelic.Api.Agent
{
    public class TransactionAttribute : Attribute
    {
        public TransactionAttribute(int[] values) { }
        public bool Web { get; set; }
    }
}
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Transaction(new[] { 0x5A5A5A5A }, Web = true)]
        public void Process() { }
    }
}");
        // blob: prolog 01 00, count 01 00 00 00, element 5A 5A 5A 5A
        var pattern = new byte[] { 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x5A, 0x5A, 0x5A, 0x5A };
        var offset = IndexOf(image, pattern);
        Assert.That(offset, Is.GreaterThanOrEqualTo(0), "attribute blob not found in the fixture image");
        image[offset + 2] = 0xFF;
        image[offset + 3] = 0xFF;
        image[offset + 4] = 0xFF;
        image[offset + 5] = 0x7F;

        var method = Single(ScanImage(image), "Process");

        Assert.Multiple(() =>
        {
            Assert.That(method.TracerFlags, Is.EqualTo(OtherTransactionFlags));
            Assert.That(method.SkipReason, Is.Null);
        });
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (var i = 0; i <= data.Length - pattern.Length; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Length && match; j++)
            {
                match = data[i + j] == pattern[j];
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }

    [Test]
    public void Scan_GenericAttributeOnTracedMethod_IsIgnoredAndTraceStillFound()
    {
        // A generic attribute's constructor is a member of a TypeSpec, which can never be one of ours.
        var methods = Scan(@"
public class Marker<T> : Attribute { }
public class Orders { [Marker<int>] [Trace] public void Process() { } }");

        Assert.That(Single(methods, "Process").TracerFlags, Is.EqualTo(TraceFlags));
    }

    [Test]
    public void Scan_OnlyAttributedMethodsAreReturned()
    {
        var methods = Scan(@"
public class Orders
{
    [Obsolete] public void Other() { }
    public void Plain() { }
    [Trace] public void Traced() { }
}");

        Assert.That(methods.Select(m => m.MethodName), Is.EqualTo(new[] { "Traced" }));
    }

    [Test]
    public void Scan_NoAttributeTypeReference_ReturnsEmptyWithoutWalkingMethods()
    {
        var image = DistroAttributeFixtureCompiler.Compile("public class Orders { [System.Obsolete] public void Process() { } public void Other(int a) { } }");

        Assert.That(ScanImage(image), Is.Empty);
    }

    [Test]
    public void Scan_AttributeTypeReferencedButNoMethodAttributed_ReturnsEmpty()
    {
        var methods = Scan("public class Orders { public void Process() { } public Type Holder => typeof(TraceAttribute); }");

        Assert.That(methods, Is.Empty);
    }

    [Test]
    public void Scan_SameNamedAttributeInOtherNamespace_IsNotMatched()
    {
        var image = DistroAttributeFixtureCompiler.Compile(@"
using System;
namespace Other { public class TraceAttribute : Attribute { } public class TransactionAttribute : Attribute { } }
namespace Acme { public class Orders { [Other.Trace] public void A() { } [Other.Transaction] public void B() { } } }");

        Assert.That(ScanImage(image), Is.Empty);
    }

    [Test]
    public void Scan_NetModuleWithoutAssemblyManifest_ReturnsEmpty()
    {
        var image = DistroAttributeFixtureCompiler.Compile(
            "using NewRelic.Api.Agent;\npublic class Orders { [Trace] public void Process() { } }",
            extraReferences: new[] { _apiAgentReference },
            outputKind: OutputKind.NetModule);

        Assert.That(ScanImage(image), Is.Empty);
    }

    [Test]
    public void Scan_PeFileWithoutManagedMetadata_ReturnsEmpty()
    {
        var native = Path.Combine(System.Environment.SystemDirectory, "kernel32.dll");
        Assume.That(File.Exists(native), "needs a native PE file");

        using var stream = File.OpenRead(native);

        Assert.That(DistroAttributeScanner.Scan(stream), Is.Empty);
    }

    [Test]
    public void Scan_NotAPeImage_ThrowsBadImageFormat()
    {
        using var stream = new MemoryStream(new byte[] { 1, 2, 3, 4 });

        Assert.Throws<BadImageFormatException>(() => DistroAttributeScanner.Scan(stream));
    }

    [Test]
    public void Scan_LeavesTheStreamOpen()
    {
        var image = DistroAttributeFixtureCompiler.Compile("public class Orders { }");
        using var stream = new MemoryStream(image);

        DistroAttributeScanner.Scan(stream);

        Assert.That(stream.CanRead, Is.True);
    }

    // ---- methods OTel cannot or must not target ----

    [Test]
    public void Scan_NineParameters_Skipped()
    {
        var methods = Scan(@"
public class Orders
{
    [Trace] public void Nine(int a, int b, int c, int d, int e, int f, int g, int h, int i) { }
    [Trace] public void Eight(int a, int b, int c, int d, int e, int f, int g, int h) { }
}");

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "Nine"), "more than 8 parameters");
            Assert.That(Single(methods, "Nine").Arity, Is.EqualTo(9));
            Assert.That(Single(methods, "Eight").SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_AbstractMethod_Skipped()
    {
        var methods = Scan("public abstract class Orders { [Trace] public abstract void Process(); }");

        Assert.That(Single(methods, "Process").SkipReason, Is.EqualTo("abstract or interface method"));
    }

    [Test]
    public void Scan_InterfaceMethod_Skipped()
    {
        // A normal interface method declaration is abstract (no body), so it is rejected by the abstract check with the
        // existing reason text.
        var methods = Scan("public interface IOrders { [Trace] void Process(); }");

        Assert.That(Single(methods, "Process").SkipReason, Is.EqualTo("abstract or interface method"));
    }

#if NET5_0_OR_GREATER
    // A C# default interface method is non-abstract and carries an IL body, so - unlike an abstract interface method -
    // it must be eligible (agent mode instruments it; the distro now does too). Compiling a default interface method
    // needs runtime support for it, which only the NET5+ reference assemblies provide, hence the guard.
    [Test]
    public void Scan_DefaultInterfaceMethodWithBody_IsEligible()
    {
        var methods = Scan("public interface IOrders { [Trace] void Process() { } }");

        Assert.That(Single(methods, "Process").SkipReason, Is.Null);
    }
#endif

    [Test]
    public void Scan_ExternMethod_Skipped()
    {
        var methods = Scan(@"
using System.Runtime.InteropServices;
public class Native { [Trace] [DllImport(""kernel32"")] public static extern int GetTickCount(); }");

        AssertSkipped(Single(methods, "GetTickCount"), "no method body");
    }

    [Test]
    public void Scan_GenericMethod_Skipped()
    {
        var methods = Scan("public class Orders { [Trace] public T Echo<T>(T value, T[] many) => value; }");

        var method = Single(methods, "Echo");
        Assert.Multiple(() =>
        {
            AssertSkipped(method, "generic method");
            Assert.That(method.ParameterTypeNames, Is.EqualTo(new[] { "!!0", "!!0[]" }));
        });
    }

    [Test]
    public void Scan_StructNestedInGenericType_Skipped()
    {
        var methods = Scan(@"
public class Outer<T>
{
    public struct Inner { [Trace] public void InGenericStruct() { } }
    public class InnerClass { [Trace] public void InGenericClass() { } }
    public class DerivedFromLocal : Local { [Trace] public void InDerivedFromLocal() { } }
    public class DerivedFromForeign : System.IO.EndOfStreamException { [Trace] public void InDerivedFromForeign() { } }
    public class DerivedFromInstantiation : System.Collections.Generic.List<int> { [Trace] public void InDerivedFromInstantiation() { } }
}
public class Local { }
public class PlainOuter
{
    public struct Inner { [Trace] public void InPlainStruct() { } }
}
public struct TopLevel { [Trace] public void InTopLevelStruct() { } }");

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "InGenericStruct"), "struct nested in a generic type");
            Assert.That(Single(methods, "InGenericStruct").TypeName, Is.EqualTo("Outer`1+Inner"));
            Assert.That(Single(methods, "InGenericClass").SkipReason, Is.Null);
            Assert.That(Single(methods, "InDerivedFromLocal").SkipReason, Is.Null);
            Assert.That(Single(methods, "InDerivedFromForeign").SkipReason, Is.Null);
            Assert.That(Single(methods, "InDerivedFromInstantiation").SkipReason, Is.Null);
            Assert.That(Single(methods, "InPlainStruct").SkipReason, Is.Null);
            Assert.That(Single(methods, "InTopLevelStruct").SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_SpanParameter_Skipped()
    {
        var references = new List<MetadataReference>();
#if NETFRAMEWORK
        // Span<T> lives in the System.Memory package on .NET Framework; give the fixture compiler that assembly.
        references.Add(MetadataReference.CreateFromFile(typeof(Span<int>).Assembly.Location));
#endif
        var methods = Scan(@"
public class Orders
{
    [Trace] public void Writable(Span<byte> buffer) { }
    [Trace] public void ReadOnly(int count, ReadOnlySpan<char> text) { }
    [Trace] public void ByRef(ref Span<byte> buffer) { }
    [Trace] public void Typed(TypedReference reference) { }
    [Trace] public void OwnRefStruct(Cursor cursor) { }
    [Trace] public void OwnGenericRefStruct(Window<int> window) { }
    [Trace] public void OwnPlainStruct(Plain plain) { }
    [Trace] public void ObsoleteStruct(Old old) { }
    [Trace] public void SpecialNameStruct(Special special) { }
}
[Obsolete] public struct Old { public int Value; }
[System.Runtime.CompilerServices.SpecialName] public struct Special { public int Value; }
public ref struct Cursor { public int Position; }
public ref struct Window<T> { public int Offset; }
public struct Plain { public int Value; }", references.ToArray());

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "Writable"), "ref struct parameter");
            AssertSkipped(Single(methods, "ReadOnly"), "ref struct parameter");
            AssertSkipped(Single(methods, "ByRef"), "ref struct parameter");
            AssertSkipped(Single(methods, "Typed"), "ref struct parameter");
            AssertSkipped(Single(methods, "OwnRefStruct"), "ref struct parameter");
            AssertSkipped(Single(methods, "OwnGenericRefStruct"), "ref struct parameter");
            Assert.That(Single(methods, "OwnPlainStruct").SkipReason, Is.Null);
            Assert.That(Single(methods, "ObsoleteStruct").SkipReason, Is.Null);
            Assert.That(Single(methods, "SpecialNameStruct").SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_SpanReturn_Skipped()
    {
        var references = new List<MetadataReference>();
#if NETFRAMEWORK
        references.Add(MetadataReference.CreateFromFile(typeof(Span<int>).Assembly.Location));
#endif
        var methods = Scan(@"
public class Orders
{
    private readonly byte[] _data = new byte[4];
    [Trace] public Span<byte> Writable() => _data;
    [Trace] public ReadOnlySpan<byte> ReadOnly(int count) => _data;
    [Trace] public ref Span<byte> ByRef(ref Span<byte> buffer) => ref buffer;
    [Trace] public Cursor OwnRefStruct() => default;
    [Trace] public void Fine() { }
}
public ref struct Cursor { public int Position; }", references.ToArray());

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "Writable"), "ref struct return type");
            AssertSkipped(Single(methods, "ReadOnly"), "ref struct return type");
            AssertSkipped(Single(methods, "ByRef"), "ref struct parameter");
            AssertSkipped(Single(methods, "OwnRefStruct"), "ref struct return type");
            Assert.That(Single(methods, "Fine").SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_SpanParameterFromRuntimeAssembly_IsATypeRefAndSkipped()
    {
        // The fixture compiles against the real runtime Span<T>, so the parameter is a TypeRef (not a local definition).
        var references = new List<MetadataReference>();
#if NETFRAMEWORK
        references.Add(MetadataReference.CreateFromFile(typeof(Span<int>).Assembly.Location));
#endif
        var methods = Scan("public class Orders { [Trace] public void Process(ReadOnlySpan<char> text) { } }", references.ToArray());

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "Process"), "ref struct parameter");
            Assert.That(Single(methods, "Process").ParameterTypeNames, Is.EqualTo(new[] { "System.ReadOnlySpan`1[System.Char]" }));
        });
    }

    [Test]
    public void Scan_PointerReturn_Skipped()
    {
        var methods = Scan(@"
public unsafe class Orders
{
    [Trace] public int* Pointer() => null;
    [Trace] public void* VoidPointer() => null;
    [Trace] public delegate*<int, void> FunctionPointer() => null;
}");

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "Pointer"), "pointer return type");
            AssertSkipped(Single(methods, "VoidPointer"), "pointer return type");
            AssertSkipped(Single(methods, "FunctionPointer"), "pointer return type");
        });
    }

    [Test]
    public void Scan_MethodOnRefStruct_Skipped()
    {
        var methods = Scan(@"
public ref struct Cursor
{
    public int Position;
    [Trace] public void Advance() { }
    public ref struct Nested { [Trace] public void Step() { } }
}
public struct Plain { [Trace] public void Advance() { } }");

        Assert.Multiple(() =>
        {
            AssertSkipped(methods.Single(m => m.TypeName == "Cursor" && m.MethodName == "Advance"), "declaring type is a ref struct");
            AssertSkipped(methods.Single(m => m.TypeName == "Cursor+Nested"), "declaring type is a ref struct");
            Assert.That(methods.Single(m => m.TypeName == "Plain").SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_StaticMethodOfStruct_Skipped()
    {
        // OTel's rewriter returns S_FALSE: "Static methods in a ValueType cannot be instrumented".
        var methods = Scan(@"
public struct Plain
{
    [Trace] public static void StaticOnStruct() { }
    [Trace] public void InstanceOnStruct() { }
}
public class Orders { [Trace] public static void StaticOnClass() { } }");

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "StaticOnStruct"), "static method of a struct");
            Assert.That(Single(methods, "InstanceOnStruct").SkipReason, Is.Null);
            Assert.That(Single(methods, "StaticOnClass").SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_InstanceMethodOfGenericStruct_Skipped()
    {
        // OTel's rewriter returns S_FALSE for an instance method of a generic struct (it has only the open TypeDef).
        var methods = Scan(@"
public struct Box<T>
{
    [Trace] public void InGenericStruct() { }
    [Trace] public static void StaticInGenericStruct() { }
}
public class Repo<T> { [Trace] public void InGenericClass() { } }");

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "InGenericStruct"), "instance method of a generic struct");
            Assert.That(Single(methods, "InGenericStruct").TypeName, Is.EqualTo("Box`1"));
            AssertSkipped(Single(methods, "StaticInGenericStruct"), "static method of a struct");
            Assert.That(Single(methods, "InGenericClass").SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_Constructors_StaticSkippedInstanceKept()
    {
        // The shipped attributes target methods only; a customer-defined same-named attribute can sit on constructors.
        // OTel ships instance-constructor CallTarget integrations (for example Kafka's consumer .ctor), and targets no .cctor.
        var image = DistroAttributeFixtureCompiler.Compile(@"
using System;
namespace NewRelic.Api.Agent
{
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor)]
    public class TraceAttribute : Attribute { }
}
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Trace] static Orders() { }
        [NewRelic.Api.Agent.Trace] public Orders() { }
    }
}");

        var methods = ScanImage(image);

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, ".cctor"), "static constructor");
            Assert.That(Single(methods, ".ctor").SkipReason, Is.Null);
        });
    }

    [Test]
    public void Scan_PointerParameter_Skipped()
    {
        var methods = Scan(@"
public unsafe class Orders
{
    [Trace] public void Pointer(int* value) { }
    [Trace] public void VoidPointer(void* value) { }
    [Trace] public void PointerArray(int*[] values) { }
    [Trace] public void FunctionPointer(delegate*<int, void> callback) { }
}");

        Assert.Multiple(() =>
        {
            AssertSkipped(Single(methods, "Pointer"), "pointer parameter");
            AssertSkipped(Single(methods, "VoidPointer"), "pointer parameter");
            AssertSkipped(Single(methods, "PointerArray"), "pointer parameter");
            AssertSkipped(Single(methods, "FunctionPointer"), "pointer parameter");
        });
    }

    // ---- name formatting (OTel native matcher spelling) ----

    [Test]
    public void Scan_NestedAndGenericDeclaringType_TypeNamesMatchOtelFormat()
    {
        var methods = Scan(@"
namespace Acme.Data
{
    public class Outer
    {
        public class Inner { [Trace] public void InNested() { } }
        public class Deeper { public class Deepest { [Trace] public void InDeep() { } } }
    }
    public class Repo<T> { [Trace] public void InGeneric() { } }
    public class Pair<TKey, TValue> { [Trace] public void InPair() { } }
}
public class GlobalNamespace { [Trace] public void InGlobal() { } }");

        Assert.Multiple(() =>
        {
            Assert.That(Single(methods, "InNested").TypeName, Is.EqualTo("Acme.Data.Outer+Inner"));
            Assert.That(Single(methods, "InDeep").TypeName, Is.EqualTo("Acme.Data.Outer+Deeper+Deepest"));
            Assert.That(Single(methods, "InGeneric").TypeName, Is.EqualTo("Acme.Data.Repo`1"));
            Assert.That(Single(methods, "InPair").TypeName, Is.EqualTo("Acme.Data.Pair`2"));
            Assert.That(Single(methods, "InGlobal").TypeName, Is.EqualTo("GlobalNamespace"));
        });
    }

    [Test]
    public void Scan_ParameterTypeNames_AreFullNames()
    {
        var methods = Scan(@"
using System.Collections.Generic;
namespace Acme
{
    public class Plain
    {
        public class Nested { }
        [Trace] public void NestedInPlain(Nested nested) { }
    }
    public class Repo<T>
    {
        public class Inner { }
        [Trace] public void Mixed(string name, int[] numbers, List<string> list, Dictionary<string, int> map) { }
        [Trace] public void ByRef(ref string a, out int b, in long c) { b = 0; }
        [Trace] public void Arrays(int[,] grid, int[][] jagged, string[,,] cube) { }
        [Trace] public void Generics(T item, List<T> items, Inner inner) { }
        [Trace] public void Referenced(Environment.SpecialFolder folder, Nullable<int> maybe) { }
        [Trace] public void PrimitivesA(bool a, char b, sbyte c, byte d, short e, ushort f, int g, uint h) { }
        [Trace] public void PrimitivesB(long a, ulong b, float c, double d, IntPtr e, UIntPtr f, object g, string h) { }
    }
}");

        Assert.Multiple(() =>
        {
            Assert.That(Single(methods, "Mixed").ParameterTypeNames, Is.EqualTo(new[]
            {
                "System.String",
                "System.Int32[]",
                "System.Collections.Generic.List`1[System.String]",
                "System.Collections.Generic.Dictionary`2[System.String,System.Int32]"
            }));
            Assert.That(Single(methods, "ByRef").ParameterTypeNames, Is.EqualTo(new[] { "System.String&", "System.Int32&", "System.Int64&" }));
            Assert.That(Single(methods, "Arrays").ParameterTypeNames, Is.EqualTo(new[] { "System.Int32[,]", "System.Int32[][]", "System.String[,,]" }));
            Assert.That(Single(methods, "Generics").ParameterTypeNames, Is.EqualTo(new[] { "!0", "System.Collections.Generic.List`1[!0]", "Inner[!0]" }));
            Assert.That(Single(methods, "NestedInPlain").ParameterTypeNames, Is.EqualTo(new[] { "Nested" }));
            Assert.That(Single(methods, "Referenced").ParameterTypeNames, Is.EqualTo(new[] { "SpecialFolder", "System.Nullable`1[System.Int32]" }));
            Assert.That(Single(methods, "PrimitivesA").ParameterTypeNames, Is.EqualTo(new[]
            {
                "System.Boolean", "System.Char", "System.SByte", "System.Byte", "System.Int16", "System.UInt16", "System.Int32", "System.UInt32"
            }));
            Assert.That(Single(methods, "PrimitivesB").ParameterTypeNames, Is.EqualTo(new[]
            {
                "System.Int64", "System.UInt64", "System.Single", "System.Double", "System.IntPtr", "System.UIntPtr", "System.Object", "System.String"
            }));
        });
    }

    [Test]
    public void Scan_ParameterTypesFromOtherAssemblies_UseTheirMetadataNames()
    {
        var stub = DistroAttributeFixtureCompiler.Compile("public class GlobalForeign { }", "StubGlobal");

        var methods = Scan(
            "public class Orders { [Trace] public void Process(GlobalForeign foreign) { } }",
            DistroAttributeFixtureCompiler.ReferenceTo(stub));

        Assert.That(Single(methods, "Process").ParameterTypeNames, Is.EqualTo(new[] { "GlobalForeign" }));
    }

    [Test]
    public void Scan_VirtualMethodWithInParameter_IgnoresTheRequiredModifier()
    {
        // "in" on a virtual method is emitted as modreq(InAttribute) on the by-ref type.
        var methods = Scan("public class Orders { [Trace] public virtual void Process(in int value) { } }");

        Assert.That(Single(methods, "Process").ParameterTypeNames, Is.EqualTo(new[] { "System.Int32&" }));
    }

    // ---- assembly filter ----

    [TestCase("System.Collections")]
    [TestCase("Microsoft.Extensions.Logging")]
    [TestCase("NewRelic.Agent.Core")]
    public void MayHaveAttributes_SystemMicrosoftNewRelicPrefixes_False(string assemblyName)
    {
        Assert.That(DistroAttributeScanner.MayHaveAttributes(assemblyName), Is.False);
    }

    [TestCase("Acme.Orders")]
    [TestCase("System")]
    [TestCase("Systematic.Tools")]
    [TestCase("system.lowercase")]
    [TestCase("NewRelicConsumer")]
    public void MayHaveAttributes_CustomerName_True(string assemblyName)
    {
        Assert.That(DistroAttributeScanner.MayHaveAttributes(assemblyName), Is.True);
    }

    [TestCase(null)]
    [TestCase("")]
    public void MayHaveAttributes_NullOrEmpty_False(string assemblyName)
    {
        Assert.That(DistroAttributeScanner.MayHaveAttributes(assemblyName), Is.False);
    }

    // ---- overloads that print the same signature (one OTel definition rewrites all of them) ----

    private const string NestedInners = "public class Outer1 { public class Inner { } } public class Outer2 { public class Inner { } } ";

    [Test]
    public void Scan_SamePrintedSignature_UnattributedSibling_AttributedOneSkipped()
    {
        var methods = Scan(NestedInners + "public class Orders { [Trace] public void Take(Outer1.Inner item) { } public void Take(Outer2.Inner item) { } }");

        Assert.That(Single(methods, "Take").SkipReason, Is.EqualTo("overloads share a printed signature (Inner); not instrumented"));
    }

    [Test]
    public void Scan_SamePrintedSignature_MixedFlags_BothSkipped()
    {
        var methods = Scan(NestedInners + "public class Orders { [Trace] public void Take(Outer1.Inner item) { } [Transaction] public void Take(Outer2.Inner item) { } }");

        Assert.That(methods.Select(m => m.SkipReason), Is.EqualTo(new[] { "overloads share a printed signature (Inner); not instrumented", "overloads share a printed signature (Inner); not instrumented" }));
        Assert.That(methods.Select(m => m.SharesDefinition), Has.None.True);
    }

    [Test]
    public void Scan_SamePrintedSignature_SameFlags_SecondSharesTheDefinition()
    {
        var methods = Scan(NestedInners + "public class Orders { [Trace] public void Take(Outer1.Inner item) { } [Trace] public void Take(Outer2.Inner item) { } [Trace] public void Take(int id) { } }");

        Assert.Multiple(() =>
        {
            Assert.That(methods.Select(m => m.SkipReason), Has.All.Null);
            Assert.That(methods.Select(m => m.SharesDefinition), Is.EqualTo(new[] { false, true, false }));
            Assert.That(DistroAttributeNames.MethodKey(methods[0]), Is.EqualTo(DistroAttributeNames.MethodKey(methods[1])));
        });
    }

    // A generic and a non-generic overload print alike too; a member skipped for its own reason keeps it, and still
    // makes the group unsafe for the other.
    [Test]
    public void Scan_SamePrintedSignature_GenericOverload_KeepsOwnReasonAndBlocksTheOther()
    {
        var methods = Scan("public class Orders { [Trace] public void Run() { } [Trace] public void Run<T>() { } }");

        Assert.That(methods.Select(m => m.SkipReason), Is.EqualTo(new[] { "overloads share a printed signature (); not instrumented", "generic method" }));
    }

    [Test]
    public void Scan_DifferentPrintedSignatures_Unaffected()
    {
        var methods = Scan("public class Orders { [Trace] public void Run(int id) { } public void Run(string name) { } public void Other() { } }");

        Assert.That(Single(methods, "Run").SkipReason, Is.Null);
        Assert.That(Single(methods, "Run").SharesDefinition, Is.False);
    }

    [Test]
    public void AttributedMethod_SevenArgumentConstructor_DoesNotShare()
    {
        Assert.That(new DistroAttributedMethod("Asm", "Ns.Type", "M", new string[0], 0u, null, 5).SharesDefinition, Is.False);
    }

    // The token lets the distro check the loaded method by reflection (ref structs of a third assembly).
    [Test]
    public void Scan_MetadataToken_IsTheMethodDefinitionToken()
    {
        var image = DistroAttributeFixtureCompiler.Compile(
            "using NewRelic.Api.Agent;\nnamespace Acme { public class Orders { public void Plain() { } [Trace] public void Process(int id) { } [Trace] public void Process(string name) { } } }",
            "TokenFixture_" + Guid.NewGuid().ToString("N"),
            extraReferences: new[] { _apiAgentReference });
        var assembly = System.Reflection.Assembly.Load(image);

        var methods = ScanImage(image);

        Assert.That(methods, Has.Count.EqualTo(2));
        foreach (var method in methods)
        {
            var loaded = assembly.ManifestModule.ResolveMethod(method.MetadataToken);
            Assert.That(loaded.Name, Is.EqualTo(method.MethodName));
            Assert.That(loaded.GetParameters().Single().ParameterType.FullName, Is.EqualTo(method.ParameterTypeNames.Single()));
        }
    }

    [Test]
    public void AttributedMethod_ShortConstructor_HasNoToken()
    {
        var method = new DistroAttributedMethod("Asm", "Ns.Type", "M", new string[0], 0u, null);

        Assert.That(method.MetadataToken, Is.EqualTo(0));
    }
}
