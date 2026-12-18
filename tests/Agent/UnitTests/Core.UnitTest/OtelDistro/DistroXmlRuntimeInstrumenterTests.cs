// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NewRelic.Agent.Extensions.Logging;
using NUnit.Framework;
using Telerik.JustMock;
using static NewRelic.Agent.Core.OtelDistro.InstrumentationDefinitionsTableTestData;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The run-time XML instrumenter diffs the desired set of customer run-time points against what is applied and performs
/// add / remove / edit / re-add, reusing the attribute companion + coordinator path. It is driven with real fixture assemblies
/// (Roslyn), the real resolver, precedence gate, run-time sites, directory and batch registry; only the plugin's host is
/// mocked and the wrapper-cache clear is a recording delegate.
/// </summary>
[TestFixture]
public class DistroXmlRuntimeInstrumenterTests
{
    private const string CallTargetTypeName = "TestDoubles.DistroCompanionTestCallTarget";
    private const string CustomerFactory = "NewRelic.Agent.Core.Tracer.Factories.CustomTracerFactory";
    private const string OtherFactory = "NewRelic.Agent.Core.Tracer.Factories.OtherTracerFactory";

    // A plain customer assembly: no attributes, the XML points target these methods by name.
    private const string Catalog = @"
namespace Shop
{
    public class Catalog
    {
        public void Browse() { }
        public int Find(string query, int max) => max;
        public void Do() { }
        public void Do(int id) { }
        public void Generic<T>(T value) { }
        public void Many(int a1, int a2, int a3, int a4, int a5, int a6, int a7, int a8, int a9) { }
    }
}";

    private const ulong BrowseKey = 100;
    private const ulong FindKey = 200;
    private const ulong DoKey = 300;

    // A plain customer assembly with many distinct parameterless methods, for the per-assembly coalescing tests.
    private static string BulkSource(int methodCount)
    {
        var body = new System.Text.StringBuilder();
        for (var i = 0; i < methodCount; i++)
        {
            body.Append("        public void M").Append(i).Append("() { }\n");
        }

        return "namespace Shop\n{\n    public class Bulk\n    {\n" + body + "    }\n}";
    }

    private DistroXmlRuntimePoint[] BulkPoints(string simpleName, int methodCount)
    {
        var points = new DistroXmlRuntimePoint[methodCount];
        for (var i = 0; i < methodCount; i++)
        {
            points[i] = Point(simpleName, "Shop.Bulk", "M" + i, new string[0], (ulong)(1000 + i), (ulong)(1 + i));
        }

        return points;
    }

    private static readonly Lazy<byte[]> _standIn = new Lazy<byte[]>(() => DistroCompanionStandIn.Compile("XmlRuntimeStandIn", strongNamed: false));

    private readonly List<Harness> _harnesses = new List<Harness>();
    private DistroRecordingLogger _logger;

    private delegate bool RegisterHandler(IReadOnlyList<DistroCallTargetDefinition> definitions, string integrationAssemblyFullName, out string failure);

    [SetUp]
    public void SetUp()
    {
        DistroXmlRuntimeDiagnostics.ResetForTesting();
        DistroConfigMetrics.ResetForTesting();
        _logger = new DistroRecordingLogger();
        Log.Initialize(_logger);
        DistroXmlRuntimeDiagnostics.SetLoggerReady(true);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var harness in _harnesses)
        {
            harness.Dispose();
        }

        _harnesses.Clear();
        Log.Initialize(new NoOpLogger());
        DistroXmlRuntimeDiagnostics.ResetForTesting();
        DistroConfigMetrics.ResetForTesting();
    }

    // ---- add ----

    [Test]
    public void ApplyDesired_NewPointLoadedAssembly_BuildsRegistersAppendsOn()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(1));
            Assert.That(result.Removed, Is.EqualTo(0));
            Assert.That(harness.Sites.Count, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.True);
            Assert.That(harness.Companions, Has.Count.EqualTo(1));
            Assert.That(harness.Registrations, Has.Count.EqualTo(1));
            Assert.That(harness.Registrations[0].Definitions.Single().TargetMethod, Is.EqualTo("Browse"));
            Assert.That(harness.Registrations[0].Name, Is.EqualTo(harness.Companions[0].FullName));
            Assert.That(harness.ClearCount, Is.EqualTo(1));
        });

        harness.Sites.TryGet(0, out var site);
        Assert.Multiple(() =>
        {
            Assert.That(site.TracerFactoryName, Is.EqualTo(CustomerFactory));
            Assert.That(site.TypeName, Is.EqualTo("Shop.Catalog"));
            Assert.That(site.MethodName, Is.EqualTo("Browse"));
            Assert.That(site.ArgumentSignature, Is.EqualTo(string.Empty));
            Assert.That(site.PointKey, Is.EqualTo(1UL));
        });

        var info = _logger.Messages(Level.Info).Single();
        Assert.That(info, Is.EqualTo("OTel distro mode: custom instrumentation applied: 1 added, 0 removed, 0 edited, 0 suppressed by precedence, 0 unsupported."));
        Assert.That(_logger.Messages(Level.Warn), Is.Empty);
    }

    [Test]
    public void ApplyDesired_OverloadWide_ExpandsToEveryOverload()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Do", null, DoKey, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(1));
            Assert.That(harness.Sites.Count, Is.EqualTo(2), "Do() and Do(int) both resolved under one point");
            Assert.That(harness.Companions, Has.Count.EqualTo(1));
            Assert.That(harness.Registrations.Single().Definitions.Select(d => d.TargetSignatureTypes.Length), Is.EquivalentTo(new[] { 1, 2 }));
            Assert.That(harness.Sites.IsOn(0) && harness.Sites.IsOn(1), Is.True);
        });

        // Removing the single overload-wide point turns both sites off together.
        var removed = harness.Instrumenter.ApplyDesired(Array.Empty<DistroXmlRuntimePoint>());
        Assert.Multiple(() =>
        {
            Assert.That(removed.Removed, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0) || harness.Sites.IsOn(1), Is.False);
        });
    }

    // ---- per-assembly coalescing (one companion + one registration per pass) ----

    [Test]
    public void ApplyDesired_ManyPointsOneAssembly_OneCompanionOneRegistration()
    {
        const int count = 50;
        var harness = NewHarness();
        var assembly = harness.LoadTarget(BulkSource(count));
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(BulkPoints(simpleName, count));

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(count));
            Assert.That(harness.Companions, Has.Count.EqualTo(1), "all the pass's points share one companion");
            Assert.That(harness.Registrations, Has.Count.EqualTo(1), "the whole assembly registers natively once");
            Assert.That(harness.Registrations[0].Definitions, Has.Length.EqualTo(count), "one batch holds every method");
            Assert.That(harness.Sites.Count, Is.EqualTo(count));
            Assert.That(harness.ClearCount, Is.EqualTo(1), "one wrapper-cache clear for the whole pass");
        });

        for (var i = 0; i < count; i++)
        {
            Assert.That(harness.Sites.IsOn(i), Is.True);
        }
    }

    [Test]
    public void OnAssemblyLoaded_ManyPendingPoints_OneRegistration()
    {
        const int count = 40;
        var harness = NewHarness();
        var simpleName = "Shop.Bulk_" + Guid.NewGuid().ToString("N");

        var pending = harness.Instrumenter.ApplyDesired(BulkPoints(simpleName, count));
        Assert.Multiple(() =>
        {
            Assert.That(pending.Pending, Is.EqualTo(count));
            Assert.That(pending.Added, Is.EqualTo(0));
            Assert.That(harness.Registrations, Is.Empty);
        });

        var assembly = harness.LoadTarget(BulkSource(count), simpleName);
        harness.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Companions, Has.Count.EqualTo(1), "the pending points resolve on load into one companion");
            Assert.That(harness.Registrations, Has.Count.EqualTo(1), "one native registration for the whole batch");
            Assert.That(harness.Registrations[0].Definitions, Has.Length.EqualTo(count));
            Assert.That(harness.Sites.Count, Is.EqualTo(count));
            Assert.That(harness.ClearCount, Is.EqualTo(1), "the load clears the wrapper caches once");
        });
    }

    [Test]
    public void Batch_RegistrationFails_AllPointsPendingNoSiteOn_RetrySucceeds()
    {
        const int count = 3;
        var harness = NewHarness();
        var assembly = harness.LoadTarget(BulkSource(count));
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;
        harness.RegisterResult = false;
        harness.RegisterFailure = "native said no";

        var failed = harness.Instrumenter.ApplyDesired(BulkPoints(simpleName, count));

        Assert.Multiple(() =>
        {
            Assert.That(failed.Added, Is.EqualTo(0));
            Assert.That(failed.Pending, Is.EqualTo(count), "a failed batch registration leaves every point retryable");
            Assert.That(harness.Sites.Count, Is.EqualTo(count), "the companion's scaffold sites are appended once");
            Assert.That(harness.ClearCount, Is.EqualTo(0), "nothing turned on, so no wrapper-cache clear");
        });
        for (var i = 0; i < count; i++)
        {
            Assert.That(harness.Sites.IsOn(i), Is.False, "no half-on site when the batch registration failed");
        }

        harness.RegisterResult = true;
        var retried = harness.Instrumenter.ApplyDesired(BulkPoints(simpleName, count));

        Assert.Multiple(() =>
        {
            Assert.That(retried.Added, Is.EqualTo(count));
            Assert.That(harness.Companions, Has.Count.EqualTo(1), "the companion is built once; registration is retried");
        });
        for (var i = 0; i < count; i++)
        {
            Assert.That(harness.Sites.IsOn(i), Is.True);
        }
    }

    [Test]
    public void Batch_SuppressedPointExcludedFromBatch()
    {
        const int count = 3;
        var simpleName = "Shop.BulkOwned_" + Guid.NewGuid().ToString("N");
        var harness = NewHarness(buildTime: OwningBuildTime(simpleName, "Shop.Bulk", "M0", on: true));
        var assembly = harness.LoadTarget(BulkSource(count), simpleName);
        harness.Instrumenter.OnAssemblyLoaded(assembly);

        var result = harness.Instrumenter.ApplyDesired(BulkPoints(simpleName, count));

        Assert.Multiple(() =>
        {
            Assert.That(result.Suppressed, Is.EqualTo(1), "M0 is owned by the shipped site");
            Assert.That(result.Added, Is.EqualTo(count - 1));
            Assert.That(harness.Registrations, Has.Count.EqualTo(1), "the eligible points still register in one batch");
            Assert.That(harness.Registrations[0].Definitions, Has.Length.EqualTo(count - 1), "the suppressed point is not in the batch");
            Assert.That(harness.Registrations[0].Definitions.Select(d => d.TargetMethod), Is.EquivalentTo(new[] { "M1", "M2" }));
            Assert.That(harness.Sites.Count, Is.EqualTo(count - 1));
        });
    }

    [Test]
    public void LaterPassSameAssembly_NewBatch()
    {
        const int count = 4;
        var harness = NewHarness();
        var assembly = harness.LoadTarget(BulkSource(count));
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;
        var all = BulkPoints(simpleName, count);

        var first = harness.Instrumenter.ApplyDesired(new[] { all[0], all[1] });
        Assume.That(first.Added, Is.EqualTo(2));

        var second = harness.Instrumenter.ApplyDesired(all);

        Assert.Multiple(() =>
        {
            Assert.That(second.Added, Is.EqualTo(2), "only the two new points are added this pass");
            Assert.That(harness.Companions, Has.Count.EqualTo(2), "the later points get their own batch and companion");
            Assert.That(harness.Registrations, Has.Count.EqualTo(2), "one registration per pass, not per point");
            Assert.That(harness.Registrations[1].Definitions.Select(d => d.TargetMethod), Is.EquivalentTo(new[] { "M2", "M3" }));
            Assert.That(harness.Sites.Count, Is.EqualTo(count));
        });
        for (var i = 0; i < count; i++)
        {
            Assert.That(harness.Sites.IsOn(i), Is.True);
        }
    }

    [Test]
    public void ApplyDesired_TwoPointKeysSameMethod_CoalescedToOneSite()
    {
        // Two desired points whose method-key hashes differ (so the diff keeps both) but which resolve to the same
        // concrete method: the method is placed in the batch once, and both points bind that one site.
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;
        var one = Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1);
        var two = Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey + 1, 2);

        var result = harness.Instrumenter.ApplyDesired(new[] { one, two });

        Assert.Multiple(() =>
        {
            Assert.That(harness.Sites.Count, Is.EqualTo(1), "the shared method is batched once");
            Assert.That(harness.Companions, Has.Count.EqualTo(1));
            Assert.That(harness.Registrations, Has.Count.EqualTo(1));
            Assert.That(harness.Registrations[0].Definitions, Has.Length.EqualTo(1));
            Assert.That(result.Added, Is.GreaterThanOrEqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.True);
        });
    }

    // ---- pending / lazy by assembly ----

    [Test]
    public void OnAssemblyLoaded_PendingPoint_ResolvedOnLoad()
    {
        var harness = NewHarness();
        var simpleName = "Shop.Pending_" + Guid.NewGuid().ToString("N");

        var pendingResult = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(pendingResult.Pending, Is.EqualTo(1));
            Assert.That(pendingResult.Added, Is.EqualTo(0));
            Assert.That(harness.Sites.Count, Is.EqualTo(0));
            Assert.That(harness.Registrations, Is.Empty);
        });
        Mock.Assert(() => harness.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());

        var assembly = harness.LoadTarget(Catalog, simpleName);
        harness.Instrumenter.OnAssemblyLoaded(assembly);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Sites.Count, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.True);
            Assert.That(harness.Registrations, Has.Count.EqualTo(1));
            Assert.That(harness.ClearCount, Is.EqualTo(1), "the load that applied a point clears the wrapper caches once");
        });
    }

    [Test]
    public void ApplyDesired_UnloadedAssembly_NoCompanionNoRegister()
    {
        var harness = NewHarness();

        var result = harness.Instrumenter.ApplyDesired(new[] { Point("Never.Loaded", "Never.Type", "Run", new string[0], 1, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Pending, Is.EqualTo(1));
            Assert.That(result.Added, Is.EqualTo(0));
            Assert.That(harness.Sites.Count, Is.EqualTo(0));
            Assert.That(harness.Registrations, Is.Empty);
            Assert.That(harness.ClearCount, Is.EqualTo(0));
            Assert.That(_logger.Messages(Level.Info), Is.Empty, "a no-change pass does not log");
        });
        Mock.Assert(() => harness.Host.OpenImage(Arg.IsAny<Assembly>()), Occurs.Never());
        Mock.Assert(() => harness.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());

        // A later desired set without the point drops it from the pending tracking at no cost.
        var dropped = harness.Instrumenter.ApplyDesired(Array.Empty<DistroXmlRuntimePoint>());
        Assert.That(dropped.Pending, Is.EqualTo(0));
    }

    [Test]
    public void OnAssemblyLoaded_UnrelatedAssembly_ZeroCost()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);

        harness.Instrumenter.OnAssemblyLoaded(assembly);
        harness.Instrumenter.OnAssemblyLoaded(assembly); // a second load of the same assembly is recorded idempotently

        Assert.Multiple(() =>
        {
            Assert.That(harness.Sites.Count, Is.EqualTo(0));
            Assert.That(harness.ClearCount, Is.EqualTo(0));
            Assert.That(_logger.Messages(Level.Info), Is.Empty);
        });
        Mock.Assert(() => harness.Host.OpenImage(Arg.IsAny<Assembly>()), Occurs.Never());
    }

    // ---- edit ----

    [Test]
    public void Diff_SameMethodKeyDifferentPointKey_IsEditNotRemoveAdd()
    {
        var harness = NewHarness();
        var simpleName = ApplyBrowse(harness, out _);

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 2, tracerFactory: OtherFactory, metricName: "Custom/Browse") });

        Assert.Multiple(() =>
        {
            Assert.That(result.Edited, Is.EqualTo(1));
            Assert.That(result.Added, Is.EqualTo(0));
            Assert.That(result.Removed, Is.EqualTo(0));
            Assert.That(harness.Sites.Count, Is.EqualTo(1));
            Assert.That(harness.Companions, Has.Count.EqualTo(1), "an edit does not build a new companion");
        });

        harness.Sites.TryGet(0, out var site);
        Assert.Multiple(() =>
        {
            Assert.That(site.TracerFactoryName, Is.EqualTo(OtherFactory));
            Assert.That(site.MetricName, Is.EqualTo("Custom/Browse"));
            Assert.That(site.PointKey, Is.EqualTo(2UL));
            Assert.That(site.MethodName, Is.EqualTo("Browse"), "the method identity is unchanged");
            Assert.That(harness.Sites.IsOn(0), Is.True);
        });
    }

    [Test]
    public void Diff_EditDoesNotReRegister()
    {
        var harness = NewHarness();
        var simpleName = ApplyBrowse(harness, out _);

        harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 2, tracerFactory: OtherFactory) });

        string ignored;
        Mock.Assert(() => harness.Host.Register(Arg.IsAny<IReadOnlyList<DistroCallTargetDefinition>>(), Arg.AnyString, out ignored), Occurs.Once());
        Assert.That(harness.Registrations, Has.Count.EqualTo(1));
    }

    [Test]
    public void ApplyDiff_Edit_InvokesClearWrapperCachesOnce()
    {
        var harness = NewHarness();
        var simpleName = ApplyBrowse(harness, out _);
        var before = harness.ClearCount;

        harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 2, tracerFactory: OtherFactory) });

        Assert.That(harness.ClearCount - before, Is.EqualTo(1));
    }

    // ---- remove / re-add ----

    [Test]
    public void Diff_Remove_SetsSiteOff()
    {
        var harness = NewHarness();
        ApplyBrowse(harness, out _);

        var result = harness.Instrumenter.ApplyDesired(Array.Empty<DistroXmlRuntimePoint>());

        Assert.Multiple(() =>
        {
            Assert.That(result.Removed, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.False);
            Assert.That(harness.Sites.TryGet(0, out _), Is.True, "the site record and native rewrite stay");
            Assert.That(harness.Registrations, Has.Count.EqualTo(1), "remove is a managed gate only");
        });
    }

    [Test]
    public void ApplyDiff_Toggle_InvokesClearWrapperCachesOnce()
    {
        var harness = NewHarness();
        ApplyBrowse(harness, out _);
        var before = harness.ClearCount;

        harness.Instrumenter.ApplyDesired(Array.Empty<DistroXmlRuntimePoint>());

        Assert.That(harness.ClearCount - before, Is.EqualTo(1));
    }

    [Test]
    public void Diff_ReAdd_TurnsBackOn()
    {
        var harness = NewHarness();
        var simpleName = ApplyBrowse(harness, out _);
        harness.Instrumenter.ApplyDesired(Array.Empty<DistroXmlRuntimePoint>());
        Assume.That(harness.Sites.IsOn(0), Is.False);

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.True);
            Assert.That(harness.Companions, Has.Count.EqualTo(1), "re-add reuses the companion and native rewrite");
            Assert.That(harness.Registrations, Has.Count.EqualTo(1));
        });
    }

    // ---- precedence ----

    [Test]
    public void ApplyDesired_PrecedenceSuppressed_NotRegistered_WarnsOwner()
    {
        var simpleName = "Shop.Suppressed_" + Guid.NewGuid().ToString("N");
        var harness = NewHarness(buildTime: OwningBuildTime(simpleName, "Shop.Catalog", "Browse", on: true));
        var assembly = harness.LoadTarget(Catalog, simpleName);
        harness.Instrumenter.OnAssemblyLoaded(assembly);

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Suppressed, Is.EqualTo(1));
            Assert.That(result.Added, Is.EqualTo(0));
            Assert.That(result.Pending, Is.EqualTo(1), "a suppressed point stays pending for re-check");
            Assert.That(harness.Sites.Count, Is.EqualTo(0));
            Assert.That(harness.Registrations, Is.Empty);
            Assert.That(_logger.Messages(Level.Warn).Single(), Is.EqualTo("OTel distro mode: custom instrumentation point Shop.Catalog.Browse() [" + CustomerFactory + "] not applied: owned by NR ShippedFactory."));
        });
        Mock.Assert(() => harness.Host.Load(Arg.IsAny<byte[]>()), Occurs.Never());
    }

    [Test]
    public void Diff_OwnerTurnedOffLater_CustomerPointBecomesEligible()
    {
        var simpleName = "Shop.OwnerOff_" + Guid.NewGuid().ToString("N");
        var buildTime = OwningBuildTime(simpleName, "Shop.Catalog", "Browse", on: true);
        var harness = NewHarness(buildTime: buildTime);
        var assembly = harness.LoadTarget(Catalog, simpleName);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var point = Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1);

        var suppressed = harness.Instrumenter.ApplyDesired(new[] { point });
        Assume.That(suppressed.Suppressed, Is.EqualTo(1));

        // The shipped owner is disabled live; the customer point now wins.
        buildTime.SetOn(new[] { false });
        var applied = harness.Instrumenter.ApplyDesired(new[] { point });

        Assert.Multiple(() =>
        {
            Assert.That(applied.Added, Is.EqualTo(1));
            Assert.That(applied.Suppressed, Is.EqualTo(0));
            Assert.That(harness.Sites.Count, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.True);
            Assert.That(harness.Registrations, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void ApplyDesired_TwoCustomerPointsSameMethod_ParamsNamedWins_TieLowestPointKey()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        // Same method key: one names parameters (higher point key), one overload-wide. Parameters-named wins.
        var paramsNamed = Point(simpleName, "Shop.Catalog", "Find", new[] { "System.String", "System.Int32" }, FindKey, 9, tracerFactory: CustomerFactory);
        var overloadWide = Point(simpleName, "Shop.Catalog", "Find", null, FindKey, 2, tracerFactory: OtherFactory);

        var result = harness.Instrumenter.ApplyDesired(new[] { overloadWide, paramsNamed });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(1));
            Assert.That(harness.Sites.Count, Is.EqualTo(1));
            Assert.That(_logger.Messages(Level.Warn), Has.Some.StartsWith("OTel distro mode: custom instrumentation points collide on Shop.Catalog.Find"));
        });
        harness.Sites.TryGet(0, out var site);
        Assert.That(site.TracerFactoryName, Is.EqualTo(CustomerFactory), "the parameters-named point won");
        Assert.That(site.PointKey, Is.EqualTo(9UL));
    }

    [Test]
    public void ApplyDesired_TwoCustomerPointsSameMethodBothNamed_LowestPointKeyWins()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var high = Point(simpleName, "Shop.Catalog", "Find", new[] { "System.String", "System.Int32" }, FindKey, 7, tracerFactory: OtherFactory);
        var low = Point(simpleName, "Shop.Catalog", "Find", new[] { "System.String", "System.Int32" }, FindKey, 3, tracerFactory: CustomerFactory);

        harness.Instrumenter.ApplyDesired(new[] { high, low });

        harness.Sites.TryGet(0, out var site);
        Assert.That(harness.Sites.Count, Is.EqualTo(1));
        Assert.That(site.PointKey, Is.EqualTo(3UL), "the lower point key won the tie");
    }

    // ---- unsupported (genuine) ----

    [Test]
    public void ApplyDesired_GenericMethod_UnsupportedWarnNotRegistered()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Generic", null, 400, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Skipped, Is.EqualTo(1));
            Assert.That(result.Added, Is.EqualTo(0));
            Assert.That(harness.Registrations, Is.Empty);
            Assert.That(_logger.Messages(Level.Warn).Single(), Is.EqualTo("OTel distro mode: custom instrumentation point Shop.Catalog.Generic(!!0): generic method."));
        });
    }

    [Test]
    public void ApplyDesired_TooManyParameters_UnsupportedWarn()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[]
        {
            Point(simpleName, "Shop.Catalog", "Many", new[] { "System.Int32", "System.Int32", "System.Int32", "System.Int32", "System.Int32", "System.Int32", "System.Int32", "System.Int32", "System.Int32" }, 500, 1)
        });

        Assert.That(result.Skipped, Is.EqualTo(1));
        Assert.That(_logger.Messages(Level.Warn).Single(), Does.Contain("Shop.Catalog.Many(").And.EndsWith("more than 8 parameters."));
    }

    [Test]
    public void ApplyDesired_NoMatchingMethod_StaysPendingNoWarn()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Missing", new string[0], 600, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(0));
            Assert.That(result.Skipped, Is.EqualTo(0));
            Assert.That(harness.Registrations, Is.Empty);
            Assert.That(_logger.Messages(Level.Warn), Is.Empty);
        });
    }

    // ---- failure handling (never throws, retryable) ----

    [TestCase("OpenImage")]
    [TestCase("Load")]
    [TestCase("Register")]
    public void OnAssemblyLoaded_HostThrows_DoesNotThrow(string member)
    {
        var harness = NewHarness();
        var simpleName = "Shop.Boom_" + Guid.NewGuid().ToString("N");
        harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });
        var boom = new InvalidOperationException("boom");
        switch (member)
        {
            case "OpenImage":
                Mock.Arrange(() => harness.Host.OpenImage(Arg.IsAny<Assembly>())).Throws(boom);
                break;
            case "Load":
                Mock.Arrange(() => harness.Host.Load(Arg.IsAny<byte[]>())).Throws(boom);
                break;
            default:
                string ignored;
                Mock.Arrange(() => harness.Host.Register(Arg.IsAny<IReadOnlyList<DistroCallTargetDefinition>>(), Arg.AnyString, out ignored)).Throws(boom);
                break;
        }

        var assembly = harness.LoadTarget(Catalog, simpleName);
        Assert.DoesNotThrow(() => harness.Instrumenter.OnAssemblyLoaded(assembly));
        Assert.That(_logger.Messages(Level.Warn), Is.Not.Empty);
    }

    [Test]
    public void ApplyDesired_RegistrationFails_PointPendingThenRetrySucceeds()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;
        var point = Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1);
        harness.RegisterResult = false;
        harness.RegisterFailure = "native said no";

        var failed = harness.Instrumenter.ApplyDesired(new[] { point });
        Assert.Multiple(() =>
        {
            Assert.That(failed.Added, Is.EqualTo(0));
            Assert.That(failed.Pending, Is.EqualTo(1), "a failed registration leaves the point retryable");
        });

        harness.RegisterResult = true;
        var retried = harness.Instrumenter.ApplyDesired(new[] { point });

        Assert.Multiple(() =>
        {
            Assert.That(retried.Added, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.True);
            Assert.That(harness.Companions, Has.Count.EqualTo(1), "the companion is built once, registration retried");
        });
    }

    [Test]
    public void ApplyDesired_HostLoadReturnsNull_PointPending()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;
        Mock.Arrange(() => harness.Host.Load(Arg.IsAny<byte[]>())).Returns((Assembly)null);
        var point = Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1);

        harness.Instrumenter.ApplyDesired(new[] { point });
        var retry = harness.Instrumenter.ApplyDesired(new[] { point });

        Assert.Multiple(() =>
        {
            Assert.That(retry.Added, Is.EqualTo(0));
            Assert.That(retry.Pending, Is.EqualTo(1));
            Assert.That(harness.Registrations, Is.Empty);
            Assert.That(harness.Sites.Count, Is.EqualTo(1), "the sites are appended once; the retry reuses them");
        });
    }

    [Test]
    public void ApplyDesired_CompanionWriteFails_PointPending()
    {
        var harness = NewHarness(otelName: "Broken, Version=not-a-version");
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(0));
            Assert.That(result.Pending, Is.EqualTo(1));
            Assert.That(harness.Registrations, Is.Empty);
            Assert.That(_logger.Messages(Level.Warn), Has.Some.Contains("not built:"));
            Assert.That(harness.Companions, Is.Empty);
        });
    }

    [Test]
    public void ApplyDesired_OpenImageReturnsNull_PointPending()
    {
        var harness = NewHarness();
        var simpleName = "Shop.NoImage_" + Guid.NewGuid().ToString("N");
        var assembly = harness.Loader.Load(DistroAttributeFixtureCompiler.Compile(Catalog, simpleName)); // not recorded in Images -> OpenImage returns null
        harness.Instrumenter.OnAssemblyLoaded(assembly);

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.That(result.Added, Is.EqualTo(0));
        Assert.That(result.Pending, Is.EqualTo(1));
    }

    [Test]
    public void ApplyDesired_ReApplyIdentical_NoOp()
    {
        var harness = NewHarness();
        var simpleName = ApplyBrowse(harness, out _);
        var before = harness.ClearCount;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(0));
            Assert.That(result.Removed, Is.EqualTo(0));
            Assert.That(result.Edited, Is.EqualTo(0));
            Assert.That(harness.ClearCount, Is.EqualTo(before), "a no-op pass does not clear the wrapper caches");
        });
    }

    [Test]
    public void Diff_ReAddWithChangedPointKey_SwapsAndTurnsOn()
    {
        var harness = NewHarness();
        var simpleName = ApplyBrowse(harness, out _);
        harness.Instrumenter.ApplyDesired(Array.Empty<DistroXmlRuntimePoint>());

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 3, tracerFactory: OtherFactory, metricName: "Custom/ReAdd") });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.True);
            Assert.That(harness.Registrations, Has.Count.EqualTo(1), "no re-registration");
        });
        harness.Sites.TryGet(0, out var site);
        Assert.That(site.TracerFactoryName, Is.EqualTo(OtherFactory));
        Assert.That(site.PointKey, Is.EqualTo(3UL));
    }

    [Test]
    public void Diff_ReAddSuppressedByOwnerTurnedOnLater_StaysOff()
    {
        // A parameters-named method, so the re-add precedence re-check reads the stored argument signature back.
        var simpleName = "Shop.ReAddOwned_" + Guid.NewGuid().ToString("N");
        var buildTime = OwningFindBuildTime(simpleName, on: false);
        var harness = NewHarness(buildTime: buildTime);
        var assembly = harness.LoadTarget(Catalog, simpleName);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var point = Point(simpleName, "Shop.Catalog", "Find", new[] { "System.String", "System.Int32" }, FindKey, 1);
        Assume.That(harness.Instrumenter.ApplyDesired(new[] { point }).Added, Is.EqualTo(1));
        harness.Instrumenter.ApplyDesired(Array.Empty<DistroXmlRuntimePoint>());

        buildTime.SetOn(new[] { true }); // the shipped owner is now enabled
        var result = harness.Instrumenter.ApplyDesired(new[] { point });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(0));
            Assert.That(result.Suppressed, Is.EqualTo(1));
            Assert.That(harness.Sites.IsOn(0), Is.False);
            Assert.That(_logger.Messages(Level.Warn), Has.Some.Contains("not applied: owned by NR ShippedFactory"));
        });
    }

    // ---- coordinator ----

    [Test]
    public void Coordinator_Succeeds_UsesAssignedBatch()
    {
        var coordinator = new DistroLocalAttributeBatches(); // distinct from the local fallback
        var harness = NewHarness(batches: coordinator);
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.That(result.Added, Is.EqualTo(1));
        Assert.That(harness.Companions.Single().GetName().Name, Does.StartWith("NewRelic.OtelDistro.Attr._"));
    }

    [Test]
    public void Coordinator_AssignThrows_FallsBackToLocal()
    {
        var coordinator = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => coordinator.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>())).Throws(new InvalidOperationException("remoting gone"));
        var harness = NewHarness(batches: coordinator);
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.That(result.Added, Is.EqualTo(1), "customer instrumentation still works on the local registry");
        Assert.That(_logger.Messages(Level.Warn), Has.Some.Contains("batch coordinator unavailable (InvalidOperationException: remoting gone)"));
    }

    [Test]
    public void Coordinator_AssignReturnsEmpty_FallsBackToLocal()
    {
        var coordinator = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => coordinator.Assign(Arg.AnyString, Arg.IsAny<IReadOnlyList<DistroAttributeBatchMethod>>())).Returns(new DistroAttributeBatch[0]);
        var harness = NewHarness(batches: coordinator);
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.That(result.Added, Is.EqualTo(1));
        Assert.That(_logger.Messages(Level.Warn), Has.Some.Contains("coordinator unavailable (it assigned no batches)"));
    }

    // ---- re-entrancy (companion load raises AssemblyLoad on the handling thread) ----

    [Test]
    public void OnAssemblyLoaded_CompanionLoadDuringHandling_DeferredAndHandled()
    {
        var harness = NewHarness();
        var simpleName = "Shop.Reentrant_" + Guid.NewGuid().ToString("N");
        harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });
        var reentered = 0;
        harness.AfterCompanionLoad = companion =>
        {
            reentered++;
            harness.Instrumenter.OnAssemblyLoaded(companion); // deferred by the busy guard
        };
        var assembly = harness.LoadTarget(Catalog, simpleName);

        Assert.DoesNotThrow(() => harness.Instrumenter.OnAssemblyLoaded(assembly));

        Assert.Multiple(() =>
        {
            Assert.That(reentered, Is.EqualTo(1));
            Assert.That(harness.Companions, Has.Count.EqualTo(1));
            Assert.That(harness.Registrations, Has.Count.EqualTo(1));
            Assert.That(harness.Sites.Count, Is.EqualTo(1));
        });
    }

    // ---- wrapper-cache clear never escapes ----

    [Test]
    public void ApplyDesired_ClearWrapperCachesThrows_DoesNotThrow()
    {
        var harness = NewHarness();
        var assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;
        harness.ClearThrows = true;

        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.That(result.Added, Is.EqualTo(0), "the pass aborted before reporting, but nothing threw");
        Assert.That(_logger.Messages(Level.Warn), Has.Some.StartsWith("OTel distro mode: applying custom instrumentation failed:"));
    }

    [Test]
    public void OnAssemblyLoaded_ClearWrapperCachesThrows_DoesNotThrow()
    {
        var harness = NewHarness();
        var simpleName = "Shop.ClearBoom_" + Guid.NewGuid().ToString("N");
        harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });
        harness.ClearThrows = true;
        var assembly = harness.LoadTarget(Catalog, simpleName);

        Assert.DoesNotThrow(() => harness.Instrumenter.OnAssemblyLoaded(assembly));
        Assert.That(_logger.Messages(Level.Warn), Has.Some.StartsWith("OTel distro mode: resolving custom instrumentation on an assembly load failed:"));
    }

    [Test]
    public void ApplyDesired_NullAndNullEntries_DoesNotThrow()
    {
        var harness = NewHarness();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Instrumenter.ApplyDesired(null).Added, Is.EqualTo(0));
            Assert.That(harness.Instrumenter.ApplyDesired(new DistroXmlRuntimePoint[] { null }).Added, Is.EqualTo(0));
        });
    }

    [Test]
    public void OnAssemblyLoaded_NullOrDynamic_Ignored()
    {
        var harness = NewHarness();

        Assert.DoesNotThrow(() =>
        {
            harness.Instrumenter.OnAssemblyLoaded(null);
            harness.Instrumenter.OnAssemblyLoaded(System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Dyn_" + Guid.NewGuid().ToString("N")), System.Reflection.Emit.AssemblyBuilderAccess.Run));
        });
        Mock.Assert(() => harness.Host.OpenImage(Arg.IsAny<Assembly>()), Occurs.Never());
    }

    // ---- Resolve ----

    [TestCase(null)]
    [TestCase("")]
    [TestCase("Shop.Catalog")]
    [TestCase("Shop.Catalog, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null")]
    [TestCase("NewRelic.OtelDistro.Plugin")]
    public void Resolve_ForeignName_Null(string name)
    {
        var harness = NewHarness();

        Assert.That(harness.Instrumenter.Resolve(name), Is.Null);
    }

    [Test]
    public void Resolve_BuiltCompanion_ReturnsItByName()
    {
        var harness = NewHarness();
        ApplyBrowse(harness, out _);
        var companion = harness.Companions.Single();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Instrumenter.Resolve(companion.GetName().Name), Is.SameAs(companion));
            Assert.That(harness.Instrumenter.Resolve(companion.FullName), Is.SameAs(companion));
        });
    }

    [Test]
    public void Resolve_UnknownCompanion_Null()
    {
        var harness = NewHarness();

        Assert.That(harness.Instrumenter.Resolve(DistroAttributeNames.CompanionName("0123456789ABCDEF", 1)), Is.Null);
    }

    // ---- Resolve: cross-AppDomain on-demand build ----

    [Test]
    public void Resolve_CompanionBuiltInOtherDomain_BuildsOnDemandWithSitesOff()
    {
        var shared = new DistroLocalAttributeBatches();
        var a = NewHarness(batches: shared);
        var b = NewHarness(batches: shared);
        var name = "Shop.XDomain_" + Guid.NewGuid().ToString("N");
        var companionName = ApplyBrowseIn(a, name);

        var companionB = b.Instrumenter.Resolve(companionName);

        Assert.Multiple(() =>
        {
            Assert.That(companionB, Is.Not.Null, "the method A registered natively must bind to a companion built here");
            Assert.That(b.Companions, Has.Count.EqualTo(1));
            Assert.That(b.Sites.Count, Is.EqualTo(1));
            Assert.That(b.Sites.IsOn(0), Is.False, "the site is a no-op until this domain's own ApplyDesired turns it on");
            Assert.That(b.Registrations, Is.Empty, "the other domain registered it");
        });
        b.Sites.TryGet(0, out var site);
        Assert.That(site.MethodName, Is.EqualTo("Browse"));
        Assert.That(site.FunctionId, Is.Not.EqualTo(0UL), "the no-op site still carries the method's function id so the rewrite binds");
    }

    [Test]
    public void Resolve_OnDemandThenApplyDesired_TurnsOn()
    {
        var shared = new DistroLocalAttributeBatches();
        var a = NewHarness(batches: shared);
        var b = NewHarness(batches: shared);
        var name = "Shop.XDomainOn_" + Guid.NewGuid().ToString("N");
        var companionName = ApplyBrowseIn(a, name);
        Assume.That(b.Instrumenter.Resolve(companionName), Is.Not.Null);
        Assume.That(b.Sites.IsOn(0), Is.False);

        var assemblyB = b.LoadTarget(Catalog, name);
        b.Instrumenter.OnAssemblyLoaded(assemblyB);
        var result = b.Instrumenter.ApplyDesired(new[] { Point(name, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(1));
            Assert.That(b.Sites.IsOn(0), Is.True, "this domain's watcher turned the pre-built site on");
            Assert.That(b.Sites.Count, Is.EqualTo(1), "the on-demand companion is reused, not re-appended");
            Assert.That(b.Companions, Has.Count.EqualTo(1));
            Assert.That(b.Registrations, Has.Count.EqualTo(1), "this domain registers its own definition");
        });
        b.Sites.TryGet(0, out var site);
        Assert.That(site.TracerFactoryName, Is.EqualTo(CustomerFactory));
    }

    [Test]
    public void Resolve_OnDemandBuildFails_ReturnsNull()
    {
        var shared = new DistroLocalAttributeBatches();
        var a = NewHarness(batches: shared);
        var b = NewHarness(batches: shared);
        var name = "Shop.XDomainFail_" + Guid.NewGuid().ToString("N");
        var companionName = ApplyBrowseIn(a, name);
        Mock.Arrange(() => b.Host.Load(Arg.IsAny<byte[]>())).Returns((Assembly)null);

        Assert.That(() => b.Instrumenter.Resolve(companionName), Throws.Nothing);
        Assert.That(b.Instrumenter.Resolve(companionName), Is.Null);
    }

    [Test]
    public void Resolve_CoordinatorGetThrows_FallsBackReturnsNull()
    {
        var coordinator = Mock.Create<IDistroAttributeBatches>();
        Mock.Arrange(() => coordinator.Get(Arg.AnyString, Arg.AnyInt)).Throws(new InvalidOperationException("remoting gone"));
        var harness = NewHarness(batches: coordinator);

        var companion = harness.Instrumenter.Resolve(DistroAttributeNames.CompanionName("0123456789ABCDEF", 1));

        Assert.That(companion, Is.Null, "the local registry has no such batch after the fallback");
        Assert.That(_logger.Messages(Level.Warn), Has.Some.Contains("batch coordinator unavailable (InvalidOperationException: remoting gone)"));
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
        var gate = new DistroXmlPrecedenceGate(null, directory, new FakeOtelOwnership());
        Action clear = () => { };

        Assert.Multiple(() =>
        {
            Assert.That(() => new DistroXmlRuntimeInstrumenter(null, local, local, sites, directory, callTarget, "O", null, gate, clear), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, null, local, sites, directory, callTarget, "O", null, gate, clear), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, local, null, sites, directory, callTarget, "O", null, gate, clear), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, local, local, null, directory, callTarget, "O", null, gate, clear), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, local, local, sites, null, callTarget, "O", null, gate, clear), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, local, local, sites, directory, null, "O", null, gate, clear), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, local, local, sites, directory, callTarget, null, null, gate, clear), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, local, local, sites, directory, callTarget, "O", null, null, clear), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, local, local, sites, directory, callTarget, "O", null, gate, null), Throws.ArgumentNullException);
            Assert.That(() => new DistroXmlRuntimeInstrumenter(host, local, local, sites, directory, callTarget, "O", null, gate, clear), Throws.Nothing);
        });
    }

    // ---- diagnostics ----

    [Test]
    public void Diagnostics_AppliedLineFormat()
    {
        DistroXmlRuntimeDiagnostics.ReportApplied(3, 1, 2, 4, 5);

        Assert.That(_logger.Messages(Level.Info), Is.EqualTo(new[]
        {
            "OTel distro mode: custom instrumentation applied: 3 added, 1 removed, 2 edited, 4 suppressed by precedence, 5 unsupported.",
        }));
    }

    [Test]
    public void Diagnostics_MetricsCounted()
    {
        var metrics = new List<string>();
        DistroXmlRuntimeDiagnostics.ReportApplied(2, 0, 0, 3, 1);
        DistroConfigMetrics.SetMetricSink(metrics.Add);

        Assert.That(metrics, Is.EqualTo(new[]
        {
            DistroXmlRuntimeDiagnostics.AppliedMetricName, DistroXmlRuntimeDiagnostics.AppliedMetricName,
            DistroXmlRuntimeDiagnostics.SuppressedMetricName, DistroXmlRuntimeDiagnostics.SuppressedMetricName, DistroXmlRuntimeDiagnostics.SuppressedMetricName,
            DistroXmlRuntimeDiagnostics.UnsupportedMetricName,
        }));
        Assert.Multiple(() =>
        {
            Assert.That(DistroXmlRuntimeDiagnostics.AppliedMetricName, Is.EqualTo("Supportability/Dotnet/OtelDistro/CustomXml/Applied"));
            Assert.That(DistroXmlRuntimeDiagnostics.SuppressedMetricName, Is.EqualTo("Supportability/Dotnet/OtelDistro/CustomXml/Suppressed"));
            Assert.That(DistroXmlRuntimeDiagnostics.UnsupportedMetricName, Is.EqualTo("Supportability/Dotnet/OtelDistro/CustomXml/Unsupported"));
        });
    }

    [Test]
    public void Diagnostics_HeldUntilLoggerReady_ThenFlushedInOrder()
    {
        DistroXmlRuntimeDiagnostics.ResetForTesting();
        DistroXmlRuntimeDiagnostics.ReportUnsupported("Shop.Catalog", "Generic", new string[0], "generic method");
        DistroXmlRuntimeDiagnostics.ReportApplied(1, 0, 0, 0, 1);
        Assert.That(_logger.Messages(Level.Info).Concat(_logger.Messages(Level.Warn)), Is.Empty);

        DistroXmlRuntimeDiagnostics.SetLoggerReady(true);

        Assert.Multiple(() =>
        {
            Assert.That(_logger.Messages(Level.Warn).Single(), Is.EqualTo("OTel distro mode: custom instrumentation point Shop.Catalog.Generic(): generic method."));
            Assert.That(_logger.Messages(Level.Info), Has.Length.EqualTo(1));
        });

        DistroXmlRuntimeDiagnostics.SetLoggerReady(false);
        DistroXmlRuntimeDiagnostics.ReportApplied(0, 0, 0, 0, 0);
        Assert.That(_logger.Messages(Level.Info), Has.Length.EqualTo(1), "held again after shutdown");
    }

    [Test]
    public void Diagnostics_HeldLinesAreBounded()
    {
        DistroXmlRuntimeDiagnostics.ResetForTesting();
        for (var i = 0; i < DistroXmlRuntimeDiagnostics.MaxHeldLines + 5; i++)
        {
            DistroXmlRuntimeDiagnostics.ReportUnsupported("Shop.Catalog", "M" + i, new string[0], "generic method");
        }

        DistroXmlRuntimeDiagnostics.SetLoggerReady(true);

        Assert.That(_logger.Messages(Level.Warn), Has.Length.EqualTo(DistroXmlRuntimeDiagnostics.MaxHeldLines + 1));
        Assert.That(_logger.Messages(Level.Warn).Last(), Is.EqualTo("OTel distro mode: 5 custom instrumentation diagnostic lines were dropped before the agent started."));
    }

    [Test]
    public void Diagnostics_LoggerThrows_DoesNotThrow()
    {
        var logger = Mock.Create<ILogger>();
        Mock.Arrange(() => logger.Warn(Arg.AnyString, Arg.IsAny<object[]>())).Throws(new InvalidOperationException("log"));
        Mock.Arrange(() => logger.Info(Arg.AnyString, Arg.IsAny<object[]>())).Throws(new InvalidOperationException("log"));
        Log.Initialize(logger);

        Assert.DoesNotThrow(() =>
        {
            DistroXmlRuntimeDiagnostics.ReportApplied(1, 1, 1, 1, 1);
            DistroXmlRuntimeDiagnostics.ReportApplyFailed("x");
            DistroXmlRuntimeDiagnostics.ReportAssemblyLoadFailed("y");
            DistroXmlRuntimeDiagnostics.SetLoggerReady(false);
            DistroXmlRuntimeDiagnostics.ReportApplied(0, 0, 0, 0, 0);
            DistroXmlRuntimeDiagnostics.SetLoggerReady(true);
        });
    }

    // ---- helpers ----

    private static DistroXmlRuntimePoint Point(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, ulong methodKeyHash, ulong pointKey, string tracerFactory = CustomerFactory, string metricName = null) =>
        new DistroXmlRuntimePoint(
            file: "customer.xml",
            assemblyName: assemblyName,
            typeName: typeName,
            methodName: methodName,
            parameterTypeNames: parameterTypeNames,
            tracerFactoryName: tracerFactory,
            metricName: metricName,
            tracerArguments: 0,
            transactionNamingPriority: 0,
            minVersion: null,
            maxVersion: null,
            methodKeyHash: methodKeyHash,
            pointKey: pointKey,
            logForwarding: false);

    // Applies the Browse point in one domain and returns the companion name the native registration references.
    private string ApplyBrowseIn(Harness harness, string assemblyName)
    {
        var assembly = harness.LoadTarget(Catalog, assemblyName);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        Assume.That(harness.Instrumenter.ApplyDesired(new[] { Point(assemblyName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) }).Added, Is.EqualTo(1));
        return DistroAttributeNames.CompanionName(DistroAttributeNames.IdentityHash(assembly.GetName()), 1);
    }

    private string ApplyBrowse(Harness harness, out Assembly assembly)
    {
        assembly = harness.LoadTarget(Catalog);
        harness.Instrumenter.OnAssemblyLoaded(assembly);
        var simpleName = assembly.GetName().Name;
        var result = harness.Instrumenter.ApplyDesired(new[] { Point(simpleName, "Shop.Catalog", "Browse", new string[0], BrowseKey, 1) });
        Assume.That(result.Added, Is.EqualTo(1));
        return simpleName;
    }

    private static DistroInstrumentationSites OwningBuildTime(string assembly, string type, string method, bool on)
    {
        var table = Build(new Row
        {
            Assembly = assembly,
            Type = type,
            Method = method,
            Signature = new[] { "_" },
            TracerFactory = "ShippedFactory",
            ArgumentSignature = string.Empty,
            DefaultOff = !on,
        });
        Assert.That(InstrumentationDefinitionsTable.TryRead(table, out _, out var sites, out _, out var failureReason), Is.True, failureReason);
        return sites;
    }

    private static DistroInstrumentationSites OwningFindBuildTime(string assembly, bool on)
    {
        var table = Build(new Row
        {
            Assembly = assembly,
            Type = "Shop.Catalog",
            Method = "Find",
            Signature = new[] { "_", "System.String", "System.Int32" },
            TracerFactory = "ShippedFactory",
            ArgumentSignature = "System.String,System.Int32",
            DefaultOff = !on,
        });
        Assert.That(InstrumentationDefinitionsTable.TryRead(table, out _, out var sites, out _, out var failureReason), Is.True, failureReason);
        return sites;
    }

    private Harness NewHarness(DistroInstrumentationSites buildTime = null, IDistroAttributeBatches batches = null, string otelName = null)
    {
        var harness = new Harness();
        _harnesses.Add(harness);
        harness.StandIn = harness.Loader.Load(_standIn.Value);

        var host = Mock.Create<IDistroCompanionHost>();
        Mock.Arrange(() => host.OpenImage(Arg.IsAny<Assembly>()))
            .Returns((Assembly assembly) => harness.Images.TryGetValue(assembly, out var image) ? new MemoryStream(image) : null);
        Mock.Arrange(() => host.Load(Arg.IsAny<byte[]>())).Returns((byte[] image) =>
        {
            var companion = harness.Loader.Load(image);
            harness.Companions.Add(companion);
            harness.AfterCompanionLoad?.Invoke(companion);
            return companion;
        });
        string ignored;
        Mock.Arrange(() => host.Register(Arg.IsAny<IReadOnlyList<DistroCallTargetDefinition>>(), Arg.AnyString, out ignored))
            .Returns(new RegisterHandler((IReadOnlyList<DistroCallTargetDefinition> definitions, string name, out string failure) =>
            {
                harness.Registrations.Add((definitions.ToArray(), name));
                failure = harness.RegisterResult ? null : harness.RegisterFailure;
                return harness.RegisterResult;
            }));
        harness.Host = host;

        harness.Directory = new DistroSiteDirectory(buildTime, harness.Sites);
        var ownership = new FakeOtelOwnership();
        var gate = new DistroXmlPrecedenceGate(buildTime, harness.Directory, ownership);
        var local = new DistroLocalAttributeBatches();
        harness.Instrumenter = new DistroXmlRuntimeInstrumenter(
            host,
            batches ?? local,
            local,
            harness.Sites,
            harness.Directory,
            new DistroCallTargetReference(harness.StandIn.FullName, CallTargetTypeName),
            otelName ?? harness.StandIn.FullName,
            null,
            gate,
            () =>
            {
                harness.ClearCount++;
                if (harness.ClearThrows)
                {
                    throw new InvalidOperationException("clear");
                }
            });
        return harness;
    }

    private sealed class FakeOtelOwnership : IDistroOtelOwnership
    {
        public bool IsOwnedByActiveBuiltInIntegration(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, out string ownerId)
        {
            ownerId = null;
            return false;
        }
    }

    private sealed class Harness : IDisposable
    {
        public DistroCompanionTestLoader Loader { get; } = new DistroCompanionTestLoader();

        public Dictionary<Assembly, byte[]> Images { get; } = new Dictionary<Assembly, byte[]>();

        public List<Assembly> Companions { get; } = new List<Assembly>();

        public List<(DistroCallTargetDefinition[] Definitions, string Name)> Registrations { get; } = new List<(DistroCallTargetDefinition[], string)>();

        public DistroRuntimeSites Sites { get; } = new DistroRuntimeSites();

        public bool RegisterResult { get; set; } = true;

        public string RegisterFailure { get; set; }

        public int ClearCount { get; set; }

        public bool ClearThrows { get; set; }

        public Action<Assembly> AfterCompanionLoad { get; set; }

        public Assembly StandIn { get; set; }

        public IDistroCompanionHost Host { get; set; }

        public DistroSiteDirectory Directory { get; set; }

        public DistroXmlRuntimeInstrumenter Instrumenter { get; set; }

        public Assembly LoadTarget(string source, string simpleName = null)
        {
            var image = DistroAttributeFixtureCompiler.Compile(source, simpleName ?? "Shop_" + Guid.NewGuid().ToString("N"));
            var assembly = Loader.Load(image);
            Images[assembly] = image;
            return assembly;
        }

        public void Dispose() => Loader.Dispose();
    }
}
