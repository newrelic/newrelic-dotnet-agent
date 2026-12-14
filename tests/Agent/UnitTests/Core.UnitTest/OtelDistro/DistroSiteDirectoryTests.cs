// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NUnit.Framework;
using static NewRelic.Agent.Core.OtelDistro.InstrumentationDefinitionsTableTestData;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroSiteDirectoryTests
{
    private static DistroInstrumentationSite NewSite(string method) =>
        new DistroInstrumentationSite("Factory", null, 0u, "Asm", "NS.Type", method, "sig", 1ul);

    private static DistroInstrumentationSites ReadBuildTime()
    {
        var table = Build(
            new Row { Method = "On" },
            new Row { Method = "Off", DefaultOff = true },
            new Row { Method = "Log", LogForwarding = true });
        var ok = InstrumentationDefinitionsTable.TryRead(table, out _, out var sites, out _, out var failureReason);
        Assert.That(ok, Is.True, failureReason);
        return sites;
    }

    [Test]
    public void Directory_BuildTimeRangeUnchanged()
    {
        var buildTime = ReadBuildTime();
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("R0"), true);
        var directory = new DistroSiteDirectory(buildTime, runtime);

        Assert.Multiple(() =>
        {
            for (var i = 0; i < buildTime.Count; i++)
            {
                Assert.That(directory.TryGet(i, out var viaDirectory), Is.True);
                Assert.That(buildTime.TryGet(i, out var direct), Is.True);
                Assert.That(viaDirectory, Is.SameAs(direct));
                Assert.That(directory.IsOn(i), Is.EqualTo(buildTime.IsOn(i)));
                Assert.That(directory.IsLogForwarding(i), Is.EqualTo(buildTime.IsLogForwarding(i)));
            }

            Assert.That(directory.IsOn(0), Is.True);
            Assert.That(directory.IsOn(1), Is.False);
            Assert.That(directory.IsLogForwarding(2), Is.True);
        });
    }

    [Test]
    public void Directory_BuildTimeSetOn_IsSeenThroughDirectory()
    {
        var buildTime = ReadBuildTime();
        var directory = new DistroSiteDirectory(buildTime, new DistroRuntimeSites());

        buildTime.SetOn(new[] { false, true, false });

        Assert.Multiple(() =>
        {
            Assert.That(directory.IsOn(0), Is.False);
            Assert.That(directory.IsOn(1), Is.True);
        });
    }

    [Test]
    public void Directory_RuntimeRangeOffsetByBuildCount()
    {
        var buildTime = ReadBuildTime();
        var runtime = new DistroRuntimeSites();
        var directory = new DistroSiteDirectory(buildTime, runtime);
        var r0 = runtime.Append(NewSite("R0"), true);
        var r1 = runtime.Append(NewSite("R1"), false);

        var g0 = directory.ToGlobalIndex(r0);
        var g1 = directory.ToGlobalIndex(r1);

        Assert.Multiple(() =>
        {
            Assert.That(g0, Is.EqualTo(buildTime.Count));
            Assert.That(g1, Is.EqualTo(buildTime.Count + 1));
            Assert.That(directory.TryGet(g0, out var s0), Is.True);
            Assert.That(s0.MethodName, Is.EqualTo("R0"));
            Assert.That(directory.TryGet(g1, out var s1), Is.True);
            Assert.That(s1.MethodName, Is.EqualTo("R1"));
            Assert.That(directory.IsOn(g0), Is.True);
            Assert.That(directory.IsOn(g1), Is.False);
            Assert.That(directory.TryGet(g1 + 1, out var beyond), Is.False);
            Assert.That(beyond, Is.Null);
            Assert.That(directory.IsOn(g1 + 1), Is.False);
        });
    }

    [Test]
    public void Directory_NullBuildTime_RuntimeStartsAtZero()
    {
        var runtime = new DistroRuntimeSites();
        var directory = new DistroSiteDirectory(null, runtime);
        var r0 = runtime.Append(NewSite("R0"), true);

        var g0 = directory.ToGlobalIndex(r0);

        Assert.Multiple(() =>
        {
            Assert.That(g0, Is.EqualTo(0));
            Assert.That(directory.TryGet(0, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("R0"));
            Assert.That(directory.IsOn(0), Is.True);
            Assert.That(directory.IsLogForwarding(0), Is.False);
            Assert.That(directory.TryGet(1, out _), Is.False);
        });
    }

    [Test]
    public void Directory_IsLogForwarding_RuntimeRange_False()
    {
        var runtime = new DistroRuntimeSites();
        var directory = new DistroSiteDirectory(ReadBuildTime(), runtime);
        // Even a run-time site that carries the log-forwarding flag is never treated as log-forwarding.
        var logLike = new DistroInstrumentationSite("Factory", null, 0u, "Asm", "NS.Type", "Log", "sig", 1ul, 0ul, -1, false, true);
        var global = directory.ToGlobalIndex(runtime.Append(logLike, true));

        Assert.That(directory.IsLogForwarding(global), Is.False);
    }

    [Test]
    public void Directory_IsOn_RuntimeOffSite_False()
    {
        var runtime = new DistroRuntimeSites();
        var directory = new DistroSiteDirectory(ReadBuildTime(), runtime);
        var global = directory.ToGlobalIndex(runtime.Append(NewSite("Off"), false));

        Assert.That(directory.IsOn(global), Is.False);
    }

    [TestCase(-1)]
    [TestCase(int.MinValue)]
    public void Directory_NegativeIndex_NotFoundAndOff(int index)
    {
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("R0"), true);
        var directory = new DistroSiteDirectory(ReadBuildTime(), runtime);

        Assert.Multiple(() =>
        {
            Assert.That(directory.TryGet(index, out var site), Is.False);
            Assert.That(site, Is.Null);
            Assert.That(directory.IsOn(index), Is.False);
            Assert.That(directory.IsLogForwarding(index), Is.False);
        });
    }

    [Test]
    public void Directory_NullRuntime_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new DistroSiteDirectory(null, null));
    }

    [Test]
    public void Directory_Replace_RuntimeRange_Mutates()
    {
        var buildTime = ReadBuildTime();
        var runtime = new DistroRuntimeSites();
        var directory = new DistroSiteDirectory(buildTime, runtime);
        var global = directory.ToGlobalIndex(runtime.Append(NewSite("Before"), true));

        var replaced = directory.Replace(global, NewSite("After"), false);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.True);
            Assert.That(directory.TryGet(global, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("After"));
            Assert.That(directory.IsOn(global), Is.False);
        });
    }

    [Test]
    public void Directory_SetOn_RuntimeRange_Mutates()
    {
        var buildTime = ReadBuildTime();
        var runtime = new DistroRuntimeSites();
        var directory = new DistroSiteDirectory(buildTime, runtime);
        var global = directory.ToGlobalIndex(runtime.Append(NewSite("R0"), true));

        var off = directory.SetOn(global, false);

        Assert.Multiple(() =>
        {
            Assert.That(off, Is.True);
            Assert.That(directory.IsOn(global), Is.False);
            Assert.That(directory.TryGet(global, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("R0"), "the site reference is untouched by a toggle");
        });
    }

    [Test]
    public void Directory_Replace_BuildTimeIndex_False()
    {
        var buildTime = ReadBuildTime();
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("R0"), true);
        var directory = new DistroSiteDirectory(buildTime, runtime);

        var replaced = directory.Replace(0, NewSite("X"), false);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.False);
            // The compiled build-time site is never mutated.
            Assert.That(directory.TryGet(0, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("On"));
            Assert.That(directory.IsOn(0), Is.True);
        });
    }

    [Test]
    public void Directory_SetOn_BuildTimeIndex_False()
    {
        var buildTime = ReadBuildTime();
        var directory = new DistroSiteDirectory(buildTime, new DistroRuntimeSites());

        var set = directory.SetOn(0, false);

        Assert.Multiple(() =>
        {
            Assert.That(set, Is.False);
            Assert.That(directory.IsOn(0), Is.True, "the compiled build-time state is never mutated");
        });
    }
}
