// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroRuntimeSitesTests
{
    private static DistroInstrumentationSite NewSite(string method) =>
        new DistroInstrumentationSite("Factory", null, 0u, "Asm", "NS.Type", method, "sig", 1ul);

    private static DistroInstrumentationSite NewSite(string factory, string method) =>
        new DistroInstrumentationSite(factory, null, 0u, "Asm", "NS.Type", method, "sig", 1ul);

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

    [Test]
    public void Replace_SwapsSiteAndState()
    {
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("A"), true);
        runtime.Append(NewSite("B"), true);

        var replaced = runtime.Replace(1, NewSite("B2"), false);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.True);
            Assert.That(runtime.Count, Is.EqualTo(2), "replace does not change the count");
            Assert.That(runtime.TryGet(1, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("B2"), "the site is swapped");
            Assert.That(runtime.IsOn(1), Is.False, "the state is swapped");
            // The neighbouring site is untouched.
            Assert.That(runtime.TryGet(0, out var other), Is.True);
            Assert.That(other.MethodName, Is.EqualTo("A"));
            Assert.That(runtime.IsOn(0), Is.True);
        });
    }

    [TestCase(-1)]
    [TestCase(1)]
    [TestCase(int.MaxValue)]
    [TestCase(int.MinValue)]
    public void Replace_OutOfRange_False_NoChange(int index)
    {
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("A"), true);

        var replaced = runtime.Replace(index, NewSite("X"), false);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.False);
            Assert.That(runtime.TryGet(0, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("A"), "nothing is changed");
            Assert.That(runtime.IsOn(0), Is.True);
            Assert.That(runtime.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public void Replace_NullSite_False()
    {
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("A"), true);

        var replaced = runtime.Replace(0, null, false);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.False);
            Assert.That(runtime.TryGet(0, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("A"), "nothing is changed");
            Assert.That(runtime.IsOn(0), Is.True);
        });
    }

    [Test]
    public void SetOn_FlipsState()
    {
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("A"), true);

        Assert.Multiple(() =>
        {
            Assert.That(runtime.SetOn(0, false), Is.True);
            Assert.That(runtime.IsOn(0), Is.False);
            Assert.That(runtime.SetOn(0, true), Is.True);
            Assert.That(runtime.IsOn(0), Is.True);
            // The site reference is never touched by a toggle.
            Assert.That(runtime.TryGet(0, out var site), Is.True);
            Assert.That(site.MethodName, Is.EqualTo("A"));
        });
    }

    [TestCase(-1)]
    [TestCase(1)]
    [TestCase(int.MaxValue)]
    [TestCase(int.MinValue)]
    public void SetOn_OutOfRange_False(int index)
    {
        var runtime = new DistroRuntimeSites();
        runtime.Append(NewSite("A"), true);

        var set = runtime.SetOn(index, false);

        Assert.Multiple(() =>
        {
            Assert.That(set, Is.False);
            Assert.That(runtime.IsOn(0), Is.True, "nothing is changed");
        });
    }

    [Test]
    public void Replace_UnderConcurrentReaders_EachReadSeesOldOrNewNeverTorn()
    {
        var runtime = new DistroRuntimeSites();
        var siteA = NewSite("FactoryA", "MethodA");
        var siteB = NewSite("FactoryB", "MethodB");
        runtime.Append(siteA, true);

        const int writes = 100_000;
        const int readers = 4;
        var start = new ManualResetEventSlim(false);
        var writerDone = false;
        string failure = null;

        void Record(string message) => Interlocked.CompareExchange(ref failure, message, null);

        var readerTasks = new Task[readers];
        for (var r = 0; r < readers; r++)
        {
            readerTasks[r] = Task.Run(() =>
            {
                start.Wait();
                while (!Volatile.Read(ref writerDone))
                {
                    if (!runtime.TryGet(0, out var site) || site == null)
                    {
                        Record("TryGet returned no site");
                        return;
                    }

                    var on = runtime.IsOn(0);
                    // Both published states are on, so the pair is consistent only when the site's factory and method
                    // belong to the same site (never a torn mix of one site's factory and another's method) and on is true.
                    var consistent = on
                        && ((site.TracerFactoryName == "FactoryA" && site.MethodName == "MethodA")
                            || (site.TracerFactoryName == "FactoryB" && site.MethodName == "MethodB"));
                    if (!consistent)
                    {
                        Record("torn pair: factory=" + site.TracerFactoryName + " method=" + site.MethodName + " on=" + on);
                        return;
                    }
                }
            });
        }

        var writer = Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < writes; i++)
            {
                runtime.Replace(0, (i & 1) == 0 ? siteB : siteA, true);
            }

            Volatile.Write(ref writerDone, true);
        });

        start.Set();
        Task.WaitAll(readerTasks.Append(writer).ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.Null, failure);
            Assert.That(runtime.IsOn(0), Is.True);
            Assert.That(runtime.TryGet(0, out var site), Is.True);
            Assert.That(site.TracerFactoryName, Is.EqualTo("FactoryA"), "the last write was siteA");
        });
    }

    [Test]
    public void SetOn_Concurrent_NoLostUpdate()
    {
        var runtime = new DistroRuntimeSites();
        const int count = 512;
        for (var i = 0; i < count; i++)
        {
            runtime.Append(NewSite("M" + i), false);
        }

        const int workers = 8;
        var start = new ManualResetEventSlim(false);
        var threads = new Thread[workers];
        for (var w = 0; w < workers; w++)
        {
            var worker = w;
            threads[w] = new Thread(() =>
            {
                start.Wait();
                // Interleaved indices maximise the chance that two workers copy the same snapshot at once; without the
                // append lock serialising the copy-on-write, one worker's flip would clobber the other's (a lost update).
                for (var i = worker; i < count; i += workers)
                {
                    runtime.SetOn(i, true);
                }
            });
            threads[w].Start();
        }

        start.Set();
        foreach (var t in threads)
        {
            t.Join();
        }

        Assert.Multiple(() =>
        {
            for (var i = 0; i < count; i++)
            {
                Assert.That(runtime.IsOn(i), Is.True, "site " + i + " lost its SetOn");
            }

            Assert.That(runtime.Count, Is.EqualTo(count));
        });
    }
}
