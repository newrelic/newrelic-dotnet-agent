// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NewRelic.Agent.Extensions.Logging;
using NUnit.Framework;
using Telerik.JustMock;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The attribute instrumenter and the customer-XML run-time instrumenter share ONE
/// <see cref="DistroCompanionCache"/> per AppDomain, so for a given companion name there is exactly one build, one
/// <see cref="DistroRuntimeSites.AppendRange"/> and one <c>method key -&gt; global site index</c> map, whichever resolve
/// hook triggers it. Both paths then turn their sites on through that one map, so neither hook's companion can strand the
/// other's sites.
/// </summary>
/// <remarks>
/// A "domain" here is one shared cache with its own host, loader, run-time sites, directory, an attribute instrumenter and
/// an XML instrumenter; two domains sharing one batch coordinator stand for two AppDomains sharing the process-wide
/// coordinator. These exercise the two instrumenters against each other -- the single-instrumenter behavior is covered by
/// <see cref="DistroAttributeInstrumenterTests"/> and <see cref="DistroXmlRuntimeInstrumenterTests"/>.
/// </remarks>
[TestFixture]
public class DistroSharedCompanionCacheTests
{
    private const string CallTargetTypeName = "TestDoubles.DistroCompanionTestCallTarget";
    private const string CustomerFactory = "NewRelic.Agent.Core.Tracer.Factories.CustomTracerFactory";

    // A plain customer assembly the XML points target by name (no attributes).
    private const string Catalog = @"
namespace Shop
{
    public class Catalog
    {
        public void Browse() { }
    }
}";

    // The NR attribute types plus an attributed assembly, for the attribute path.
    private const string Attributes = @"
namespace NewRelic.Api.Agent
{
    public sealed class TransactionAttribute : System.Attribute { public bool Web { get; set; } }
    public sealed class TraceAttribute : System.Attribute { }
}
";

    private const string Orders = @"
namespace Acme
{
    public class Orders
    {
        [NewRelic.Api.Agent.Transaction] public void Process() { }
        [NewRelic.Api.Agent.Trace] public int Count(string region, int limit) => limit;
    }
}";

    private const ulong BrowseKey = 100;

    private static readonly Lazy<byte[]> _standIn = new Lazy<byte[]>(() => DistroCompanionStandIn.Compile("SharedCacheStandIn", strongNamed: false));

    private readonly List<Domain> _domains = new List<Domain>();
    private DistroRecordingLogger _logger;

    private delegate bool RegisterHandler(IReadOnlyList<DistroCallTargetDefinition> definitions, string integrationAssemblyFullName, out string failure);

    [SetUp]
    public void SetUp()
    {
        DistroAttributeDiagnostics.ResetForTesting();
        DistroXmlRuntimeDiagnostics.ResetForTesting();
        DistroConfigMetrics.ResetForTesting();
        _logger = new DistroRecordingLogger();
        Log.Initialize(_logger);
        DistroAttributeDiagnostics.SetLoggerReady(true);
        DistroXmlRuntimeDiagnostics.SetLoggerReady(true);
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
        DistroXmlRuntimeDiagnostics.ResetForTesting();
        DistroConfigMetrics.ResetForTesting();
    }

    // A target method JITs in a domain that did not create the XML batch; the attribute resolve hook answers first and
    // builds the XML companion. With the shared cache its one site is the very one this domain's XML then turns on, so the
    // loaded companion fires. (Before the fix the two instrumenters appended separate ranges, the attribute companion was
    // loaded against an all-off range, and the XML on-switch flipped a different range: customer XML never fired here.)
    [Test]
    public void AttributeHookResolvesXmlBatchFirst_XmlApplyDesiredStillTurnsOn()
    {
        var coordinator = new DistroLocalAttributeBatches();
        var a = NewDomain(coordinator);
        var b = NewDomain(coordinator);
        var name = "Shop.Xml_" + Guid.NewGuid().ToString("N");

        // Domain A creates the XML batch (identity H, batch 1), builds and registers its companion.
        var assemblyA = a.LoadTarget(Catalog, name);
        a.Xml.OnAssemblyLoaded(assemblyA);
        var point = XmlPoint(name, "Shop.Catalog", "Browse", BrowseKey, 1);
        Assume.That(a.Xml.ApplyDesired(new[] { point }).Added, Is.EqualTo(1));
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assemblyA.GetName()), 1);

        // Domain B: the target assembly is loaded (its method is about to JIT) and the ATTRIBUTE hook resolves the XML
        // companion first.
        var assemblyB = b.LoadTarget(Catalog, name);
        var loadedCompanion = b.Attribute.Resolve(companionName);

        Assert.Multiple(() =>
        {
            Assert.That(loadedCompanion, Is.Not.Null, "the attribute hook builds the XML companion so the JITing method binds");
            Assert.That(b.Companions, Has.Count.EqualTo(1), "one build");
            Assert.That(b.Sites.Count, Is.EqualTo(1), "one AppendRange");
            Assert.That(b.Sites.IsOn(0), Is.False, "the scaffold is off until this domain's own XML turns it on");
        });

        // This domain's own XML then turns the point on.
        b.Xml.OnAssemblyLoaded(assemblyB);
        var applied = b.Xml.ApplyDesired(new[] { point });

        Assert.Multiple(() =>
        {
            Assert.That(applied.Added, Is.EqualTo(1));
            Assert.That(b.Sites.Count, Is.EqualTo(1), "still one site -- the XML path reused the attribute hook's companion, no second append");
            Assert.That(b.Companions, Has.Count.EqualTo(1), "no second companion built");
            Assert.That(b.Sites.IsOn(0), Is.True, "the site the loaded companion references is now on");
        });
        b.Sites.TryGet(0, out var site);
        Assert.Multiple(() =>
        {
            Assert.That(site.TracerFactoryName, Is.EqualTo(CustomerFactory));
            Assert.That(site.MethodName, Is.EqualTo("Browse"));
            Assert.That(site.PointKey, Is.EqualTo(1UL));
        });

        // The companion the attribute hook loaded forwards exactly the global index that is now on with the XML site.
        var forwarded = InvokeBegin(loadedCompanion, argumentTypeCount: 0);
        Assert.Multiple(() =>
        {
            Assert.That(forwarded, Is.EqualTo(b.Directory.ToGlobalIndex(0)), "the loaded companion points at the one shared site");
            Assert.That(b.Directory.IsOn(forwarded), Is.True, "and that site is on with the customer XML record");
            Assert.That(b.Directory.TryGet(forwarded, out var viaDirectory) && viaDirectory.TracerFactoryName == CustomerFactory, Is.True);
        });
    }

    // The two resolve hooks for one companion build it once. The attribute hook builds the XML batch's companion, the
    // XML hook then resolves the same name and reuses it -- one AppendRange, no duplicate off-range.
    [Test]
    public void SharedBuilder_OneAppendRangePerBatch()
    {
        var coordinator = new DistroLocalAttributeBatches();
        var a = NewDomain(coordinator);
        var b = NewDomain(coordinator);
        var name = "Shop.XmlOnce_" + Guid.NewGuid().ToString("N");

        var assemblyA = a.LoadTarget(Catalog, name);
        a.Xml.OnAssemblyLoaded(assemblyA);
        Assume.That(a.Xml.ApplyDesired(new[] { XmlPoint(name, "Shop.Catalog", "Browse", BrowseKey, 1) }).Added, Is.EqualTo(1));
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assemblyA.GetName()), 1);

        var viaAttribute = b.Attribute.Resolve(companionName);
        var viaXml = b.Xml.Resolve(companionName);

        Assert.Multiple(() =>
        {
            Assert.That(viaAttribute, Is.Not.Null);
            Assert.That(viaXml, Is.SameAs(viaAttribute), "both hooks resolve the one built companion");
            Assert.That(b.Companions, Has.Count.EqualTo(1), "built exactly once");
            Assert.That(b.Sites.Count, Is.EqualTo(1), "one AppendRange for the batch -- no duplicate off-range");
        });
    }

    // The reverse order: the XML hook resolves an attribute batch's companion first; the attribute path then instruments
    // its own build normally -- the XML-built scaffold does not freeze the attribute on-state, and nothing is re-appended.
    [Test]
    public void XmlHookResolvesAttributeBatchFirst_AttributePathStillInstruments()
    {
        var coordinator = new DistroLocalAttributeBatches();
        var a = NewDomain(coordinator);
        var b = NewDomain(coordinator);
        var name = "Acme.Attr_" + Guid.NewGuid().ToString("N");

        // Domain A instruments the attributed assembly: identity H, attribute batch 1 (Process, Count).
        var assemblyA = a.LoadTarget(Attributes + Orders, name);
        a.Attribute.OnAssemblyLoaded(assemblyA);
        Assume.That(a.Companions, Has.Count.EqualTo(1));
        var companionName = DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assemblyA.GetName()), 1);

        // Domain B: the XML resolve hook answers for the attribute companion first (a method of that batch is JITing).
        var loadedByXml = b.Xml.Resolve(companionName);

        Assert.Multiple(() =>
        {
            Assert.That(loadedByXml, Is.Not.Null, "the XML hook builds the attribute companion so the JITing method binds");
            Assert.That(b.Companions, Has.Count.EqualTo(1));
            Assert.That(b.Sites.Count, Is.EqualTo(2), "the batch's two methods, appended once");
            Assert.That(b.Sites.IsOn(0) || b.Sites.IsOn(1), Is.False, "an XML-built scaffold is all off");
        });

        // This domain's own attribute path then runs on its build and turns its attributed sites on.
        var assemblyB = b.LoadTarget(Attributes + Orders, name);
        b.Attribute.OnAssemblyLoaded(assemblyB);

        Assert.Multiple(() =>
        {
            Assert.That(b.Companions, Has.Count.EqualTo(1), "the attribute path reused the XML hook's companion, no second build");
            Assert.That(b.Sites.Count, Is.EqualTo(2), "no second append");
            Assert.That(b.Sites.IsOn(0) && b.Sites.IsOn(1), Is.True, "both attributed methods are now on -- the attribute path still works");
            Assert.That(b.Registrations, Is.Empty, "the batch was registered by the other domain");
        });
    }

    // ---- helpers ----

    private static DistroXmlRuntimePoint XmlPoint(string assemblyName, string typeName, string methodName, ulong methodKeyHash, ulong pointKey) =>
        new DistroXmlRuntimePoint(
            file: "customer.xml",
            assemblyName: assemblyName,
            typeName: typeName,
            methodName: methodName,
            parameterTypeNames: new string[0],
            tracerFactoryName: CustomerFactory,
            metricName: null,
            tracerArguments: 0,
            transactionNamingPriority: 0,
            minVersion: null,
            maxVersion: null,
            methodKeyHash: methodKeyHash,
            pointKey: pointKey,
            logForwarding: false);

    // Calls the companion's single integration type's OnMethodBegin as OTel's rewritten IL would, and returns the global
    // site index it forwarded to the call target.
    private static int InvokeBegin(Assembly companion, int argumentTypeCount)
    {
        var integration = companion.GetTypes().Single(t => t.GetMethod("OnMethodBegin") != null);
        var typeArguments = new Type[argumentTypeCount + 1];
        for (var i = 0; i < typeArguments.Length; i++)
        {
            typeArguments[i] = typeof(object);
        }

        var begin = integration.GetMethod("OnMethodBegin").MakeGenericMethod(typeArguments);
        var arguments = new object[argumentTypeCount + 1];
        for (var i = 0; i < arguments.Length; i++)
        {
            arguments[i] = new object();
        }

        begin.Invoke(null, arguments);

        var callTarget = begin.ReturnType.Assembly.GetType(CallTargetTypeName, true);
        var calls = (IList)callTarget.GetField("Calls").GetValue(null);
        var call = (object[])calls[calls.Count - 1];
        Assert.That(call[1], Is.SameAs(integration));
        return (int)call[2];
    }

    private Domain NewDomain(IDistroAttributeBatches coordinator)
    {
        var domain = new Domain();
        _domains.Add(domain);
        domain.StandIn = domain.Loader.Load(_standIn.Value);

        var host = Mock.Create<IDistroCompanionHost>();
        Mock.Arrange(() => host.OpenImage(Arg.IsAny<Assembly>()))
            .Returns((Assembly assembly) => domain.Images.TryGetValue(assembly, out var image) ? new MemoryStream(image) : null);
        Mock.Arrange(() => host.Load(Arg.IsAny<byte[]>())).Returns((byte[] image) =>
        {
            var companion = domain.Loader.Load(image);
            domain.Companions.Add(companion);
            return companion;
        });
        Mock.Arrange(() => host.FindLoaded(Arg.AnyString))
            .Returns((string hash) => domain.Findable.FirstOrDefault(a => DistroAttributeNames.IdentityHash(a.GetName()) == hash));
        string ignored;
        Mock.Arrange(() => host.Register(Arg.IsAny<IReadOnlyList<DistroCallTargetDefinition>>(), Arg.AnyString, out ignored))
            .Returns(new RegisterHandler((IReadOnlyList<DistroCallTargetDefinition> definitions, string registrationName, out string failure) =>
            {
                domain.Registrations.Add((definitions.ToArray(), registrationName));
                failure = null;
                return true;
            }));
        domain.Host = host;

        domain.Directory = new DistroSiteDirectory(null, domain.Sites);
        var local = new DistroLocalAttributeBatches();

        // The one shared cache the attribute and XML instrumenters of this domain both use.
        domain.Cache = new DistroCompanionCache(
            host,
            domain.Sites,
            domain.Directory,
            new DistroCallTargetReference(domain.StandIn.FullName, CallTargetTypeName),
            domain.StandIn.FullName,
            null);

        domain.Attribute = new DistroAttributeInstrumenter(host, coordinator, local, domain.Cache, domain.Directory, null, strongNamedTargetsNeedSigner: false);

        var gate = new DistroXmlPrecedenceGate(null, domain.Directory, new FakeOtelOwnership());
        domain.Xml = new DistroXmlRuntimeInstrumenter(host, coordinator, local, domain.Cache, domain.Directory, gate, () => domain.ClearCount++);
        return domain;
    }

    private sealed class FakeOtelOwnership : IDistroOtelOwnership
    {
        public bool IsOwnedByActiveBuiltInIntegration(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, out string ownerId)
        {
            ownerId = null;
            return false;
        }
    }

    private sealed class Domain : IDisposable
    {
        public DistroCompanionTestLoader Loader { get; } = new DistroCompanionTestLoader();

        public Dictionary<Assembly, byte[]> Images { get; } = new Dictionary<Assembly, byte[]>();

        public List<Assembly> Findable { get; } = new List<Assembly>();

        public List<Assembly> Companions { get; } = new List<Assembly>();

        public List<(DistroCallTargetDefinition[] Definitions, string Name)> Registrations { get; } = new List<(DistroCallTargetDefinition[], string)>();

        public DistroRuntimeSites Sites { get; } = new DistroRuntimeSites();

        public int ClearCount { get; set; }

        public Assembly StandIn { get; set; }

        public IDistroCompanionHost Host { get; set; }

        public DistroSiteDirectory Directory { get; set; }

        public DistroCompanionCache Cache { get; set; }

        public DistroAttributeInstrumenter Attribute { get; set; }

        public DistroXmlRuntimeInstrumenter Xml { get; set; }

        public Assembly LoadTarget(string source, string simpleName)
        {
            var image = DistroAttributeFixtureCompiler.Compile(source, simpleName);
            var assembly = Loader.Load(image);
            Images[assembly] = image;
            Findable.Add(assembly);
            return assembly;
        }

        public void Dispose() => Loader.Dispose();
    }
}
