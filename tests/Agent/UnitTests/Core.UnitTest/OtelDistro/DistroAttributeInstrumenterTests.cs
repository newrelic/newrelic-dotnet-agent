// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NewRelic.Agent.Core.Tracer;
using NewRelic.Agent.Extensions.Logging;
using NUnit.Framework;
using Telerik.JustMock;
using static NewRelic.Agent.Core.OtelDistro.InstrumentationDefinitionsTableTestData;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The instrumenter is driven with real fixture assemblies (Roslyn), real companions (written and loaded against the
/// OTel stand-in), real run-time sites and real batch registries; only the plugin's host is mocked. A "domain" here is
/// one instrumenter with its own host, loader and run-time sites; two domains sharing one batch registry stand for two
/// AppDomains sharing the process-wide coordinator.
/// </summary>
[TestFixture]
public class DistroAttributeInstrumenterTests
{
    private const string CallTargetTypeName = "TestDoubles.DistroCompanionTestCallTarget";
    private const string DefaultTracerFactory = "NewRelic.Agent.Core.Tracer.Factories.DefaultTracerFactory";
    private const uint OtherTransactionFlags = (uint)(TracerFlags.AttributeInstrumentation | TracerFlags.OtherTransaction);
    private const uint TraceFlags = (uint)TracerFlags.AttributeInstrumentation;
    private const string StrongNamedReason = "it is strong-named and attribute companions cannot be strong-named here (no signing key), so its rewritten methods could not bind them";

    private const string Attributes = @"
namespace NewRelic.Api.Agent
{
    public sealed class TransactionAttribute : System.Attribute { public bool Web { get; set; } }
    public sealed class TraceAttribute : System.Attribute { }
}
";

    // K1 = Process, K2 = Count.
    private const string Orders = @"
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Transaction] public void Process() { }
        [NewRelic.Api.Agent.Trace] public int Count(string region, int limit) => limit;
    }
}";

    // Another build of the same identity: Count exists but is not attributed.
    private const string OrdersProcessOnly = @"
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Transaction] public void Process() { }
        public int Count(string region, int limit) => limit;
    }
}";

    // A third build: only a method the first build does not attribute.
    private const string OrdersShipOnly = @"
namespace Acme
{
    public class Orders
    {
        public void Process() { }
        public int Count(string region, int limit) => limit;
        [NewRelic.Api.Agent.Trace] public void Ship(long id) { }
    }
}";

    // Two methods, like Orders, but other keys.
    private const string OrdersShipAndPack = @"
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Trace] public void Ship(long id) { }
        [NewRelic.Api.Agent.Trace] public void Pack(long id) { }
    }
}";

    private static readonly Lazy<byte[]> _unsignedStandIn = new Lazy<byte[]>(() => DistroCompanionStandIn.Compile("AttrInstrumenterStandIn", strongNamed: false));
    private static readonly Lazy<byte[]> _signedStandIn = new Lazy<byte[]>(() => DistroCompanionStandIn.Compile("AttrInstrumenterStandInSigned", strongNamed: true));

    private readonly List<Domain> _domains = new List<Domain>();
    private DistroRecordingLogger _logger;

    private delegate bool RegisterHandler(IReadOnlyList<DistroCallTargetDefinition> definitions, string integrationAssemblyFullName, out string failure);

    [SetUp]
    public void SetUp()
    {
        DistroAttributeDiagnostics.ResetForTesting();
        DistroConfigMetrics.ResetForTesting();
        DistroMethodResolutionDiagnostics.ResetForTesting();
        _logger = new DistroRecordingLogger();
        Log.Initialize(_logger);
        DistroAttributeDiagnostics.SetLoggerReady(true);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var domain in _domains)
        {
            domain.Dispose();
        }

        _domains.Clear();
        Log.Initialize(new NoOpLogger());
        DistroAttributeDiagnostics.ResetForTesting();
        DistroConfigMetrics.ResetForTesting();
        DistroMethodResolutionDiagnostics.ResetForTesting();
    }

    // ---- OnAssemblyLoaded ----

    [Test]
    public void OnAssemblyLoaded_AttributedAssembly_AppendsOnSitesLoadsCompanionAndRegistersOnce()
    {
        var buildTime = ReadBuildTime();
        var domain = NewDomain(buildTime: buildTime);
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        var simpleName = assembly.GetName().Name;
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1);
        var processKey = Key(simpleName, "Acme.Orders", "Process");
        var countKey = Key(simpleName, "Acme.Orders", "Count", "System.String", "System.Int32");

        Assert.That(domain.Companions, Has.Count.EqualTo(1));
        var companion = domain.Companions[0];
        Mock.Assert(() => domain.Host.Load(Arg.IsAny<byte[]>()), Occurs.Once());
        Assert.Multiple(() =>
        {
            Assert.That(companion.GetName().Name, Is.EqualTo(companionName));
            Assert.That(domain.Sites.Count, Is.EqualTo(2));
            Assert.That(domain.Sites.IsOn(0) && domain.Sites.IsOn(1), Is.True);
            Assert.That(domain.Registrations, Has.Count.EqualTo(1));
            Assert.That(domain.Registrations[0].Definitions.Select(d => d.TargetMethod), Is.EqualTo(new[] { "Process", "Count" }));
            Assert.That(domain.Registrations[0].Name, Is.EqualTo(companion.FullName));
            Assert.That(companion.GetType(DistroAttributeNames.IntegrationTypeName(processKey)), Is.Not.Null);
            Assert.That(companion.GetType(DistroAttributeNames.IntegrationTypeName(countKey)), Is.Not.Null);
        });

        domain.Sites.TryGet(0, out var process);
        domain.Sites.TryGet(1, out var count);
        Assert.Multiple(() =>
        {
            Assert.That(process.TracerFactoryName, Is.EqualTo(DefaultTracerFactory));
            Assert.That(process.MetricName, Is.Null);
            Assert.That(process.TracerArguments, Is.EqualTo(OtherTransactionFlags));
            Assert.That(process.AssemblyName, Is.EqualTo(simpleName));
            Assert.That(process.TypeName, Is.EqualTo("Acme.Orders"));
            Assert.That(process.MethodName, Is.EqualTo("Process"));
            Assert.That(process.ArgumentSignature, Is.EqualTo(string.Empty));
            Assert.That(process.FunctionId, Is.EqualTo(DistroAttributeNames.FunctionId(processKey)));
            Assert.That(process.LogForwarding, Is.False);
            Assert.That(count.TracerArguments, Is.EqualTo(TraceFlags));
            Assert.That(count.ArgumentSignature, Is.EqualTo("System.String,System.Int32"));
            Assert.That(count.FunctionId, Is.EqualTo(DistroAttributeNames.FunctionId(countKey)));
        });

        // Ruling R2: the companion bakes in the GLOBAL index (after the 3 build-time sites), which the directory maps back.
        var processCall = InvokeBegin(domain, companion, processKey, new object[0], Type.EmptyTypes);
        var countCall = InvokeBegin(domain, companion, countKey, new object[] { "east", 5 }, new[] { typeof(string), typeof(int) });
        Assert.Multiple(() =>
        {
            Assert.That(processCall, Is.EqualTo(buildTime.Count + 0));
            Assert.That(countCall, Is.EqualTo(buildTime.Count + 1));
            Assert.That(domain.Directory.TryGet(processCall, out var viaProcess) && viaProcess.MethodName == "Process", Is.True);
            Assert.That(domain.Directory.TryGet(countCall, out var viaCount) && viaCount.MethodName == "Count", Is.True);
            Assert.That(domain.Directory.IsOn(processCall) && domain.Directory.IsOn(countCall), Is.True);
        });

        var info = _logger.Messages(Level.Info).Single();
        Assert.That(info, Does.Match(@"^OTel distro mode: attributes in " + Regex.Escape(assembly.FullName) + ": 2 instrumented, 0 skipped, companion " + Regex.Escape(companionName) + @", scan-ms=\d+\.\d build-ms=\d+\.\d register-ms=\d+\.\d$"));
        Assert.That(_logger.Messages(Level.Warn), Is.Empty);
    }

    [Test]
    public void OnAssemblyLoaded_SameAssemblyTwice_NoSecondRegistration()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);
        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(domain.Registrations, Has.Count.EqualTo(1));
            Assert.That(domain.Companions, Has.Count.EqualTo(1));
            Assert.That(domain.Sites.Count, Is.EqualTo(2));
        });
        Mock.Assert(() => domain.Host.OpenImage(Arg.IsAny<Assembly>()), Occurs.Once());
    }

    [Test]
    public void OnAssemblyLoaded_SystemPrefixedOrDynamic_Ignored()
    {
        var domain = NewDomain();
        var systemNamed = domain.LoadCustomer(Compile(Orders, "System." + UniqueName()));
        var newRelicNamed = domain.LoadCustomer(Compile(Orders, "NewRelic." + UniqueName()));
        var dynamic = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(UniqueName("Dynamic")), AssemblyBuilderAccess.Run);

        Assert.DoesNotThrow(() =>
        {
            domain.Instrumenter.OnAssemblyLoaded(systemNamed);
            domain.Instrumenter.OnAssemblyLoaded(newRelicNamed);
            domain.Instrumenter.OnAssemblyLoaded(dynamic);
            domain.Instrumenter.OnAssemblyLoaded(null);
        });

        Mock.Assert(() => domain.Host.OpenImage(Arg.IsAny<Assembly>()), Occurs.Never());
        Assert.That(domain.Sites.Count, Is.EqualTo(0));
    }

    [Test]
    public void OnAssemblyLoaded_NoAttributes_NothingLoaded()
    {
        var domain = NewDomain();
        var plain = domain.LoadCustomer(DistroAttributeFixtureCompiler.Compile("namespace Acme { public class Plain { public void Run() { } } }", UniqueName()));
        var attributesButNoUse = domain.LoadCustomer(Compile("namespace Acme { public class Plain { public void Run() { } } }", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(plain);
        domain.Instrumenter.OnAssemblyLoaded(attributesButNoUse);

        Mock.Assert(() => domain.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());
        Assert.Multiple(() =>
        {
            Assert.That(domain.Registrations, Is.Empty);
            Assert.That(domain.Sites.Count, Is.EqualTo(0));
            Assert.That(_logger.Messages(Level.Info), Is.Empty);
            Assert.That(_logger.Messages(Level.Warn), Is.Empty);
        });
    }

    // Review Focus 1: loading the companion raises AssemblyLoad on the handling thread; it is ignored without recursion.
    [Test]
    public void OnAssemblyLoaded_CompanionLoadDuringHandling_IsIgnored()
    {
        var domain = NewDomain();
        var reentered = 0;
        domain.AfterCompanionLoad = companion =>
        {
            reentered++;
            domain.Instrumenter.OnAssemblyLoaded(companion);
        };
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));

        Assert.DoesNotThrow(() => domain.Instrumenter.OnAssemblyLoaded(assembly));

        Assert.Multiple(() =>
        {
            Assert.That(reentered, Is.EqualTo(1));
            Assert.That(domain.Companions, Has.Count.EqualTo(1));
            Assert.That(domain.Registrations, Has.Count.EqualTo(1));
            Assert.That(domain.Sites.Count, Is.EqualTo(2));
            Assert.That(_logger.Messages(Level.Warn), Is.Empty);
        });
        Mock.Assert(() => domain.Host.OpenImage(Arg.IsAny<Assembly>()), Occurs.Once());
    }

    // A customer assembly our own work loads (for example a parameter type's assembly) is not dropped: it is handled
    // after the current one, on the same thread, outside every lock.
    [Test]
    public void OnAssemblyLoaded_CustomerAssemblyLoadedDuringHandling_IsHandledAfterwards()
    {
        var domain = NewDomain();
        var first = domain.LoadCustomer(Compile(Orders, UniqueName()));
        var second = domain.LoadCustomer(Compile(OrdersShipOnly, UniqueName()));
        var registrationsSeenByNested = -1;
        domain.AfterCompanionLoad = _ =>
        {
            if (registrationsSeenByNested < 0)
            {
                domain.Instrumenter.OnAssemblyLoaded(second);
                registrationsSeenByNested = domain.Registrations.Count;
            }
        };

        domain.Instrumenter.OnAssemblyLoaded(first);

        Assert.Multiple(() =>
        {
            Assert.That(registrationsSeenByNested, Is.EqualTo(0), "the nested load was handled re-entrantly");
            Assert.That(domain.Registrations, Has.Count.EqualTo(2));
            Assert.That(domain.Registrations[0].Definitions[0].TargetAssembly, Is.EqualTo(first.GetName().Name));
            Assert.That(domain.Registrations[1].Definitions.Single().TargetMethod, Is.EqualTo("Ship"));
            Assert.That(domain.Sites.Count, Is.EqualTo(3));
        });
    }

    [TestCase("OpenImage")]
    [TestCase("Load")]
    [TestCase("Register")]
    public void OnAssemblyLoaded_HostThrows_DoesNotThrow_LogsWarn(string member)
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));
        var boom = new InvalidOperationException("boom");
        switch (member)
        {
            case "OpenImage":
                Mock.Arrange(() => domain.Host.OpenImage(Arg.IsAny<Assembly>())).Throws(boom);
                break;
            case "Load":
                Mock.Arrange(() => domain.Host.Load(Arg.IsAny<byte[]>())).Throws(boom);
                break;
            default:
                string ignored;
                Mock.Arrange(() => domain.Host.Register(Arg.IsAny<IReadOnlyList<DistroCallTargetDefinition>>(), Arg.AnyString, out ignored)).Throws(boom);
                break;
        }

        Assert.DoesNotThrow(() => domain.Instrumenter.OnAssemblyLoaded(assembly));

        var warns = _logger.Messages(Level.Warn);
        Assert.That(warns, Is.Not.Empty);
        Assert.That(warns[0], Does.Contain("InvalidOperationException: boom"));
        switch (member)
        {
            case "OpenImage":
                Assert.That(warns, Is.EqualTo(new[] { "OTel distro mode: attributes in " + assembly.FullName + " not scanned: no readable image (InvalidOperationException: boom)." }));
                break;
            case "Load":
                Assert.That(warns, Has.Some.StartsWith("OTel distro mode: attribute companion "));
                Assert.That(warns, Has.Some.StartsWith("OTel distro mode: attribute method not instrumented: Acme.Orders.Process(): companion "));
                Assert.That(domain.Registrations, Is.Empty, "nothing is registered without a loaded companion");
                break;
            default:
                Assert.That(warns, Is.EqualTo(new[]
                {
                    "OTel distro mode: attribute method not instrumented: Acme.Orders.Process(): registration failed: InvalidOperationException: boom",
                    "OTel distro mode: attribute method not instrumented: Acme.Orders.Count(System.String,System.Int32): registration failed: InvalidOperationException: boom",
                }));
                break;
        }
    }

    // Ruling R11: no readable image and no reference to NewRelic.Api.Agent (e.g. OTel's byte-loaded Loader on .NET
    // Framework): the same line at Debug, no Warn.
    [Test]
    public void OnAssemblyLoaded_NoReadableImage_NoAgentApiReference_LogsDebugAndSkips()
    {
        var domain = NewDomain();
        var assembly = domain.Loader.Load(Compile(Orders, UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(_logger.Messages(Level.Warn), Is.Empty);
        Assert.That(_logger.Messages(Level.Debug), Is.EqualTo(new[] { "OTel distro mode: attributes in " + assembly.FullName + " not scanned: no readable image." }));
        Assert.That(domain.Sites.Count, Is.EqualTo(0));
    }

    // Ruling R11: no readable image but a reference to NewRelic.Api.Agent: it likely has attributed methods we cannot see.
    [Test]
    public void OnAssemblyLoaded_NoReadableImage_ReferencesAgentApi_WarnsAndSkips()
    {
        var domain = NewDomain();
        // A stand-in named NewRelic.Api.Agent (its own type, so it cannot clash with the real API some targets reference).
        var api = DistroAttributeFixtureCompiler.Compile("namespace ApiStandIn { public class Marker { } }", "NewRelic.Api.Agent");
        var source = Orders.Replace("public class Orders", "public class Orders : ApiStandIn.Marker");
        var assembly = domain.Loader.Load(DistroAttributeFixtureCompiler.Compile(Attributes + source, UniqueName(), extraReferences: new[] { DistroAttributeFixtureCompiler.ReferenceTo(api) }));
        Assert.That(assembly.GetReferencedAssemblies().Select(a => a.Name), Does.Contain("NewRelic.Api.Agent"), "fixture precondition");

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attributes in " + assembly.FullName + " not scanned: no readable image." }));
        Assert.That(_logger.Messages(Level.Debug), Is.Empty);
        Assert.That(domain.Sites.Count, Is.EqualTo(0));
    }

    // Ruling R11: references that cannot be read count as referencing the API (Warn is the safe side).
    [Test]
    public void OnAssemblyLoaded_NoReadableImage_ReferencesUnreadable_Warns()
    {
        var domain = NewDomain();
        var assembly = new UnreadableReferencesAssembly(new AssemblyName(UniqueName() + ", Version=1.0.0.0"));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attributes in " + assembly.GetName().FullName + " not scanned: no readable image." }));
        Assert.That(domain.Sites.Count, Is.EqualTo(0));
    }

    // Ruling R5: a scan failure skips the assembly with one Warn.
    [Test]
    public void OnAssemblyLoaded_ImageNotPe_WarnsAndSkips()
    {
        var domain = NewDomain();
        var assembly = domain.Loader.Load(Compile(Orders, UniqueName()));
        domain.Images[assembly] = new byte[] { 1, 2, 3 };

        Assert.DoesNotThrow(() => domain.Instrumenter.OnAssemblyLoaded(assembly));

        var warn = _logger.Messages(Level.Warn).Single();
        Assert.That(warn, Does.StartWith("OTel distro mode: attributes in " + assembly.FullName + " not scanned: BadImageFormatException: "));
        Assert.That(domain.Sites.Count, Is.EqualTo(0));
    }

    [Test]
    public void OnAssemblyLoaded_AssemblyThrows_DoesNotThrow_LogsWarn()
    {
        var domain = NewDomain();

        Assert.DoesNotThrow(() => domain.Instrumenter.OnAssemblyLoaded(new ThrowingAssembly()));

        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute instrumentation of an assembly failed: NotSupportedException: no name" }));
    }

    [Test]
    public void OnAssemblyLoaded_SkippedMethods_WarnedNotRegistered()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(@"
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Trace] public void Good() { }
        [NewRelic.Api.Agent.Trace] public void Many(int a1, int a2, int a3, int a4, int a5, int a6, int a7, int a8, int a9) { }
        [NewRelic.Api.Agent.Trace] public void Generic<T>(T value) { }
    }

    public abstract class Base
    {
        [NewRelic.Api.Agent.Trace] public abstract void Run();
    }
}", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Is.EquivalentTo(new[]
            {
                "OTel distro mode: attribute method not instrumented: Acme.Orders.Many(System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32): more than 8 parameters",
                "OTel distro mode: attribute method not instrumented: Acme.Orders.Generic(!!0): generic method",
                "OTel distro mode: attribute method not instrumented: Acme.Base.Run(): abstract or interface method",
            }));
            Assert.That(domain.Registrations.Single().Definitions.Select(d => d.TargetMethod), Is.EqualTo(new[] { "Good" }));
            Assert.That(domain.Sites.Count, Is.EqualTo(1));
            Assert.That(_logger.Messages(Level.Info).Single(), Does.Contain(": 1 instrumented, 3 skipped, companion "));
        });
    }

    // Ruling R6: a ref struct from a third assembly is invisible to the metadata scan; the loaded method shows it.
    [Test]
    public void OnAssemblyLoaded_ThirdAssemblyRefStructParameter_SkippedByLoadedCheck()
    {
        var domain = NewDomain();
        var libraryImage = DistroAttributeFixtureCompiler.Compile("namespace Lib { public ref struct Token { public int Value; } }", UniqueName("RefLib"));
        domain.Loader.Load(libraryImage);
        var image = DistroAttributeFixtureCompiler.Compile(
            Attributes + "namespace Acme { public class Orders { [NewRelic.Api.Agent.Trace] public void Use(Lib.Token token) { } [NewRelic.Api.Agent.Trace] public void Fine() { } } }",
            UniqueName(),
            extraReferences: new[] { DistroAttributeFixtureCompiler.ReferenceTo(libraryImage) });
        var assembly = domain.LoadCustomer(image);
        using (var stream = new MemoryStream(image))
        {
            Assert.That(DistroAttributeScanner.Scan(stream).Single(m => m.MethodName == "Use").SkipReason, Is.Null, "the scan alone cannot see it");
        }

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute method not instrumented: Acme.Orders.Use(Lib.Token): ref struct parameter" }));
            Assert.That(domain.Registrations.Single().Definitions.Select(d => d.TargetMethod), Is.EqualTo(new[] { "Fine" }));
        });
    }

    private const string NestedInners = @"
namespace Acme
{
    public class Outer1 { public class Inner { } }
    public class Outer2 { public class Inner { } }
}
";

    // R10: one definition (type, method, printed parameters) rewrites every method that prints alike, so an attributed
    // method with an un-attributed same-printed sibling is not instrumented at all: nothing is registered.
    [Test]
    public void OnAssemblyLoaded_SamePrintedSignature_UnattributedSibling_NothingRegistered()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(NestedInners + "namespace Acme { public class Orders { [NewRelic.Api.Agent.Trace] public void Take(Outer1.Inner item) { } public void Take(Outer2.Inner item) { } } }", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute method not instrumented: Acme.Orders.Take(Inner): overloads share a printed signature (Inner); not instrumented" }));
            Assert.That(domain.Registrations, Is.Empty);
            Assert.That(domain.Sites.Count, Is.EqualTo(0));
        });
        Mock.Assert(() => domain.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());
    }

    [Test]
    public void OnAssemblyLoaded_SamePrintedSignature_MixedFlags_BothSkipped()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(NestedInners + "namespace Acme { public class Orders { [NewRelic.Api.Agent.Trace] public void Take(Outer1.Inner item) { } [NewRelic.Api.Agent.Transaction] public void Take(Outer2.Inner item) { } } }", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Has.Length.EqualTo(2));
            Assert.That(_logger.Messages(Level.Warn), Has.All.EndWith(": overloads share a printed signature (Inner); not instrumented"));
            Assert.That(domain.Registrations, Is.Empty);
            Assert.That(_logger.Messages(Level.Info).Single(), Does.Contain(": 0 instrumented, 2 skipped, companion none,"));
        });
    }

    // Same flags: ONE definition covers both; each call resolves to its real overload by argument types.
    [Test]
    public void OnAssemblyLoaded_SamePrintedSignature_SameFlags_OneDefinitionBothResolve()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(NestedInners + "namespace Acme { public class Orders { [NewRelic.Api.Agent.Trace] public void Take(Outer1.Inner item) { } [NewRelic.Api.Agent.Trace] public void Take(Outer2.Inner item) { } } }", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(domain.Registrations.Single().Definitions, Has.Length.EqualTo(1));
            Assert.That(domain.Sites.Count, Is.EqualTo(1));
            Assert.That(_logger.Messages(Level.Warn), Is.Empty);
            Assert.That(_logger.Messages(Level.Info), Is.EqualTo(new[]
            {
                "OTel distro mode: attribute method instrumented under a shared definition: Acme.Orders.Take(Inner): another attributed overload prints the same signature",
                _logger.Messages(Level.Info).Last(),
            }));
            Assert.That(_logger.Messages(Level.Info).Last(), Does.Contain(": 2 instrumented, 0 skipped, companion "));
        });

        domain.Sites.TryGet(0, out var site);
        var inner1 = assembly.GetType("Acme.Outer1+Inner", true);
        var inner2 = assembly.GetType("Acme.Outer2+Inner", true);
        var orders = assembly.GetType("Acme.Orders", true);
        var viaInner1 = DistroMethodResolver.Resolve(site, orders, new[] { inner1 }, new[] { assembly });
        var viaInner2 = DistroMethodResolver.Resolve(site, orders, new[] { inner2 }, new[] { assembly });
        Assert.Multiple(() =>
        {
            Assert.That(viaInner1.Outcome, Is.EqualTo(DistroResolutionOutcome.Resolved));
            Assert.That(viaInner2.Outcome, Is.EqualTo(DistroResolutionOutcome.Resolved));
            Assert.That(viaInner1.FunctionId, Is.EqualTo(DistroMethodResolver.ComputeFunctionId(site.FunctionId, orders.GetMethod("Take", new[] { inner1 }).MetadataToken, orders.Module.ModuleVersionId)));
            Assert.That(viaInner2.FunctionId, Is.EqualTo(DistroMethodResolver.ComputeFunctionId(site.FunctionId, orders.GetMethod("Take", new[] { inner2 }).MetadataToken, orders.Module.ModuleVersionId)));
        });
    }

    // The load-time check fails for the sharer (a ref struct of a third assembly, nested, so it prints only "Token"): the
    // one definition would rewrite it too, so the whole key is dropped, owner included.
    [Test]
    public void OnAssemblyLoaded_SharedGroupMemberFailsLoadedCheck_WholeKeyDropped()
    {
        var domain = NewDomain();
        var libraryImage = DistroAttributeFixtureCompiler.Compile("namespace Lib { public class Holder { public ref struct Token { public int Value; } } }", UniqueName("RefLib"));
        domain.Loader.Load(libraryImage);
        var image = DistroAttributeFixtureCompiler.Compile(
            Attributes + "namespace Acme { public class Outer { public class Token { } } public class Orders { [NewRelic.Api.Agent.Trace] public void Take(Outer.Token token) { } [NewRelic.Api.Agent.Trace] public void Take(Lib.Holder.Token token) { } } }",
            UniqueName(),
            extraReferences: new[] { DistroAttributeFixtureCompiler.ReferenceTo(libraryImage) });
        var assembly = domain.LoadCustomer(image);

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[]
            {
                "OTel distro mode: attribute method not instrumented: Acme.Orders.Take(Token): overloads share a printed signature (Token); not instrumented (another overload: ref struct parameter)",
                "OTel distro mode: attribute method not instrumented: Acme.Orders.Take(Token): overloads share a printed signature (Token); not instrumented (ref struct parameter)",
            }));
            Assert.That(domain.Registrations, Is.Empty);
            Assert.That(domain.Sites.Count, Is.EqualTo(0));
            Assert.That(_logger.Messages(Level.Info).Single(), Does.Contain(": 0 instrumented, 2 skipped, companion none,"));
        });
        Mock.Assert(() => domain.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());
    }

    [Test]
    public void OnAssemblyLoaded_SharedDefinitionNotRegistered_BothSkipped()
    {
        var domain = NewDomain();
        domain.RegisterResult = false;
        domain.RegisterFailure = "no";
        var assembly = domain.LoadCustomer(Compile(NestedInners + "namespace Acme { public class Orders { [NewRelic.Api.Agent.Trace] public void Take(Outer1.Inner item) { } [NewRelic.Api.Agent.Trace] public void Take(Outer2.Inner item) { } } }", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[]
        {
            "OTel distro mode: attribute method not instrumented: Acme.Orders.Take(Inner): registration failed: no",
            "OTel distro mode: attribute method not instrumented: Acme.Orders.Take(Inner): shares the definition of an overload that was not instrumented",
        }));
        Assert.That(_logger.Messages(Level.Info).Single(), Does.Contain(": 0 instrumented, 2 skipped, companion "));
    }

    // R10 item 2: on the !IsNew path only keys whose site is ON in this AppDomain's companion count as instrumented.
    // Here the companion was built on request before this AppDomain's build was findable, so every site is off.
    [Test]
    public void OnAssemblyLoaded_ExistingBatchBuiltOff_CountsOnlyOnSites()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var name = UniqueName();
        var firstBuild = first.LoadCustomer(Compile(Orders, name));
        first.Instrumenter.OnAssemblyLoaded(firstBuild);
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(firstBuild.GetName()), 1);
        Assert.That(second.Instrumenter.Resolve(companionName), Is.Not.Null);
        var secondBuild = second.LoadCustomer(Compile(OrdersProcessOnly, name));

        second.Instrumenter.OnAssemblyLoaded(secondBuild);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Info).Last(), Does.Contain(": 0 instrumented, 1 skipped, companion " + companionName + ","));
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute method not instrumented: Acme.Orders.Process(): companion " + companionName + " was built before this assembly was scanned; its site is off" }));
            Assert.That(second.Registrations, Is.Empty);
        });
    }

    [Test]
    public void OnAssemblyLoaded_AllSkipped_InfoLineWithoutCompanion()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile("namespace Acme { public class Orders { [NewRelic.Api.Agent.Trace] public void Generic<T>() { } } }", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Mock.Assert(() => domain.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());
        Assert.That(_logger.Messages(Level.Info).Single(), Does.Match(@"^OTel distro mode: attributes in .*: 0 instrumented, 1 skipped, companion none, scan-ms="));
        Assert.That(domain.Registrations, Is.Empty);
    }

    // ---- registration ----

    [Test]
    public void Register_Definitions_CarryCompanionFullNameAndUnderscoreFirstSignature()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));
        var simpleName = assembly.GetName().Name;

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        var registration = domain.Registrations.Single();
        var count = registration.Definitions[1];
        Assert.Multiple(() =>
        {
            Assert.That(registration.Name, Is.EqualTo(domain.Companions.Single().FullName));
            Assert.That(registration.Name, Does.EndWith(", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"));
            Assert.That(registration.Definitions[0].TargetSignatureTypes, Is.EqualTo(new[] { "_" }));
            Assert.That(count.TargetAssembly, Is.EqualTo(simpleName));
            Assert.That(count.TargetType, Is.EqualTo("Acme.Orders"));
            Assert.That(count.TargetMethod, Is.EqualTo("Count"));
            Assert.That(count.TargetSignatureTypes, Is.EqualTo(new[] { "_", "System.String", "System.Int32" }));
            Assert.That(count.IntegrationTypeName, Is.EqualTo(DistroAttributeNames.IntegrationTypeName(Key(simpleName, "Acme.Orders", "Count", "System.String", "System.Int32"))));
            // I1: pinned to the identity's version (the fixture declares none, so 0.0.0.0).
            Assert.That((count.MinMajor, count.MinMinor, count.MinPatch), Is.EqualTo(((ushort)0, (ushort)0, (ushort)0)));
            Assert.That((count.MaxMajor, count.MaxMinor, count.MaxPatch), Is.EqualTo(((ushort)0, (ushort)0, (ushort)0)));
        });
    }

    // I1: OTel keeps the first definition registered per (module, method). Two versions of one simple name (two IIS apps in
    // one pool) are two identities, so each identity's definitions must match only its own version (major.minor.build;
    // OTel ignores the revision), or the first identity's would claim the second's methods for its own companion.
    [Test]
    public void Register_TwoVersionsOfOneSimpleName_DefinitionsPinnedToEachIdentitysVersion()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var name = UniqueName();
        var v1 = first.LoadCustomer(DistroAttributeFixtureCompiler.Compile("[assembly: System.Reflection.AssemblyVersion(\"1.2.3.4\")]\n" + Attributes + Orders, name));
        var v2 = second.LoadCustomer(DistroAttributeFixtureCompiler.Compile("[assembly: System.Reflection.AssemblyVersion(\"2.0.65534.9\")]\n" + Attributes + Orders, name));

        first.Instrumenter.OnAssemblyLoaded(v1);
        second.Instrumenter.OnAssemblyLoaded(v2);

        var firstDefinitions = first.Registrations.Single().Definitions;
        var secondDefinitions = second.Registrations.Single().Definitions;
        Assert.Multiple(() =>
        {
            Assert.That(DistroAttributeNames.IdentityHash(v1.GetName()), Is.Not.EqualTo(DistroAttributeNames.IdentityHash(v2.GetName())));
            Assert.That(first.Registrations.Single().Name, Is.Not.EqualTo(second.Registrations.Single().Name));
            Assert.That(firstDefinitions.Select(d => d.TargetMethod), Is.EqualTo(new[] { "Process", "Count" }));
            Assert.That(secondDefinitions.Select(d => d.TargetMethod), Is.EqualTo(new[] { "Process", "Count" }));
            Assert.That(firstDefinitions.Select(d => (d.MinMajor, d.MinMinor, d.MinPatch, d.MaxMajor, d.MaxMinor, d.MaxPatch)),
                Is.All.EqualTo(((ushort)1, (ushort)2, (ushort)3, (ushort)1, (ushort)2, (ushort)3)));
            Assert.That(secondDefinitions.Select(d => (d.MinMajor, d.MinMinor, d.MinPatch, d.MaxMajor, d.MaxMinor, d.MaxPatch)),
                Is.All.EqualTo(((ushort)2, (ushort)0, (ushort)65534, (ushort)2, (ushort)0, (ushort)65534)));
        });
    }

    [Test]
    public void Register_Fails_MethodsWarnedAndCountedSkipped()
    {
        var domain = NewDomain();
        domain.RegisterResult = false;
        domain.RegisterFailure = "native said no";
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[]
            {
                "OTel distro mode: attribute method not instrumented: Acme.Orders.Process(): registration failed: native said no",
                "OTel distro mode: attribute method not instrumented: Acme.Orders.Count(System.String,System.Int32): registration failed: native said no",
            }));
            Assert.That(_logger.Messages(Level.Info).Single(), Does.Contain(": 0 instrumented, 2 skipped, companion "));
        });
    }

    [Test]
    public void Register_FailsWithoutReason_SaysUnknown()
    {
        var domain = NewDomain();
        domain.RegisterResult = false;
        var assembly = domain.LoadCustomer(Compile("namespace Acme { public class Orders { [NewRelic.Api.Agent.Trace] public void Run() { } } }", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute method not instrumented: Acme.Orders.Run(): registration failed: no reason given" }));
    }

    // Ruling R8: a companion that cannot be written is skipped with a Warn, never thrown.
    [Test]
    public void Companion_WriteFails_DoesNotThrow_WarnsAndSkips()
    {
        var domain = NewDomain(otelName: "Broken, Version=not-a-version");
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));

        Assert.DoesNotThrow(() => domain.Instrumenter.OnAssemblyLoaded(assembly));

        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1);
        var warns = _logger.Messages(Level.Warn);
        Assert.Multiple(() =>
        {
            Assert.That(warns[0], Does.StartWith("OTel distro mode: attribute companion " + companionName + " not built: "));
            Assert.That(warns.Skip(1), Is.EqualTo(new[]
            {
                "OTel distro mode: attribute method not instrumented: Acme.Orders.Process(): companion " + companionName + " not available",
                "OTel distro mode: attribute method not instrumented: Acme.Orders.Count(System.String,System.Int32): companion " + companionName + " not available",
            }));
            Assert.That(domain.Registrations, Is.Empty);
            Mock.Assert(() => domain.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());
        });
    }

    [Test]
    public void Companion_HostLoadReturnsNull_WarnsAndSkips()
    {
        var domain = NewDomain();
        Mock.Arrange(() => domain.Host.Load(Arg.IsAny<byte[]>())).Returns((Assembly)null);
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(_logger.Messages(Level.Warn)[0], Does.EndWith(" not built: the host did not load it."));
        Assert.That(domain.Registrations, Is.Empty);
    }

    // ---- Resolve ----

    // Review Focus 4: another domain's build attributes K1 and K2; this domain's build of the same identity only K1. The
    // native definitions are process-wide, so K2 is rewritten here too and must bind: its type is present, its site off.
    [Test]
    public void Resolve_OtherDomainBatch_KeyNotAttributedHere_GetsOffSite()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var name = UniqueName();
        var firstBuild = first.LoadCustomer(Compile(Orders, name));
        first.Instrumenter.OnAssemblyLoaded(firstBuild);
        var secondBuild = second.LoadCustomer(Compile(OrdersProcessOnly, name));
        var hash = DistroAttributeNames.IdentityHash(secondBuild.GetName());
        Assert.That(hash, Is.EqualTo(DistroAttributeNames.IdentityHash(firstBuild.GetName())));
        var companionName = DistroAttributeNames.CompanionName(hash, 1);

        var companion = second.Instrumenter.Resolve(companionName + ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");

        var processKey = Key(name, "Acme.Orders", "Process");
        var countKey = Key(name, "Acme.Orders", "Count", "System.String", "System.Int32");
        Assert.That(companion, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(companion.GetName().Name, Is.EqualTo(companionName));
            Assert.That(companion.GetType(DistroAttributeNames.IntegrationTypeName(processKey)), Is.Not.Null);
            Assert.That(companion.GetType(DistroAttributeNames.IntegrationTypeName(countKey)), Is.Not.Null);
            Assert.That(second.Sites.Count, Is.EqualTo(2));
            Assert.That(second.Sites.IsOn(SiteIndex(second, "Process")), Is.True);
            Assert.That(second.Sites.IsOn(SiteIndex(second, "Count")), Is.False);
            Assert.That(second.Registrations, Is.Empty, "the batch was registered by the other domain");
            Assert.That(_logger.Messages(Level.Info).Last(), Is.EqualTo("OTel distro mode: attribute companion " + companionName + " built on request: 1 of 2 sites on."));
        });

        // The off site still binds: the companion calls the call target with an index the directory reports off.
        var countIndex = InvokeBegin(second, companion, countKey, new object[] { "east", 5 }, new[] { typeof(string), typeof(int) });
        Assert.That(second.Directory.IsOn(countIndex), Is.False);

        // This domain's own load of its build then finds the batch already built: no new sites, no registration.
        second.Instrumenter.OnAssemblyLoaded(secondBuild);
        Assert.Multiple(() =>
        {
            Assert.That(second.Companions, Has.Count.EqualTo(1));
            Assert.That(second.Sites.Count, Is.EqualTo(2));
            Assert.That(second.Registrations, Is.Empty);
            Assert.That(_logger.Messages(Level.Info).Last(), Does.Contain(": 1 instrumented, 0 skipped, companion " + companionName + ","));
        });
    }

    // Different builds, disjoint attributed sets: the second build's new key gets its own batch, registered by the
    // second domain; the first domain binds it with an off site.
    [Test]
    public void TwoBuilds_DisjointKeys_SecondBuildRegistersItsOwnBatch()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var name = UniqueName();
        var firstBuild = first.LoadCustomer(Compile(Orders, name));
        first.Instrumenter.OnAssemblyLoaded(firstBuild);

        second.Instrumenter.OnAssemblyLoaded(second.LoadCustomer(Compile(OrdersShipOnly, name)));

        var hash = DistroAttributeNames.IdentityHash(firstBuild.GetName());
        var batchTwo = DistroAttributeNames.CompanionName(hash, 2);
        Assert.That(second.Registrations.Single().Name, Does.StartWith(batchTwo + ","));
        Assert.That(second.Registrations.Single().Definitions.Single().TargetMethod, Is.EqualTo("Ship"));

        var inFirst = first.Instrumenter.Resolve(batchTwo);
        Assert.That(inFirst, Is.Not.Null);
        Assert.That(first.Sites.IsOn(SiteIndex(first, "Ship")), Is.False);
        Assert.That(first.Registrations, Has.Count.EqualTo(1), "the first domain registered only its own batch");
    }

    [Test]
    public void Resolve_OtherDomainBatch_AssemblyNotLoadedHere_AllSitesOff()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var assembly = first.LoadCustomer(Compile(Orders, UniqueName()));
        first.Instrumenter.OnAssemblyLoaded(assembly);
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1);

        var companion = second.Instrumenter.Resolve(companionName);

        Assert.That(companion, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(companion.GetTypes(), Has.Length.EqualTo(2));
            Assert.That(second.Sites.Count, Is.EqualTo(2));
            Assert.That(second.Sites.IsOn(0) || second.Sites.IsOn(1), Is.False);
            second.Sites.TryGet(0, out var site);
            Assert.That(site.AssemblyName, Is.EqualTo(assembly.GetName().Name), "an off site still names its method");
            Assert.That(site.TracerArguments, Is.EqualTo(0u));
            Assert.That(site.DefaultOff, Is.True);
        });
        Mock.Assert(() => second.Host.OpenImage(Arg.IsAny<Assembly>()), Occurs.Never());
    }

    [Test]
    public void Resolve_FindLoadedThrows_BuildsAllSitesOff()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var assembly = first.LoadCustomer(Compile(Orders, UniqueName()));
        first.Instrumenter.OnAssemblyLoaded(assembly);
        Mock.Arrange(() => second.Host.FindLoaded(Arg.AnyString)).Throws(new InvalidOperationException("gone"));

        var companion = second.Instrumenter.Resolve(DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1));

        Assert.That(companion, Is.Not.Null);
        Assert.That(second.Sites.IsOn(0) || second.Sites.IsOn(1), Is.False);
    }

    // The loaded assembly found for the identity has no readable image: same as not loaded, every site off.
    [Test]
    public void Resolve_LoadedAssemblyUnreadable_BuildsAllSitesOff()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var name = UniqueName();
        var assembly = first.LoadCustomer(Compile(Orders, name));
        first.Instrumenter.OnAssemblyLoaded(assembly);
        var secondBuild = second.Loader.Load(Compile(Orders, name));
        second.Findable.Add(secondBuild);

        var companion = second.Instrumenter.Resolve(DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1));

        Assert.That(companion, Is.Not.Null);
        Assert.That(second.Sites.IsOn(0) || second.Sites.IsOn(1), Is.False);
        Assert.That(_logger.Messages(Level.Debug), Is.EqualTo(new[] { "OTel distro mode: attributes in " + secondBuild.FullName + " not scanned: no readable image." }));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("Acme.Lib")]
    [TestCase("Acme.Lib, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null")]
    [TestCase("NewRelic.OtelDistro.Attr._XYZ_1")]
    [TestCase("NewRelic.OtelDistro.Plugin")]
    public void Resolve_ForeignName_ReturnsNull(string name)
    {
        var domain = NewDomain();

        Assert.That(domain.Instrumenter.Resolve(name), Is.Null);

        Mock.Assert(() => domain.Host.FindLoaded(Arg.AnyString), Occurs.Never());
        Mock.Assert(() => domain.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());
    }

    [Test]
    public void Resolve_AlreadyBuilt_ReturnsSameAssemblyWithoutBatchLookup()
    {
        var real = new DistroLocalAttributeBatches();
        var batches = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => batches.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>()))
            .Returns((string hash, IReadOnlyList<DistroAttributeBatchMethod> methods) => real.Assign(hash, methods));
        var domain = NewDomain(batches: batches);
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));
        domain.Instrumenter.OnAssemblyLoaded(assembly);
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1);

        Assert.Multiple(() =>
        {
            Assert.That(domain.Instrumenter.Resolve(companionName), Is.SameAs(domain.Companions.Single()));
            Assert.That(domain.Instrumenter.Resolve(domain.Companions.Single().FullName), Is.SameAs(domain.Companions.Single()));
        });
        Mock.Assert(() => batches.Get(Arg.AnyString, Arg.AnyInt), Occurs.Never());
    }

    // Task 2 carry: a lowercase hash in the requested name is the same companion.
    [Test]
    public void Resolve_LowercaseHash_SameCompanion()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));
        domain.Instrumenter.OnAssemblyLoaded(assembly);
        var hash = DistroAttributeNames.IdentityHash(assembly.GetName());

        var companion = domain.Instrumenter.Resolve("NewRelic.OtelDistro.Attr._" + hash.ToLowerInvariant() + "_1");

        Assert.That(companion, Is.SameAs(domain.Companions.Single()));
    }

    [Test]
    public void Resolve_UnknownBatch_ReturnsNull()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(Orders, UniqueName()));
        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(domain.Instrumenter.Resolve(DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 7)), Is.Null);
        Assert.That(domain.Companions, Has.Count.EqualTo(1));
    }

    [Test]
    public void Resolve_Concurrent_BuildsOnce()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var assembly = first.LoadCustomer(Compile(Orders, UniqueName()));
        first.Instrumenter.OnAssemblyLoaded(assembly);
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1);
        var results = new Assembly[8];
        using var barrier = new Barrier(results.Length);

        Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = results.Length }, i =>
        {
            barrier.SignalAndWait();
            results[i] = second.Instrumenter.Resolve(companionName);
        });

        Assert.Multiple(() =>
        {
            Assert.That(results, Has.All.Not.Null);
            Assert.That(results.Distinct().Count(), Is.EqualTo(1));
            Assert.That(second.Companions, Has.Count.EqualTo(1));
            Assert.That(second.Sites.Count, Is.EqualTo(2));
        });
    }

    [Test]
    public void Resolve_BuildFails_ReturnsNullWarnsOnceAndDoesNotRetry()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var assembly = first.LoadCustomer(Compile(Orders, UniqueName()));
        first.Instrumenter.OnAssemblyLoaded(assembly);
        Mock.Arrange(() => second.Host.Load(Arg.IsAny<byte[]>())).Throws(new InvalidOperationException("no load"));
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1);

        Assert.That(second.Instrumenter.Resolve(companionName), Is.Null);
        Assert.That(second.Instrumenter.Resolve(companionName), Is.Null);

        Mock.Assert(() => second.Host.Load(Arg.IsAny<byte[]>()), Occurs.Once());
        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute companion " + companionName + " not built: InvalidOperationException: no load." }));
    }

    // A companion loaded while Resolve builds one is ignored (prefix filter), and a customer assembly loaded by Resolve's
    // work is handled after it, outside the build lock.
    [Test]
    public void Resolve_LoadsDuringBuild_AreDeferred()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var second = NewDomain(batches: shared);
        var assembly = first.LoadCustomer(Compile(Orders, UniqueName()));
        first.Instrumenter.OnAssemblyLoaded(assembly);
        var other = second.LoadCustomer(Compile(OrdersShipOnly, UniqueName()));
        var sitesSeenByNested = -1;
        second.AfterCompanionLoad = companion =>
        {
            if (sitesSeenByNested < 0)
            {
                second.Instrumenter.OnAssemblyLoaded(companion);
                second.Instrumenter.OnAssemblyLoaded(other);
                sitesSeenByNested = second.Sites.Count;
            }
        };

        var resolved = second.Instrumenter.Resolve(DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1));

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.Not.Null);
            Assert.That(sitesSeenByNested, Is.EqualTo(2), "the nested customer load was handled re-entrantly");
            Assert.That(second.Sites.Count, Is.EqualTo(3));
            Assert.That(second.Registrations.Single().Definitions.Single().TargetMethod, Is.EqualTo("Ship"));
        });
    }

    // ---- coordinator failure (Review Focus 5) ----

    [Test]
    public void Registry_Unavailable_FallsBackToLocal()
    {
        var coordinator = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => coordinator.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>())).Throws(new InvalidOperationException("remoting gone"));
        Mock.Arrange(() => coordinator.Get(Arg.AnyString, Arg.AnyInt)).Throws(new InvalidOperationException("remoting gone"));
        var domain = NewDomain(batches: coordinator);
        var firstAssembly = domain.LoadCustomer(Compile(Orders, UniqueName()));
        var secondAssembly = domain.LoadCustomer(Compile(OrdersShipOnly, UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(firstAssembly);
        domain.Instrumenter.OnAssemblyLoaded(secondAssembly);

        Assert.Multiple(() =>
        {
            Assert.That(domain.Registrations, Has.Count.EqualTo(2), "attributes still work in this AppDomain");
            Assert.That(domain.Sites.Count, Is.EqualTo(3));
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute batch coordinator unavailable (InvalidOperationException: remoting gone); attribute companions are numbered in this AppDomain only from now on." }));
            Assert.That(domain.Instrumenter.Resolve(DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(firstAssembly.GetName()), 1)), Is.SameAs(domain.Companions[0]));
        });
        Mock.Assert(() => coordinator.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>()), Occurs.Once());
        Mock.Assert(() => coordinator.Get(Arg.AnyString, Arg.AnyInt), Occurs.Never());
    }

    [Test]
    public void Registry_AssignReturnsEmpty_FallsBackToLocal()
    {
        var coordinator = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => coordinator.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>())).Returns(new DistroAttributeBatch[0]);
        var domain = NewDomain(batches: coordinator);

        domain.Instrumenter.OnAssemblyLoaded(domain.LoadCustomer(Compile(Orders, UniqueName())));

        Assert.That(domain.Registrations, Has.Count.EqualTo(1));
        Assert.That(_logger.Messages(Level.Warn).Single(), Does.Contain("coordinator unavailable (it assigned no batches)"));
    }

    [Test]
    public void Registry_AssignReturnsNull_FallsBackToLocal()
    {
        var coordinator = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => coordinator.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>())).Returns((IReadOnlyList<DistroAttributeBatch>)null);
        var domain = NewDomain(batches: coordinator);

        domain.Instrumenter.OnAssemblyLoaded(domain.LoadCustomer(Compile(Orders, UniqueName())));

        Assert.That(domain.Registrations, Has.Count.EqualTo(1));
    }

    [Test]
    public void Registry_GetThrows_FallsBackToLocal()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var broken = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => broken.Get(Arg.AnyString, Arg.AnyInt)).Throws(new InvalidOperationException("remoting gone"));
        var second = NewDomain(batches: broken);
        var assembly = first.LoadCustomer(Compile(Orders, UniqueName()));
        first.Instrumenter.OnAssemblyLoaded(assembly);
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1);

        Assert.That(second.Instrumenter.Resolve(companionName), Is.Null, "this domain's own registry never saw the batch");
        Assert.That(second.Instrumenter.Resolve(companionName), Is.Null);

        Mock.Assert(() => broken.Get(Arg.AnyString, Arg.AnyInt), Occurs.Once());
        Assert.That(_logger.Messages(Level.Warn).Single(), Does.Contain("coordinator unavailable (InvalidOperationException: remoting gone)"));
    }

    // Edge of the switch: batch numbers the coordinator assigned before it went away keep their companions here; a new
    // local batch that reuses such a number with other methods would bind the wrong types, so it is not registered.
    [TestCase(false)]
    [TestCase(true)]
    public void Registry_FallbackBatchNumberAlreadyUsed_BatchSkipped(bool sameMethodCount)
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        var breakIt = false;
        var coordinator = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => coordinator.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>()))
            .Returns((string hash, IReadOnlyList<DistroAttributeBatchMethod> methods) => breakIt ? throw new InvalidOperationException("gone") : shared.Assign(hash, methods));
        Mock.Arrange(() => coordinator.Get(Arg.AnyString, Arg.AnyInt)).Returns((string hash, int batch) => shared.Get(hash, batch));
        var second = NewDomain(batches: coordinator);
        var name = UniqueName();
        var firstBuild = first.LoadCustomer(Compile(Orders, name));
        first.Instrumenter.OnAssemblyLoaded(firstBuild);
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(firstBuild.GetName()), 1);
        Assert.That(second.Instrumenter.Resolve(companionName), Is.Not.Null);
        breakIt = true;

        second.Instrumenter.OnAssemblyLoaded(second.LoadCustomer(Compile(sameMethodCount ? OrdersShipAndPack : OrdersShipOnly, name)));

        Assert.Multiple(() =>
        {
            Assert.That(second.Registrations, Is.Empty);
            Assert.That(second.Companions, Has.Count.EqualTo(1));
            Assert.That(_logger.Messages(Level.Warn).First(w => w.Contains("not instrumented")), Is.EqualTo("OTel distro mode: attribute method not instrumented: Acme.Orders.Ship(System.Int64): companion " + companionName + " not available (already built here with other methods; batch numbers changed when the coordinator became unavailable)"));
        });
    }

    [Test]
    public void Registry_PartialAssignment_UnassignedMethodsSkipped()
    {
        var coordinator = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => coordinator.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>()))
            .Returns((string hash, IReadOnlyList<DistroAttributeBatchMethod> methods) => new[] { new DistroAttributeBatch(1, new[] { methods[0] }, true) });
        var domain = NewDomain(batches: coordinator);

        domain.Instrumenter.OnAssemblyLoaded(domain.LoadCustomer(Compile(Orders, UniqueName())));

        Assert.Multiple(() =>
        {
            Assert.That(domain.Registrations.Single().Definitions.Single().TargetMethod, Is.EqualTo("Process"));
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute method not instrumented: Acme.Orders.Count(System.String,System.Int32): not assigned to a companion batch" }));
        });
    }

    // ---- signing ----

    [Test]
    public void Signer_UsedOnlyWhenProvided()
    {
        var signer = DistroStrongNameSigner.FromEmbeddedKey();
        var signedDomain = NewDomain(signer: signer);
        var unsignedDomain = NewDomain();

        signedDomain.Instrumenter.OnAssemblyLoaded(signedDomain.LoadCustomer(Compile(Orders, UniqueName())));
        unsignedDomain.Instrumenter.OnAssemblyLoaded(unsignedDomain.LoadCustomer(Compile(Orders, UniqueName())));

        var token = string.Concat(signer.PublicKeyToken.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        Assert.Multiple(() =>
        {
            Assert.That(signedDomain.Companions.Single().GetName().GetPublicKeyToken(), Is.EqualTo(signer.PublicKeyToken));
            Assert.That(signedDomain.Registrations.Single().Name, Does.EndWith("PublicKeyToken=" + token));
            Assert.That(unsignedDomain.Companions.Single().GetName().GetPublicKeyToken(), Is.Empty);
            Assert.That(unsignedDomain.Registrations.Single().Name, Does.EndWith("PublicKeyToken=null"));
        });
    }

    // M5: on .NET Framework a strong-named assembly's rewritten method cannot bind an unsigned companion (0x80131044, a
    // throw at JIT). With no signer there, strong-named assemblies are not instrumented: Warn when it references the API.
    [Test]
    public void StrongNamedTarget_SignerNeededButMissing_NotInstrumented_WarnsWhenItReferencesTheApi()
    {
        var domain = NewDomain(strongNamedTargetsNeedSigner: true);
        var api = DistroAttributeFixtureCompiler.Compile("namespace ApiStandIn { public class Marker { } }", "NewRelic.Api.Agent");
        var source = Orders.Replace("public class Orders", "public class Orders : ApiStandIn.Marker");
        var assembly = domain.LoadCustomer(DistroAttributeFixtureCompiler.Compile(Attributes + source, UniqueName(), DistroCompanionStandIn.RepositoryKeyFile(), new[] { DistroAttributeFixtureCompiler.ReferenceTo(api) }));
        Assert.That(assembly.GetName().GetPublicKeyToken(), Is.Not.Empty, "fixture precondition");

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attributes in " + assembly.FullName + " not scanned: " + StrongNamedReason + "." }));
            Assert.That(domain.Sites.Count, Is.EqualTo(0));
            Assert.That(domain.Companions, Is.Empty);
            Assert.That(domain.Registrations, Is.Empty);
        });
        Mock.Assert(() => domain.Host.OpenImage(Arg.IsAny<Assembly>()), Occurs.Never());
    }

    [Test]
    public void StrongNamedTarget_SignerNeededButMissing_NoApiReference_LogsDebug()
    {
        var domain = NewDomain(strongNamedTargetsNeedSigner: true);
        var assembly = domain.LoadCustomer(DistroAttributeFixtureCompiler.Compile(Attributes + Orders, UniqueName(), DistroCompanionStandIn.RepositoryKeyFile()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Is.Empty);
            Assert.That(_logger.Messages(Level.Debug), Is.EqualTo(new[] { "OTel distro mode: attributes in " + assembly.FullName + " not scanned: " + StrongNamedReason + "." }));
            Assert.That(domain.Registrations, Is.Empty);
        });
    }

    // The guard applies only to a strong-named target, only when a signer is needed, and only when it is missing.
    // A name with no key information at all (GetPublicKeyToken returns null, not empty) is not strong-named either.
    [Test]
    public void StrongNamedTarget_NameWithoutKeyInformation_IsNotGuarded()
    {
        var domain = NewDomain(strongNamedTargetsNeedSigner: true);
        var assembly = new UnreadableReferencesAssembly(new AssemblyName(UniqueName() + ", Version=1.0.0.0"));
        Assert.That(assembly.GetName().GetPublicKeyToken(), Is.Null, "fixture precondition");

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attributes in " + assembly.GetName().FullName + " not scanned: no readable image." }));
    }

    [Test]
    public void StrongNamedTarget_GuardOnlyWhenNeededAndMissing()
    {
        var keyFile = DistroCompanionStandIn.RepositoryKeyFile();
        var unsignedTarget = NewDomain(strongNamedTargetsNeedSigner: true);
        var signerPresent = NewDomain(signer: DistroStrongNameSigner.FromEmbeddedKey(), strongNamedTargetsNeedSigner: true);
        var notNeeded = NewDomain();

        unsignedTarget.Instrumenter.OnAssemblyLoaded(unsignedTarget.LoadCustomer(Compile(Orders, UniqueName())));
        signerPresent.Instrumenter.OnAssemblyLoaded(signerPresent.LoadCustomer(DistroAttributeFixtureCompiler.Compile(Attributes + Orders, UniqueName(), keyFile)));
        notNeeded.Instrumenter.OnAssemblyLoaded(notNeeded.LoadCustomer(DistroAttributeFixtureCompiler.Compile(Attributes + Orders, UniqueName(), keyFile)));

        Assert.Multiple(() =>
        {
            Assert.That(unsignedTarget.Registrations, Has.Count.EqualTo(1));
            Assert.That(signerPresent.Registrations, Has.Count.EqualTo(1));
            Assert.That(notNeeded.Registrations, Has.Count.EqualTo(1));
            Assert.That(_logger.Messages(Level.Warn), Is.Empty);
        });
    }

    [Test]
    public void TryLoadEmbeddedSigner_ReturnsTheEmbeddedKey()
    {
        var signer = DistroAttributeInstrumenter.TryLoadEmbeddedSigner();

        Assert.That(signer, Is.Not.Null);
        Assert.That(signer.PublicKeyToken, Is.EqualTo(DistroStrongNameSigner.FromEmbeddedKey().PublicKeyToken));
        Assert.That(_logger.Messages(Level.Warn), Is.Empty);
    }

    // Ruling R8: a key that cannot be loaded degrades to unsigned companions with one Warn.
    [Test]
    public void TryCreateSigner_FactoryThrows_ReturnsNullAndWarns()
    {
        var signer = DistroAttributeInstrumenter.TryCreateSigner(() => throw new InvalidOperationException("no key"));

        Assert.That(signer, Is.Null);
        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute companions are not strong-named (InvalidOperationException: no key); strong-named callers cannot bind them." }));
    }

    [Test]
    public void TryCreateSigner_NullFactory_ReturnsNullAndWarns()
    {
        Assert.That(DistroAttributeInstrumenter.TryCreateSigner(null), Is.Null);
        Assert.That(_logger.Messages(Level.Warn).Single(), Does.Contain("not strong-named (ArgumentNullException"));
    }

    // ---- generic declaring types (ruling R6) ----

    // OTel passes a generic type's first non-generic base (here object) as TTarget, so the resolver finds the type by
    // name; the site's argument signature then picks the right overload, so the method is kept, not skipped or warned.
    [Test]
    public void GenericDeclaringType_ResolvesToTheRightOverload()
    {
        var domain = NewDomain();
        var assembly = domain.LoadCustomer(Compile(@"
namespace Acme
{
    public class Repo<T>
    {
        [NewRelic.Api.Agent.Trace] public void Save(T item) { }
        [NewRelic.Api.Agent.Trace] public void Save(int id) { }
    }
}", UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.That(domain.Registrations.Single().Definitions.Select(d => d.TargetSignatureTypes[1]), Is.EqualTo(new[] { "!0", "System.Int32" }));
        Assert.That(_logger.Messages(Level.Warn), Is.Empty);
        domain.Sites.TryGet(0, out var byGeneric);
        domain.Sites.TryGet(1, out var byInt);
        var viaGeneric = DistroMethodResolver.Resolve(byGeneric, typeof(object), new[] { typeof(int) }, new[] { assembly });
        var viaInt = DistroMethodResolver.Resolve(byInt, typeof(object), new[] { typeof(int) }, new[] { assembly });
        Assert.Multiple(() =>
        {
            Assert.That(viaGeneric.Outcome, Is.EqualTo(DistroResolutionOutcome.Resolved));
            Assert.That(viaGeneric.ArgumentSignature, Is.EqualTo("!0"));
            Assert.That(viaInt.Outcome, Is.EqualTo(DistroResolutionOutcome.Resolved));
            Assert.That(viaInt.ArgumentSignature, Is.EqualTo("System.Int32"));
            Assert.That(viaGeneric.FunctionId, Is.Not.EqualTo(viaInt.FunctionId));
        });
    }

    // ---- diagnostics ----

    [Test]
    public void Diagnostics_InfoLineFormat()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            DistroAttributeDiagnostics.ReportAssembly("Acme.Lib, Version=1.0.0.0", 3, 1, "NewRelic.OtelDistro.Attr._ABCDEF0123456789_1", 1.24, 3.5, 10.04);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        Assert.That(_logger.Messages(Level.Info), Is.EqualTo(new[]
        {
            "OTel distro mode: attributes in Acme.Lib, Version=1.0.0.0: 3 instrumented, 1 skipped, companion NewRelic.OtelDistro.Attr._ABCDEF0123456789_1, scan-ms=1.2 build-ms=3.5 register-ms=10.0",
        }));
    }

    [Test]
    public void Diagnostics_WarnLineFormat_TextWithBracesIsLiteral()
    {
        DistroAttributeDiagnostics.ReportMethodNotInstrumented("Acme.Orders", "Run", new[] { "System.String", "System.Int32" }, "reason {0} with braces");

        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute method not instrumented: Acme.Orders.Run(System.String,System.Int32): reason {0} with braces" }));
    }

    [Test]
    public void Diagnostics_HeldUntilLoggerReady_ThenFlushedInOrder_AndMetricsCounted()
    {
        DistroAttributeDiagnostics.ResetForTesting();
        DistroAttributeDiagnostics.ReportMethodNotInstrumented("Acme.Orders", "Run", new string[0], "generic method");
        DistroAttributeDiagnostics.ReportAssembly("Acme", 3, 1, "none", 0, 0, 0);
        Assert.That(_logger.Messages(Level.Info).Concat(_logger.Messages(Level.Warn)), Is.Empty, "Core's logger may be the no-op one");

        DistroAttributeDiagnostics.SetLoggerReady(true);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute method not instrumented: Acme.Orders.Run(): generic method" }));
            Assert.That(_logger.Messages(Level.Info), Has.Length.EqualTo(1));
        });

        DistroAttributeDiagnostics.SetLoggerReady(false);
        DistroAttributeDiagnostics.ReportAssembly("Acme", 0, 0, "none", 0, 0, 0);
        Assert.That(_logger.Messages(Level.Info), Has.Length.EqualTo(1), "held again after shutdown");

        var metrics = new List<string>();
        DistroConfigMetrics.SetMetricSink(metrics.Add);
        Assert.That(metrics, Is.EqualTo(new[]
        {
            DistroAttributeDiagnostics.InstrumentedMetricName, DistroAttributeDiagnostics.InstrumentedMetricName, DistroAttributeDiagnostics.InstrumentedMetricName,
            DistroAttributeDiagnostics.SkippedMetricName,
        }));
        Assert.That(DistroAttributeDiagnostics.InstrumentedMetricName, Is.EqualTo("Supportability/Dotnet/OtelDistro/Attributes/Instrumented"));
        Assert.That(DistroAttributeDiagnostics.SkippedMetricName, Is.EqualTo("Supportability/Dotnet/OtelDistro/Attributes/Skipped"));
    }

    [Test]
    public void Diagnostics_HeldLinesAreBounded()
    {
        DistroAttributeDiagnostics.ResetForTesting();
        for (var i = 0; i < DistroAttributeDiagnostics.MaxHeldLines + 5; i++)
        {
            DistroAttributeDiagnostics.ReportMethodNotInstrumented("Acme.Orders", "Run" + i, new string[0], "generic method");
        }

        DistroAttributeDiagnostics.SetLoggerReady(true);

        Assert.That(_logger.Messages(Level.Warn), Has.Length.EqualTo(DistroAttributeDiagnostics.MaxHeldLines + 1));
        Assert.That(_logger.Messages(Level.Warn).Last(), Is.EqualTo("OTel distro mode: 5 attribute diagnostic lines were dropped before the agent started."));
    }

    [Test]
    public void Diagnostics_LoggerThrows_DoesNotThrow()
    {
        var logger = Mock.Create<ILogger>();
        Mock.Arrange(() => logger.IsEnabledFor(Arg.IsAny<Level>())).Returns(true);
        Mock.Arrange(() => logger.IsWarnEnabled).Returns(true);
        Mock.Arrange(() => logger.IsInfoEnabled).Returns(true);
        Mock.Arrange(() => logger.Warn(Arg.AnyString, Arg.IsAny<object[]>())).Throws(new InvalidOperationException("log"));
        Mock.Arrange(() => logger.Info(Arg.AnyString, Arg.IsAny<object[]>())).Throws(new InvalidOperationException("log"));
        Log.Initialize(logger);

        Assert.DoesNotThrow(() =>
        {
            DistroAttributeDiagnostics.ReportMethodNotInstrumented("Acme.Orders", "Run", new string[0], "x");
            DistroAttributeDiagnostics.ReportAssembly("Acme", 0, 0, "none", 0, 0, 0);
            DistroAttributeDiagnostics.SetLoggerReady(false);
            DistroAttributeDiagnostics.ReportAssembly("Acme", 0, 0, "none", 0, 0, 0);
            DistroAttributeDiagnostics.SetLoggerReady(true);
        });
    }

    // ---- construction ----

    [Test]
    public void Ctor_NullArguments_Throw()
    {
        var host = Mock.Create<IDistroCompanionHost>();
        var local = new DistroLocalAttributeBatches();
        var sites = new DistroRuntimeSites();
        var directory = new DistroSiteDirectory(null, sites);
        var callTarget = new DistroCallTargetReference("A", "B.C");

        Assert.Multiple(() =>
        {
            Assert.That(() => new DistroAttributeInstrumenter(null, local, local, sites, directory, callTarget, "O", null), Throws.ArgumentNullException);
            Assert.That(() => new DistroAttributeInstrumenter(host, null, local, sites, directory, callTarget, "O", null), Throws.ArgumentNullException);
            Assert.That(() => new DistroAttributeInstrumenter(host, local, null, sites, directory, callTarget, "O", null), Throws.ArgumentNullException);
            Assert.That(() => new DistroAttributeInstrumenter(host, local, local, null, directory, callTarget, "O", null), Throws.ArgumentNullException);
            Assert.That(() => new DistroAttributeInstrumenter(host, local, local, sites, null, callTarget, "O", null), Throws.ArgumentNullException);
            Assert.That(() => new DistroAttributeInstrumenter(host, local, local, sites, directory, null, "O", null), Throws.ArgumentNullException);
            Assert.That(() => new DistroAttributeInstrumenter(host, local, local, sites, directory, callTarget, null, null), Throws.ArgumentNullException);
            Assert.That(() => new DistroAttributeInstrumenter(host, local, local, sites, directory, callTarget, "O", null), Throws.Nothing);
        });
    }

    // ---- re-entrancy and races ----

    [Test]
    public void OnAssemblyLoaded_UnreadableAssemblyDuringHandling_DoesNotThrow_LogsWarn()
    {
        var domain = NewDomain();
        domain.AfterCompanionLoad = _ => domain.Instrumenter.OnAssemblyLoaded(new ThrowingAssembly());

        Assert.DoesNotThrow(() => domain.Instrumenter.OnAssemblyLoaded(domain.LoadCustomer(Compile(Orders, UniqueName()))));

        Assert.That(_logger.Messages(Level.Warn), Is.EqualTo(new[] { "OTel distro mode: attribute instrumentation of an assembly failed: NotSupportedException: no name" }));
        Assert.That(domain.Registrations, Has.Count.EqualTo(1));
    }

    // The per-companion lock is re-entrant, so a request for the companion from inside its own load (same thread) must
    // not build a second copy.
    [Test]
    public void Resolve_OwnCompanionDuringItsBuild_ReturnsNull_NoSecondCopy()
    {
        var domain = NewDomain();
        Assembly nested = null;
        var asked = false;
        domain.AfterCompanionLoad = companion =>
        {
            asked = true;
            nested = domain.Instrumenter.Resolve(companion.GetName().Name);
        };

        domain.Instrumenter.OnAssemblyLoaded(domain.LoadCustomer(Compile(Orders, UniqueName())));

        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.True);
            Assert.That(nested, Is.Null);
            Assert.That(domain.Companions, Has.Count.EqualTo(1));
            Assert.That(domain.Sites.Count, Is.EqualTo(2));
            Assert.That(domain.Registrations, Has.Count.EqualTo(1));
            Assert.That(domain.Instrumenter.Resolve(domain.Companions[0].GetName().Name), Is.SameAs(domain.Companions[0]));
        });
    }

    // Two threads build the view of one identity at once (Resolve and the AssemblyLoad handler): the first one stored
    // wins and the companion is built once.
    [Test]
    public void Resolve_ViewRace_UsesTheStoredViewAndBuildsOnce()
    {
        var shared = new DistroLocalAttributeBatches();
        var first = NewDomain(batches: shared);
        Assembly secondBuild = null;
        DistroAttributeInstrumenter secondInstrumenter = null;

        // Another thread handles this build's AssemblyLoad while Resolve looks the assembly up. The hook runs outside
        // JustMock: JustMock holds a lock while it runs an arranged callback, so a callback that waits for another thread
        // calling a mock deadlocks.
        var second = NewDomain(batches: shared, beforeFindLoaded: () => Task.Run(() => secondInstrumenter.OnAssemblyLoaded(secondBuild)).Wait());
        secondInstrumenter = second.Instrumenter;
        var name = UniqueName();
        first.Instrumenter.OnAssemblyLoaded(first.LoadCustomer(Compile(Orders, name)));
        secondBuild = second.LoadCustomer(Compile(OrdersProcessOnly, name));

        var companion = second.Instrumenter.Resolve(DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(secondBuild.GetName()), 1));

        Assert.Multiple(() =>
        {
            Assert.That(companion, Is.SameAs(second.Companions.Single()));
            Assert.That(second.Sites.Count, Is.EqualTo(2));
            Assert.That(second.Sites.IsOn(SiteIndex(second, "Process")), Is.True);
            Assert.That(_logger.Messages(Level.Info).Where(m => m.Contains("built on request")), Is.Empty, "the AssemblyLoad handler built it");
        });
    }

    // Two threads see the coordinator fail at once: still one Warn. (A hand-written registry: see the ViewRace test.)
    [Test]
    public void Registry_ConcurrentFailures_OneWarn()
    {
        Domain domain = null;
        Assembly secondAssembly = null;
        var coordinator = new FailingBatches(call =>
        {
            if (call == 1)
            {
                // Fails on another thread (which switches and warns) before this call fails too.
                Task.Run(() => domain.Instrumenter.OnAssemblyLoaded(secondAssembly)).Wait();
            }
        });
        domain = NewDomain(batches: coordinator);
        var firstAssembly = domain.LoadCustomer(Compile(Orders, UniqueName()));
        secondAssembly = domain.LoadCustomer(Compile(OrdersShipOnly, UniqueName()));

        domain.Instrumenter.OnAssemblyLoaded(firstAssembly);

        Assert.Multiple(() =>
        {
            Assert.That(coordinator.Calls, Is.EqualTo(2));
            Assert.That(_logger.Messages(Level.Warn), Has.Length.EqualTo(1));
            Assert.That(domain.Registrations, Has.Count.EqualTo(2));
        });
    }

    // Batch data comes from another AppDomain through the coordinator; a key without the assembly prefix still gives a
    // valid off site.
    [Test]
    public void Resolve_BatchKeyWithoutAssemblyPart_OffSiteNamedByKey()
    {
        var batches = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => batches.Get("0123456789ABCDEF", 1))
            .Returns(new DistroAttributeBatch(1, new[] { new DistroAttributeBatchMethod("Weird", 0, "Acme.Type", "Run", null) }, false));
        var domain = NewDomain(batches: batches);

        var companion = domain.Instrumenter.Resolve("NewRelic.OtelDistro.Attr._0123456789ABCDEF_1");

        Assert.That(companion, Is.Not.Null);
        Assert.That(domain.Sites.TryGet(0, out var site) && site.AssemblyName == "Weird" && site.ArgumentSignature.Length == 0, Is.True);
        Assert.That(domain.Sites.IsOn(0), Is.False);
    }

    // ---- helpers ----

    private static byte[] Compile(string source, string assemblyName) => DistroAttributeFixtureCompiler.Compile(Attributes + source, assemblyName);

    private static string UniqueName(string prefix = "AttrFixture") => prefix + "_" + Guid.NewGuid().ToString("N");

    private static string Key(string assembly, string type, string method, params string[] parameters) =>
        assembly + "|" + type + "|" + method + "|" + string.Join(",", parameters);

    private static DistroInstrumentationSites ReadBuildTime()
    {
        var table = Build(new Row { Method = "A" }, new Row { Method = "B" }, new Row { Method = "C" });
        Assert.That(InstrumentationDefinitionsTable.TryRead(table, out _, out var sites, out _, out var failureReason), Is.True, failureReason);
        return sites;
    }

    private static int SiteIndex(Domain domain, string methodName)
    {
        for (var i = 0; i < domain.Sites.Count; i++)
        {
            if (domain.Sites.TryGet(i, out var site) && site.MethodName == methodName)
            {
                return i;
            }
        }

        throw new AssertionException("no site for " + methodName);
    }

    // Calls the integration type's OnMethodBegin as OTel's rewritten IL would and returns the site index it forwarded.
    private static int InvokeBegin(Domain domain, Assembly companion, string methodKey, object[] arguments, Type[] argumentTypes)
    {
        var integration = companion.GetType(DistroAttributeNames.IntegrationTypeName(methodKey), true);
        var begin = integration.GetMethod("OnMethodBegin").MakeGenericMethod(new[] { typeof(object) }.Concat(argumentTypes).ToArray());
        begin.Invoke(null, new object[] { new object() }.Concat(arguments).ToArray());

        var callTarget = begin.ReturnType.Assembly.GetType(CallTargetTypeName, true);
        var calls = (IList)callTarget.GetField("Calls").GetValue(null);
        var call = (object[])calls[calls.Count - 1];
        Assert.That(call[1], Is.SameAs(integration));
        return (int)call[2];
    }

    private Domain NewDomain(IDistroAttributeBatches batches = null, DistroInstrumentationSites buildTime = null, DistroStrongNameSigner signer = null, string otelName = null, Action beforeFindLoaded = null, bool strongNamedTargetsNeedSigner = false)
    {
        var domain = new Domain();
        _domains.Add(domain);
        domain.StandIn = domain.Loader.Load(signer == null ? _unsignedStandIn.Value : _signedStandIn.Value);

        var host = Mock.Create<IDistroCompanionHost>();
        Mock.Arrange(() => host.OpenImage(Arg.IsAny<Assembly>()))
            .Returns((Assembly assembly) => domain.Images.TryGetValue(assembly, out var image) ? new MemoryStream(image) : null);
        Mock.Arrange(() => host.Load(Arg.IsAny<byte[]>())).Returns((byte[] image) =>
        {
            var companion = domain.Loader.Load(image);
            domain.Companions.Add(companion);
            domain.AfterCompanionLoad?.Invoke(companion);
            return companion;
        });
        Mock.Arrange(() => host.FindLoaded(Arg.AnyString))
            .Returns((string hash) => domain.Findable.FirstOrDefault(a => DistroAttributeNames.IdentityHash(a.GetName()) == hash));
        string ignored;
        Mock.Arrange(() => host.Register(Arg.IsAny<IReadOnlyList<DistroCallTargetDefinition>>(), Arg.AnyString, out ignored))
            .Returns(new RegisterHandler((IReadOnlyList<DistroCallTargetDefinition> definitions, string name, out string failure) =>
            {
                domain.Registrations.Add((definitions.ToArray(), name));
                failure = domain.RegisterResult ? null : domain.RegisterFailure;
                return domain.RegisterResult;
            }));
        domain.Host = host;

        domain.Directory = new DistroSiteDirectory(buildTime, domain.Sites);
        var local = new DistroLocalAttributeBatches();
        domain.Instrumenter = new DistroAttributeInstrumenter(
            beforeFindLoaded == null ? host : new HookedHost(host, beforeFindLoaded),
            batches ?? local,
            local,
            domain.Sites,
            domain.Directory,
            new DistroCallTargetReference(domain.StandIn.FullName, CallTargetTypeName),
            otelName ?? domain.StandIn.FullName,
            signer,
            strongNamedTargetsNeedSigner);
        return domain;
    }

    /// <summary>One AppDomain's view: its own loader, host, run-time sites and instrumenter.</summary>
    private sealed class Domain : IDisposable
    {
        public DistroCompanionTestLoader Loader { get; } = new DistroCompanionTestLoader();

        public Dictionary<Assembly, byte[]> Images { get; } = new Dictionary<Assembly, byte[]>();

        public List<Assembly> Findable { get; } = new List<Assembly>();

        public List<Assembly> Companions { get; } = new List<Assembly>();

        public List<(DistroCallTargetDefinition[] Definitions, string Name)> Registrations { get; } = new List<(DistroCallTargetDefinition[], string)>();

        public DistroRuntimeSites Sites { get; } = new DistroRuntimeSites();

        public bool RegisterResult { get; set; } = true;

        public string RegisterFailure { get; set; }

        public Action<Assembly> AfterCompanionLoad { get; set; }

        public Assembly StandIn { get; set; }

        public IDistroCompanionHost Host { get; set; }

        public DistroSiteDirectory Directory { get; set; }

        public DistroAttributeInstrumenter Instrumenter { get; set; }

        /// <summary>Loads a customer assembly: readable (its image is known) and findable by identity.</summary>
        public Assembly LoadCustomer(byte[] image)
        {
            var assembly = Loader.Load(image);
            Images[assembly] = image;
            Findable.Add(assembly);
            return assembly;
        }

        public void Dispose() => Loader.Dispose();
    }

    /// <summary>Forwards to the mock, running a hook before <see cref="FindLoaded"/> outside JustMock.</summary>
    private sealed class HookedHost : IDistroCompanionHost
    {
        private readonly IDistroCompanionHost _inner;
        private readonly Action _beforeFindLoaded;

        public HookedHost(IDistroCompanionHost inner, Action beforeFindLoaded)
        {
            _inner = inner;
            _beforeFindLoaded = beforeFindLoaded;
        }

        public Assembly Load(byte[] image) => _inner.Load(image);

        public Stream OpenImage(Assembly assembly) => _inner.OpenImage(assembly);

        public bool Register(IReadOnlyList<DistroCallTargetDefinition> definitions, string integrationAssemblyFullName, out string failure) =>
            _inner.Register(definitions, integrationAssemblyFullName, out failure);

        public Assembly FindLoaded(string identityHash)
        {
            _beforeFindLoaded();
            return _inner.FindLoaded(identityHash);
        }
    }

    /// <summary>A coordinator whose every Assign fails, after a per-call hook.</summary>
    private sealed class FailingBatches : IDistroAttributeBatches
    {
        private readonly Action<int> _beforeFailing;
        private int _calls;

        public FailingBatches(Action<int> beforeFailing) => _beforeFailing = beforeFailing;

        public int Calls => Volatile.Read(ref _calls);

        public IReadOnlyList<DistroAttributeBatch> Assign(string identityHash, IReadOnlyList<DistroAttributeBatchMethod> methods)
        {
            _beforeFailing(Interlocked.Increment(ref _calls));
            throw new InvalidOperationException("remoting gone");
        }

        public DistroAttributeBatch Get(string identityHash, int batch) => throw new InvalidOperationException("remoting gone");
    }

    /// <summary>An assembly with no image whose references cannot be read.</summary>
    private sealed class UnreadableReferencesAssembly : Assembly
    {
        private readonly AssemblyName _name;

        public UnreadableReferencesAssembly(AssemblyName name)
        {
            _name = name;
        }

        public override bool IsDynamic => false;

        public override string FullName => _name.FullName;

        public override string Location => string.Empty;

        public override AssemblyName GetName() => _name;

        public override AssemblyName[] GetReferencedAssemblies() => throw new NotSupportedException("no references");
    }

    /// <summary>An assembly whose identity cannot be read, to reach the handler's last-resort catch.</summary>
    private sealed class ThrowingAssembly : Assembly
    {
        public override bool IsDynamic => false;

        public override string FullName => throw new NotSupportedException("no name");

        public override AssemblyName GetName() => throw new NotSupportedException("no name");
    }
}
