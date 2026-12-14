// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroXmlPointResolverTests
{
    private const string FixtureAssemblyName = "Fixture";

    private static readonly MetadataReference _apiAgentReference = MetadataReference.CreateFromFile(typeof(global::NewRelic.Api.Agent.TraceAttribute).Assembly.Location);

    private static byte[] CompileFixture(string source) =>
        DistroAttributeFixtureCompiler.Compile("using System;\nusing System.Collections.Generic;\nusing NewRelic.Api.Agent;\n" + source, assemblyName: FixtureAssemblyName, extraReferences: new[] { _apiAgentReference });

    private static IReadOnlyList<DistroResolvedXmlPoint> Resolve(byte[] image, params DistroXmlRuntimePoint[] points)
    {
        using var stream = new MemoryStream(image);
        return DistroXmlPointResolver.Resolve(points, stream);
    }

    private static IReadOnlyList<DistroAttributedMethod> Scan(byte[] image)
    {
        using var stream = new MemoryStream(image);
        return DistroAttributeScanner.Scan(stream);
    }

    private static DistroXmlRuntimePoint CreatePoint(
        string typeName,
        string methodName,
        IReadOnlyList<string> parameterTypeNames = null,
        string minVersion = null,
        string maxVersion = null,
        string tracerFactoryName = "NewRelic.Agent.Core.Tracer.Factories.DefaultTracerFactory",
        string metricName = null,
        uint tracerArguments = 0u,
        ulong pointKey = 42UL,
        bool logForwarding = false) =>
        new DistroXmlRuntimePoint(
            "customer.xml",
            FixtureAssemblyName,
            typeName,
            methodName,
            parameterTypeNames,
            tracerFactoryName,
            metricName,
            tracerArguments,
            0,
            minVersion,
            maxVersion,
            0UL,
            pointKey,
            logForwarding);

    [Test]
    public void Resolve_ExactParams_OneMethod()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Process(int x, string y) { } } }");
        var point = CreatePoint("Acme.Orders", "Process", new[] { "System.Int32", "System.String" });

        var resolved = Resolve(image, point);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            Assert.That(resolved[0].SkipReason, Is.Null);
            Assert.That(resolved[0].Arity, Is.EqualTo(2));
            Assert.That(resolved[0].ParameterTypeNames, Is.EqualTo(new[] { "System.Int32", "System.String" }));
        });
    }

    [Test]
    public void Resolve_OverloadWideNullParams_AllArities()
    {
        var image = CompileFixture(
            "namespace Acme { public class Orders { " +
            "public void Do() { } " +
            "public void Do(int a) { } " +
            "public void Do(int a, int b) { } " +
            "} }");
        var point = CreatePoint("Acme.Orders", "Do");

        var resolved = Resolve(image, point);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(3));
            Assert.That(resolved.Select(r => r.Arity).OrderBy(a => a), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(resolved, Has.All.Matches<DistroResolvedXmlPoint>(r => r.SkipReason == null));
        });
    }

    [Test]
    public void Resolve_NoMatchingType_Empty()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Process() { } } }");
        var point = CreatePoint("Acme.DoesNotExist", "Process");

        var resolved = Resolve(image, point);

        Assert.That(resolved, Is.Empty);
    }

    [Test]
    public void Resolve_NoMatchingMethod_Empty()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Process() { } } }");
        var point = CreatePoint("Acme.Orders", "DoesNotExist");

        var resolved = Resolve(image, point);

        Assert.That(resolved, Is.Empty);
    }

    [Test]
    public void Resolve_GenericMethod_SkipReason()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Generic<T>(T a) { } } }");
        var point = CreatePoint("Acme.Orders", "Generic");

        var resolved = Resolve(image, point);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            Assert.That(resolved[0].SkipReason, Does.Contain("generic method"));
        });
    }

    [Test]
    public void Resolve_AbstractInterfaceMethod_SkipReason()
    {
        // A normal interface method declaration is abstract (no IL body): rejected through DescribeMethod with the
        // existing reason text.
        var image = CompileFixture("namespace Acme { public interface IOrders { void Process(); } }");
        var point = CreatePoint("Acme.IOrders", "Process");

        var resolved = Resolve(image, point);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            Assert.That(resolved[0].SkipReason, Is.EqualTo("abstract or interface method"));
        });
    }

#if NET5_0_OR_GREATER
    [Test]
    public void Resolve_DefaultInterfaceMethodWithBody_IsEligible()
    {
        // A customer XML point targeting a C# default interface method (non-abstract, has a body) must resolve - the
        // method has IL to rewrite, same as in agent mode. (Compiling it needs the NET5+ reference assemblies.)
        var image = CompileFixture("namespace Acme { public interface IOrders { void Process() { } } }");
        var point = CreatePoint("Acme.IOrders", "Process");

        var resolved = Resolve(image, point);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            Assert.That(resolved[0].SkipReason, Is.Null);
        });
    }
#endif

    [Test]
    public void Resolve_NineParameters_SkipReason()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Wide(int a, int b, int c, int d, int e, int f, int g, int h, int i) { } } }");
        var point = CreatePoint("Acme.Orders", "Wide");

        var resolved = Resolve(image, point);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            Assert.That(resolved[0].SkipReason, Does.Contain("more than 8 parameters"));
        });
    }

    [Test]
    public void Resolve_SpanParameter_SkipReason()
    {
        var image = CompileFixture("namespace Acme { public ref struct MyRefStruct { } public class Orders { public void WithSpan(MyRefStruct s) { } } }");
        var point = CreatePoint("Acme.Orders", "WithSpan");

        var resolved = Resolve(image, point);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            Assert.That(resolved[0].SkipReason, Does.Contain("ref struct parameter"));
        });
    }

    [Test]
    public void Resolve_Definition_TargetsMethodWithVersionRange()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Process(int x) { } } }");
        var point = CreatePoint("Acme.Orders", "Process", new[] { "System.Int32" }, minVersion: "1.0.0", maxVersion: "2.0.0");

        var resolved = Resolve(image, point);
        var expectedRange = Xml.VersionRangeConverter.Convert(point.MinVersion, point.MaxVersion);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            var definition = resolved[0].Definition;
            Assert.That(definition.TargetAssembly, Is.EqualTo(FixtureAssemblyName));
            Assert.That(definition.TargetType, Is.EqualTo("Acme.Orders"));
            Assert.That(definition.TargetMethod, Is.EqualTo("Process"));
            Assert.That(definition.TargetSignatureTypes, Is.EqualTo(new[] { "_", "System.Int32" }));
            Assert.That(definition.MinMajor, Is.EqualTo(expectedRange.MinMajor));
            Assert.That(definition.MinMinor, Is.EqualTo(expectedRange.MinMinor));
            Assert.That(definition.MinPatch, Is.EqualTo(expectedRange.MinPatch));
            Assert.That(definition.MaxMajor, Is.EqualTo(expectedRange.MaxMajor));
            Assert.That(definition.MaxMinor, Is.EqualTo(expectedRange.MaxMinor));
            Assert.That(definition.MaxPatch, Is.EqualTo(expectedRange.MaxPatch));
        });
    }

    [Test]
    public void Resolve_Site_CarriesTracerFactoryMetricAndArgs()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Process() { } } }");
        var point = CreatePoint(
            "Acme.Orders",
            "Process",
            Array.Empty<string>(),
            tracerFactoryName: "My.Factory",
            metricName: "My/Metric",
            tracerArguments: 99u,
            pointKey: 555UL,
            logForwarding: true);

        var resolved = Resolve(image, point);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            var site = resolved[0].Site;
            Assert.That(site.TracerFactoryName, Is.EqualTo("My.Factory"));
            Assert.That(site.MetricName, Is.EqualTo("My/Metric"));
            Assert.That(site.TracerArguments, Is.EqualTo(99u));
            Assert.That(site.PointKey, Is.EqualTo(555UL));
            Assert.That(site.SourceFile, Is.EqualTo(-1));
            Assert.That(site.LogForwarding, Is.True);
            Assert.That(site.DefaultOff, Is.False);
            Assert.That(site.AssemblyName, Is.EqualTo(FixtureAssemblyName));
            Assert.That(site.TypeName, Is.EqualTo("Acme.Orders"));
            Assert.That(site.MethodName, Is.EqualTo("Process"));
        });
    }

    [Test]
    public void Resolve_ParameterTypeNames_MatchScannerSpelling()
    {
        var image = CompileFixture(
            "namespace Acme { public class Widgets { " +
            "[Trace] public void Combo(int[] a, Widgets b, List<int> c) { } " +
            "} }");

        var scanned = Scan(image).Single(m => m.MethodName == "Combo");
        var point = CreatePoint("Acme.Widgets", "Combo");
        var resolved = Resolve(image, point).Single(r => r.Arity == 3);

        Assert.That(resolved.ParameterTypeNames, Is.EqualTo(scanned.ParameterTypeNames));
    }

    [Test]
    public void Resolve_UnreadableStream_Empty()
    {
        using var stream = new MemoryStream(new byte[] { 1, 2, 3, 4, 5 });
        var point = CreatePoint("Acme.Orders", "Process");

        var resolved = DistroXmlPointResolver.Resolve(new[] { point }, stream);

        Assert.That(resolved, Is.Empty);
    }

    [Test]
    public void Resolve_TruncatedPeStream_Empty()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Process() { } } }");
        var truncated = image.AsSpan(0, image.Length / 2).ToArray();
        using var stream = new MemoryStream(truncated);
        var point = CreatePoint("Acme.Orders", "Process");

        var resolved = DistroXmlPointResolver.Resolve(new[] { point }, stream);

        Assert.That(resolved, Is.Empty);
    }

    [Test]
    public void Resolve_StreamThrowsOnRead_Empty()
    {
        using var stream = new ThrowingStream();
        var point = CreatePoint("Acme.Orders", "Process");

        var resolved = DistroXmlPointResolver.Resolve(new[] { point }, stream);

        Assert.That(resolved, Is.Empty);
    }

    // A minimal seekable stream that reports a plausible length (so PEReader starts reading) but throws on every
    // Read, exercising the IOException path Resolve must swallow alongside BadImageFormatException.
    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => 4096;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("simulated read failure");
        public override long Seek(long offset, SeekOrigin origin) => Position;
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Test]
    public void Resolve_NullOrEmptyPoints_Empty()
    {
        var image = CompileFixture("namespace Acme { public class Orders { public void Process() { } } }");

        Assert.Multiple(() =>
        {
            using (var stream = new MemoryStream(image))
            {
                Assert.That(DistroXmlPointResolver.Resolve(null, stream), Is.Empty);
            }

            using (var stream = new MemoryStream(image))
            {
                Assert.That(DistroXmlPointResolver.Resolve(Array.Empty<DistroXmlRuntimePoint>(), stream), Is.Empty);
            }
        });
    }

    [Test]
    public void Resolve_ManyPoints_OneAssembly_AllResolved()
    {
        var image = CompileFixture(
            "namespace Acme { public class Orders { " +
            "public void Process(int x) { } " +
            "public void Ship(string y) { } " +
            "public void Generic<T>(T a) { } " +
            "} }");
        var points = new[]
        {
            CreatePoint("Acme.Orders", "Process", new[] { "System.Int32" }, pointKey: 1UL),
            CreatePoint("Acme.Orders", "Ship", new[] { "System.String" }, pointKey: 2UL),
            CreatePoint("Acme.Orders", "DoesNotExist", pointKey: 3UL),
            CreatePoint("Acme.Orders", "Generic", pointKey: 4UL),
        };

        var resolved = Resolve(image, points);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(3));
            Assert.That(resolved.Select(r => r.Point.PointKey), Is.EqualTo(new[] { 1UL, 2UL, 4UL }));
            Assert.That(resolved[0].SkipReason, Is.Null);
            Assert.That(resolved[1].SkipReason, Is.Null);
            Assert.That(resolved[2].SkipReason, Does.Contain("generic method"));
        });
    }
}
