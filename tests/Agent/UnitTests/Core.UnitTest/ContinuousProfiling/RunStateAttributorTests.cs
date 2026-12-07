// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using NewRelic.Agent.Core.ContinuousProfiling;
using NUnit.Framework;

namespace NewRelic.Agent.Core.UnitTest.ContinuousProfiling;

[TestFixture]
public class RunStateAttributorTests
{
    private static readonly string[] BurnFrames = { "App.BurnCpu()", "App.Main()" };
    private static readonly string[] WaitFrames = { "System.Threading.Wait()", "App.Main()" };

    private static ManagedThreadSample Sample(ThreadRunState state, long delta, string[] frames, long tid = 1, long stamp = 1, long traceLow = 0, long span = 0, string name = "worker", long traceHigh = 0, bool isAgentWork = false) =>
        new ManagedThreadSample(name, tid, traceHigh, traceLow, span, frames, isAgentWork, new ThreadCpuSample(delta, state, stamp));

    private static ManagedThreadSample[] Sequence() => new[]
    {
        Sample(ThreadRunState.Running, 10, BurnFrames),
        Sample(ThreadRunState.Waiting, 30, WaitFrames),
        Sample(ThreadRunState.Running, 5, BurnFrames),
    };

    [Test]
    public void Attribute_values_are_cpu_deltas_and_waiting_cpu_is_credited_to_the_last_running_stack()
    {
        var samples = Sequence();

        var drain = new RunStateAttributor().Attribute(samples);

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 10, 30, 5 }));
            Assert.That(drain.Samples[0], Is.SameAs(samples[0]));
            Assert.That(drain.Samples[1].Frames, Is.EqualTo(BurnFrames));
            Assert.That(drain.Samples[2], Is.SameAs(samples[2]));
        });
    }

    [Test]
    public void Attribute_waiting_with_no_remembered_running_stack_is_valued_zero()
    {
        var samples = new[] { Sample(ThreadRunState.Waiting, 30, WaitFrames) };

        var drain = new RunStateAttributor().Attribute(samples);

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 0 }));
            Assert.That(drain.Samples[0], Is.SameAs(samples[0]));
        });
    }

    [Test]
    public void Attribute_waiting_sample_carries_the_remembered_samples_identity_and_its_own_cpu_fields()
    {
        // The remembered sample came from an earlier drain; the substituted sample carries ITS frames, thread name,
        // trace link and IsAgentWork (so the agent-thread drop follows the running work), but this sample's CPU fields.
        var attributor = new RunStateAttributor();
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, traceLow: 111, span: 222, name: "earlier", traceHigh: 333, isAgentWork: true) });

        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 30, WaitFrames, traceLow: 999, span: 888, name: "now", traceHigh: 777, isAgentWork: false) });

        var substituted = drain.Samples.Single();
        Assert.Multiple(() =>
        {
            Assert.That(substituted.Frames, Is.EqualTo(BurnFrames));
            Assert.That(substituted.ThreadName, Is.EqualTo("earlier"));
            Assert.That(substituted.TraceIdHigh, Is.EqualTo(333));
            Assert.That(substituted.TraceIdLow, Is.EqualTo(111));
            Assert.That(substituted.SpanId, Is.EqualTo(222));
            Assert.That(substituted.IsAgentWork, Is.True);
            Assert.That(substituted.OsThreadId, Is.EqualTo(1));
            Assert.That(substituted.Cpu.CpuDeltaNanos, Is.EqualTo(30));
            Assert.That(substituted.Cpu.RunState, Is.EqualTo(ThreadRunState.Waiting));
            Assert.That(substituted.Cpu.ThreadStamp, Is.EqualTo(1));
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 30 }));
        });
    }

    [Test]
    public void Attribute_unknown_run_state_is_treated_as_running()
    {
        // An older native (no run state) or a failed read: every sample keeps its own stack and CPU, and becomes the
        // thread's remembered running stack.
        var samples = new[]
        {
            Sample(ThreadRunState.Unknown, 7, BurnFrames),
            Sample(ThreadRunState.Waiting, 3, WaitFrames),
            Sample(ThreadRunState.Unknown, 2, WaitFrames),
        };

        var drain = new RunStateAttributor().Attribute(samples);

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 7, 3, 2 }));
            Assert.That(drain.Samples[0], Is.SameAs(samples[0]));
            Assert.That(drain.Samples[1].Frames, Is.EqualTo(BurnFrames), "waiting after an unknown-state sample takes its stack");
            Assert.That(drain.Samples[2], Is.SameAs(samples[2]));
        });
    }

    [Test]
    public void Attribute_failed_cpu_read_with_stamp_zero_keeps_the_remembered_stack()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, stamp: 7) });
        a.Attribute(new[] { Sample(ThreadRunState.Unknown, -1, WaitFrames, stamp: 0) });   // failed read
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames, stamp: 7) });

        Assert.Multiple(() =>
        {
            Assert.That(waiting.ValuesNanos, Is.EqualTo(new long[] { 6 }));
            Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(BurnFrames));
        });
    }

    [Test]
    public void Attribute_stamp_zero_does_not_overwrite_the_stored_stamp()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, stamp: 7) });
        a.Attribute(new[] { Sample(ThreadRunState.Unknown, -1, WaitFrames, stamp: 0) });
        var reused = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 4, WaitFrames, stamp: 8) });  // tid reused

        Assert.That(reused.ValuesNanos, Is.EqualTo(new long[] { 0 }), "stamp 8 is a different thread than stored stamp 7");
    }

    [Test]
    public void Attribute_stamp_zero_first_then_real_stamp_adopts_the_stamp_and_keeps_state()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, -1, BurnFrames, stamp: 0) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames, stamp: 7) });
        var reused = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 3, WaitFrames, stamp: 9) });

        Assert.Multiple(() =>
        {
            Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(BurnFrames));
            Assert.That(waiting.ValuesNanos, Is.EqualTo(new long[] { 6 }));
            Assert.That(reused.ValuesNanos, Is.EqualTo(new long[] { 0 }), "stamp 7 was adopted, so stamp 9 is a new thread");
        });
    }

    [Test]
    public void Attribute_all_stamp_zero_keeps_per_tid_state()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Unknown, 10, BurnFrames, stamp: 0) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, stamp: 0) });

        Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(BurnFrames));
    }

    [Test]
    public void Attribute_unknown_sample_does_not_replace_a_remembered_running_stack()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) });
        var unknown = a.Attribute(new[] { Sample(ThreadRunState.Unknown, 3, WaitFrames) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames) });

        Assert.Multiple(() =>
        {
            Assert.That(unknown.ValuesNanos, Is.EqualTo(new long[] { 3 }), "the Unknown sample still ships its own stack and CPU");
            Assert.That(unknown.Samples.Single().Frames, Is.EqualTo(WaitFrames));
            Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(BurnFrames));
        });
    }

    [Test]
    public void Attribute_unknown_sample_replaces_a_remembered_unknown_stack()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Unknown, 10, BurnFrames) });
        a.Attribute(new[] { Sample(ThreadRunState.Unknown, 3, WaitFrames) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, BurnFrames) });

        Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(WaitFrames));
    }

    [Test]
    public void Attribute_running_sample_replaces_a_remembered_unknown_stack()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Unknown, 10, WaitFrames) });
        a.Attribute(new[] { Sample(ThreadRunState.Running, 3, BurnFrames) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames) });

        Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(BurnFrames));
    }

    [Test]
    public void Attribute_non_positive_or_unknown_deltas_are_valued_zero()
    {
        var attributor = new RunStateAttributor();
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, tid: 2) });

        var drain = attributor.Attribute(new[]
        {
            Sample(ThreadRunState.Running, -1, BurnFrames),
            Sample(ThreadRunState.Waiting, -1, WaitFrames),
            Sample(ThreadRunState.Running, 0, BurnFrames),
            Sample(ThreadRunState.Waiting, 0, WaitFrames, tid: 2),
            Sample(ThreadRunState.Waiting, -1, WaitFrames, tid: 2),
        });

        Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 0, 0, 0, 0, 0 }));
    }

    [Test]
    public void Attribute_first_sight_running_sample_is_dropped_but_remembered_so_its_next_waiting_sample_carries_cpu()
    {
        // A thread first seen mid-session has no native baseline (delta -1), so its first sample is
        // dropped. Its stack is still the thread's latest running stack, and its next sample carries CPU.
        var attributor = new RunStateAttributor();

        var first = attributor.Attribute(new[] { Sample(ThreadRunState.Running, -1, BurnFrames) });
        var second = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames) });

        Assert.Multiple(() =>
        {
            Assert.That(first.ValuesNanos, Is.EqualTo(new long[] { 0 }));
            Assert.That(second.ValuesNanos, Is.EqualTo(new long[] { 6 }));
            Assert.That(second.Samples.Single().Frames, Is.EqualTo(BurnFrames));
        });
    }

    [Test]
    public void Attribute_stamp_change_does_not_inherit_the_remembered_stack()
    {
        // Same OS thread id, different creation stamp = a different thread (tid reuse).
        var attributor = new RunStateAttributor();
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, stamp: 1) });

        var reused = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 4, WaitFrames, stamp: 2) });

        Assert.Multiple(() =>
        {
            Assert.That(reused.ValuesNanos, Is.EqualTo(new long[] { 0 }), "stamp 2 must not inherit stamp 1's remembered stack");
            Assert.That(reused.Samples.Single().Frames, Is.EqualTo(WaitFrames));
            Assert.That(attributor.TrackedThreadCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void Attribute_different_threads_keep_separate_state()
    {
        var drain = new RunStateAttributor().Attribute(new[]
        {
            Sample(ThreadRunState.Running, 5, BurnFrames, tid: 2),
            Sample(ThreadRunState.Waiting, 30, WaitFrames, tid: 1),
            Sample(ThreadRunState.Waiting, 1, WaitFrames, tid: 2),
        });

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 5, 0, 1 }));
            Assert.That(drain.Samples[2].Frames, Is.EqualTo(BurnFrames));
        });
    }

    [Test]
    public void Attribute_empty_drain_returns_empty()
    {
        var drain = new RunStateAttributor().Attribute(new ManagedThreadSample[0]);

        Assert.Multiple(() =>
        {
            Assert.That(drain.Samples, Is.Empty);
            Assert.That(drain.ValuesNanos, Is.Empty);
        });
    }

    [Test]
    public void Reset_discards_remembered_stacks()
    {
        // Nothing remembered in one session is credited in the next.
        var attributor = new RunStateAttributor();
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames), Sample(ThreadRunState.Running, 1, BurnFrames, tid: 3) });

        attributor.Reset();
        attributor.Reset();

        var next = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames), Sample(ThreadRunState.Waiting, 5, WaitFrames, tid: 3) });
        Assert.Multiple(() =>
        {
            Assert.That(next.ValuesNanos, Is.EqualTo(new long[] { 0, 0 }), "remembered stacks must not survive a reset");
            Assert.That(attributor.TrackedThreadCount, Is.EqualTo(2));
        });
    }

    // ---- eviction of state for threads unseen for longer than EvictAfter ----

    private sealed class FakeClockMs
    {
        public long Now;
        public long Read() => Now;
    }

    [Test]
    public void Eviction_not_yet_at_299_seconds_so_the_remembered_stack_still_applies()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) });

        clock.Now = 299_000;
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) });

        Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 5 }));
    }

    [Test]
    public void Eviction_at_301_seconds_removes_the_remembered_stack()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames), Sample(ThreadRunState.Running, 10, BurnFrames, tid: 2) });

        clock.Now = 301_000;
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 4, WaitFrames, tid: 2) });

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 0 }), "the evicted remembered stack is never credited");
            Assert.That(attributor.TrackedThreadCount, Is.EqualTo(1), "tid 1 evicted; tid 2 recreated fresh");
        });
    }

    [Test]
    public void Eviction_seen_again_resets_the_horizon()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) });

        clock.Now = 200_000;
        attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 1, WaitFrames) });
        clock.Now = 450_000; // 250 s after the last sighting, 450 s after the first
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) });

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 5 }));
            Assert.That(drain.Samples.Single().Frames, Is.EqualTo(BurnFrames));
        });
    }

    [Test]
    public void Eviction_bounds_state_when_many_distinct_threads_age_out()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);

        for (var i = 0; i < 1000; i++)
        {
            clock.Now = i * 60_000L; // one new thread per simulated minute
            attributor.Attribute(new[] { Sample(ThreadRunState.Running, 1, BurnFrames, tid: 1000 + i, stamp: i) });
        }

        // Only threads seen within the last 300 s remain (the current one plus the five before it).
        Assert.That(attributor.TrackedThreadCount, Is.LessThanOrEqualTo(6));
    }

    [TestCase(long.MaxValue / 2, 1_000_000_000L, 4_611_686_018_427L)] // Linux Stopwatch frequency, ~146 years of uptime
    [TestCase(35_000_000L, 10_000_000L, 3_500L)] // Windows Stopwatch frequency
    [TestCase(0L, 1_000_000_000L, 0L)]
    [TestCase(1_999_999L, 1_000_000_000L, 1L)]
    public void TimestampToMilliseconds_does_not_overflow(long timestamp, long frequency, long expectedMs)
    {
        Assert.That(RunStateAttributor.TimestampToMilliseconds(timestamp, frequency), Is.EqualTo(expectedMs));
    }

    [Test]
    public void DefaultClock_is_usable()
    {
        var drain = new RunStateAttributor().Attribute(Sequence());

        Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 10, 30, 5 }));
    }
}
