// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroRuntimeSitesTests
{
    private static DistroInstrumentationSite NewSite(string method) =>
        new DistroInstrumentationSite("Factory", null, 0u, "Asm", "NS.Type", method, "sig", 1ul);

    [Test]
    public void Append_ReturnsSequentialIndices()
    {
        var runtime = new DistroRuntimeSites();

        var first = runtime.Append(NewSite("A"), true);
        var second = runtime.Append(NewSite("B"), false);
        var third = runtime.Append(NewSite("C"), true);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(0));
            Assert.That(second, Is.EqualTo(1));
            Assert.That(third, Is.EqualTo(2));
            Assert.That(runtime.Count, Is.EqualTo(3));
            Assert.That(runtime.TryGet(1, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("B"));
            Assert.That(runtime.IsOn(0), Is.True);
            Assert.That(runtime.IsOn(1), Is.False);
            Assert.That(runtime.IsOn(2), Is.True);
        });
    }

    [Test]
    public void Append_Concurrent_AllVisible()
    {
        var runtime = new DistroRuntimeSites();
        const int count = 400;
        var indices = new int[count];

        Parallel.For(0, count, i => indices[i] = runtime.Append(NewSite("M" + i), i % 2 == 0));

        Assert.Multiple(() =>
        {
            Assert.That(runtime.Count, Is.EqualTo(count));
            Assert.That(indices.Distinct().Count(), Is.EqualTo(count), "every append gets its own index");
            for (var i = 0; i < count; i++)
            {
                Assert.That(runtime.TryGet(indices[i], out var site), Is.True);
                Assert.That(site.MethodName, Is.EqualTo("M" + i), "index " + indices[i] + " holds the site that was appended there");
                Assert.That(runtime.IsOn(indices[i]), Is.EqualTo(i % 2 == 0));
            }
        });
    }

    [TestCase(-1)]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(int.MaxValue)]
    [TestCase(int.MinValue)]
    public void TryGet_OutOfRange_False(int index)
    {
        var runtime = new DistroRuntimeSites();
        if (index == 1)
        {
            runtime.Append(NewSite("A"), true);
        }

        var found = runtime.TryGet(index, out var site);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.False);
            Assert.That(site, Is.Null);
            Assert.That(runtime.IsOn(index), Is.False);
        });
    }

    [Test]
    public void Append_NullSite_Throws()
    {
        var runtime = new DistroRuntimeSites();

        Assert.Throws<ArgumentNullException>(() => runtime.Append(null, true));
        Assert.That(runtime.Count, Is.EqualTo(0));
    }

    [Test]
    public void AppendRange_ReturnsFirstIndex_KeepsOrderAndStates()
    {
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("Before"), true);

        var first = runtime.AppendRange(new[] { (NewSite("A"), true), (NewSite("B"), false), (NewSite("C"), true) });
        var next = runtime.Append(NewSite("After"), false);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(1));
            Assert.That(next, Is.EqualTo(4));
            Assert.That(runtime.Count, Is.EqualTo(5));
            Assert.That(Enumerable.Range(0, 5).Select(i => runtime.TryGet(i, out var s) ? s.MethodName : null), Is.EqualTo(new[] { "Before", "A", "B", "C", "After" }));
            Assert.That(Enumerable.Range(0, 5).Select(runtime.IsOn), Is.EqualTo(new[] { true, true, false, true, false }));
        });
    }

    [Test]
    public void AppendRange_Empty_ReturnsCountAndAppendsNothing()
    {
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("A"), true);

        Assert.That(runtime.AppendRange(new (DistroInstrumentationSite, bool)[0]), Is.EqualTo(1));
        Assert.That(runtime.Count, Is.EqualTo(1));
    }

    [Test]
    public void AppendRange_NullListOrNullSite_ThrowsAndAppendsNothing()
    {
        var runtime = new DistroRuntimeSites();

        Assert.Throws<ArgumentNullException>(() => runtime.AppendRange(null));
        Assert.Throws<ArgumentNullException>(() => runtime.AppendRange(new[] { (NewSite("A"), true), ((DistroInstrumentationSite)null, true) }));
        Assert.That(runtime.Count, Is.EqualTo(0));
    }

    [Test]
    public void AppendRange_Concurrent_RangesAreContiguousAndDisjoint()
    {
        var runtime = new DistroRuntimeSites();
        var firsts = new int[50];

        Parallel.For(0, firsts.Length, i =>
        {
            firsts[i] = runtime.AppendRange(new[] { (NewSite("R" + i + "_0"), true), (NewSite("R" + i + "_1"), true), (NewSite("R" + i + "_2"), true) });
        });

        Assert.That(runtime.Count, Is.EqualTo(150));
        for (var i = 0; i < firsts.Length; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                Assert.That(runtime.TryGet(firsts[i] + j, out var site), Is.True);
                Assert.That(site.MethodName, Is.EqualTo("R" + i + "_" + j));
            }
        }
    }
}
