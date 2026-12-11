// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.Core.ContinuousProfiling;
using NUnit.Framework;

namespace NewRelic.Agent.Core.UnitTest.ContinuousProfiling;

// The tests that do not exercise the age limit run on the real clock, where consecutive calls are milliseconds apart; this
// overload gives them an interval far larger than that so the limit never interferes.
internal static class RunStateAttributorTestExtensions
{
    public const int GenerousIntervalMs = 1000;

    public static AttributedDrain Attribute(this RunStateAttributor attributor, IReadOnlyList<ManagedThreadSample> samples) =>
        attributor.Attribute(samples, GenerousIntervalMs);
}

[TestFixture]
public class RunStateAttributorTests
{
    private static readonly string[] BurnFrames = { "App.BurnCpu()", "App.Main()" };
    private static readonly string[] WaitFrames = { "System.Threading.Wait()", "App.Main()" };

    private static ManagedThreadSample Sample(ThreadRunState state, long delta, string[] frames, long tid = 1, long stamp = 1, long traceLow = 0, long span = 0, string name = "worker", long traceHigh = 0, bool isAgentWork = false, long captureMs = 0) =>
        new ManagedThreadSample(name, tid, traceHigh, traceLow, span, frames, isAgentWork, new ThreadCpuSample(delta, state, stamp), captureMs);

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
    public void Attribute_waiting_with_no_remembered_running_stack_ships_as_itself_valued_at_its_own_delta()
    {
        var samples = new[] { Sample(ThreadRunState.Waiting, 30, WaitFrames, traceLow: 999, span: 888, traceHigh: 777) };

        var drain = new RunStateAttributor().Attribute(samples);

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 30 }), "no remembered sample to borrow from, so it values at its own delta like any other sample");
            Assert.That(drain.Samples[0], Is.SameAs(samples[0]));
            Assert.That(drain.Samples[0].Frames, Is.EqualTo(WaitFrames));
            Assert.That(drain.Samples[0].TraceIdHigh, Is.EqualTo(777));
            Assert.That(drain.Samples[0].TraceIdLow, Is.EqualTo(999));
            Assert.That(drain.Samples[0].SpanId, Is.EqualTo(888));
        });
    }

    [Test]
    public void Attribute_waiting_sample_carries_the_remembered_stack_but_its_own_trace_context()
    {
        // The remembered sample came from an earlier drain and donates its Frames, ThreadName and IsAgentWork
        // (that's the stack the CPU was actually spent on) -- but the substituted sample carries THIS waiting
        // sample's OWN trace context (TraceIdHigh/Low/SpanId), never the remembered sample's. The span live
        // while the thread waited is whatever was live right then, not whatever happened to be live the last
        // time the thread ran (the stale-span-link bug).
        var attributor = new RunStateAttributor();
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, traceLow: 111, span: 222, name: "earlier", traceHigh: 333, isAgentWork: true) });

        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 30, WaitFrames, traceLow: 999, span: 888, name: "now", traceHigh: 777, isAgentWork: false) });

        var substituted = drain.Samples.Single();
        Assert.Multiple(() =>
        {
            Assert.That(substituted.Frames, Is.EqualTo(BurnFrames), "stack comes from the remembered running sample");
            Assert.That(substituted.ThreadName, Is.EqualTo("earlier"), "thread name comes from the remembered running sample");
            Assert.That(substituted.TraceIdHigh, Is.EqualTo(777), "trace context is the WAITING sample's own, not remembered");
            Assert.That(substituted.TraceIdLow, Is.EqualTo(999), "trace context is the WAITING sample's own, not remembered");
            Assert.That(substituted.SpanId, Is.EqualTo(888), "span is the WAITING sample's own, not remembered");
            Assert.That(substituted.IsAgentWork, Is.True, "IsAgentWork follows the remembered running sample");
            Assert.That(substituted.OsThreadId, Is.EqualTo(1));
            Assert.That(substituted.Cpu.CpuDeltaNanos, Is.EqualTo(30));
            Assert.That(substituted.Cpu.RunState, Is.EqualTo(ThreadRunState.Waiting));
            Assert.That(substituted.Cpu.ThreadStamp, Is.EqualTo(1));
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 30 }));
        });
    }

    [Test]
    public void Attribute_waiting_with_no_remembered_sample_ships_own_frames_own_span_and_own_delta()
    {
        var samples = new[] { Sample(ThreadRunState.Waiting, 12, WaitFrames, span: 0xC, traceLow: 0x2C, traceHigh: 0x1C, isAgentWork: true) };

        var drain = new RunStateAttributor().Attribute(samples);

        var shipped = drain.Samples.Single();
        Assert.Multiple(() =>
        {
            Assert.That(shipped.Frames, Is.EqualTo(WaitFrames));
            Assert.That(shipped.SpanId, Is.EqualTo(0xC));
            Assert.That(shipped.TraceIdHigh, Is.EqualTo(0x1C));
            Assert.That(shipped.TraceIdLow, Is.EqualTo(0x2C));
            Assert.That(shipped.IsAgentWork, Is.True, "with nothing remembered, IsAgentWork is also the waiting sample's own");
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 12 }));
        });
    }

    [Test]
    public void Attribute_running_then_waiting_with_a_different_span_ships_running_frames_and_waitings_span()
    {
        var attributor = new RunStateAttributor();
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, span: 0xA) });

        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames, span: 0xB) });

        var substituted = drain.Samples.Single();
        Assert.Multiple(() =>
        {
            Assert.That(substituted.Frames, Is.EqualTo(BurnFrames), "frames come from the running sample");
            Assert.That(substituted.SpanId, Is.EqualTo(0xB), "span comes from the waiting sample, not the remembered running one");
        });
    }

    [Test]
    public void Attribute_waiting_with_span_zero_builds_no_link_in_the_otlp_request()
    {
        var attributor = new RunStateAttributor();
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, span: 0xA) });

        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames, span: 0) });

        var request = OtlpProfileBuilder.Build(drain.Samples, drain.ValuesNanos, 0, 10_000_000_000, "svc", periodNanos: 10_000_000_000);
        var profile = request.ResourceProfiles.Single().ScopeProfiles.Single().Profiles.Single();
        var shipped = profile.Samples.Single();

        Assert.That(shipped.LinkIndex, Is.EqualTo(0), "span 0 means no link; must resolve to the reserved link_table[0] sentinel, not fabricate a link from the remembered running sample's span");
    }

    [Test]
    public void Attribute_unknown_run_state_ships_its_own_stack_but_never_seeds_the_remembered_running_stack()
    {
        // An older native (no run state) or a failed read: the Unknown sample still ships its own stack and its
        // own CPU value, but -- unlike a Running sample -- it never becomes the thread's remembered running
        // sample. So a Waiting sample with nothing remembered yet still ships itself, valued 0.
        var samples = new[]
        {
            Sample(ThreadRunState.Unknown, 7, BurnFrames),
            Sample(ThreadRunState.Waiting, 3, WaitFrames),
            Sample(ThreadRunState.Unknown, 2, WaitFrames),
        };

        var drain = new RunStateAttributor().Attribute(samples);

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 7, 3, 2 }), "nothing remembered, so the waiting sample values at its own delta");
            Assert.That(drain.Samples[0], Is.SameAs(samples[0]));
            Assert.That(drain.Samples[1], Is.SameAs(samples[1]), "no remembered running sample, so the waiting sample ships as itself");
            Assert.That(drain.Samples[2], Is.SameAs(samples[2]));
        });
    }

    [Test]
    public void Attribute_waiting_sample_with_stamp_zero_after_running_keeps_the_thread_state_and_substitutes()
    {
        // A failed per-thread CPU read ships stamp 0 ("unknown"): it is the same thread, not a new one.
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, stamp: 7) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames, stamp: 0) });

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

        Assert.Multiple(() =>
        {
            Assert.That(reused.ValuesNanos, Is.EqualTo(new long[] { 4 }), "stamp 8 is a different (fresh) thread than stored stamp 7, so nothing is remembered and it values at its own delta");
            Assert.That(reused.Samples.Single().Frames, Is.EqualTo(WaitFrames), "nothing remembered, so it ships its own stack");
        });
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
            Assert.That(reused.ValuesNanos, Is.EqualTo(new long[] { 3 }), "stamp 7 was adopted, so stamp 9 is a fresh thread with nothing remembered; it values at its own delta");
            Assert.That(reused.Samples.Single().Frames, Is.EqualTo(WaitFrames), "nothing remembered, so it ships its own stack");
        });
    }

    [Test]
    public void Attribute_all_stamp_zero_keeps_per_tid_state()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, stamp: 0) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, stamp: 0) });

        Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(BurnFrames));
    }

    [Test]
    public void Attribute_unknown_sample_after_running_clears_the_remembered_stack()
    {
        // The thread's most recent sample was Unknown, not Running, so the next Waiting sample ships as itself.
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) });
        var unknown = a.Attribute(new[] { Sample(ThreadRunState.Unknown, 3, WaitFrames) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames) });

        Assert.Multiple(() =>
        {
            Assert.That(unknown.ValuesNanos, Is.EqualTo(new long[] { 3 }), "the Unknown sample still ships its own stack and CPU");
            Assert.That(unknown.Samples.Single().Frames, Is.EqualTo(WaitFrames));
            Assert.That(waiting.ValuesNanos, Is.EqualTo(new long[] { 6 }));
            Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(WaitFrames), "the running sample was cleared by the Unknown sample");
        });
    }

    [Test]
    public void Attribute_running_then_waiting_substitutes_the_running_stack()
    {
        var a = new RunStateAttributor();
        var samples = new[]
        {
            Sample(ThreadRunState.Running, 10, BurnFrames),
            Sample(ThreadRunState.Waiting, 6, WaitFrames),
        };

        var drain = a.Attribute(samples);

        Assert.Multiple(() =>
        {
            Assert.That(drain.Samples[1].Frames, Is.EqualTo(BurnFrames));
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 10, 6 }));
        });
    }

    [Test]
    public void Attribute_second_consecutive_waiting_sample_ships_itself()
    {
        var a = new RunStateAttributor();
        var second = Sample(ThreadRunState.Waiting, 4, WaitFrames, span: 0xB);
        var drain = a.Attribute(new[]
        {
            Sample(ThreadRunState.Running, 10, BurnFrames),
            Sample(ThreadRunState.Waiting, 6, WaitFrames, span: 0xA),
            second,
        });

        Assert.Multiple(() =>
        {
            Assert.That(drain.Samples[1].Frames, Is.EqualTo(BurnFrames), "the first waiting sample borrows the running stack");
            Assert.That(drain.Samples[2], Is.SameAs(second), "the second waiting sample's previous sample was not Running");
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 10, 6, 4 }));
        });
    }

    [Test]
    public void Attribute_running_unknown_waiting_ships_the_waiting_sample_as_itself()
    {
        var a = new RunStateAttributor();
        var waiting = Sample(ThreadRunState.Waiting, 6, WaitFrames);
        var drain = a.Attribute(new[]
        {
            Sample(ThreadRunState.Running, 10, BurnFrames),
            Sample(ThreadRunState.Unknown, 3, WaitFrames),
            waiting,
        });

        Assert.Multiple(() =>
        {
            Assert.That(drain.Samples[2], Is.SameAs(waiting));
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 10, 3, 6 }));
        });
    }

    [Test]
    public void Attribute_only_the_first_waiting_sample_after_agent_work_running_inherits_is_agent_work()
    {
        var a = new RunStateAttributor();
        var drain = a.Attribute(new[]
        {
            Sample(ThreadRunState.Running, 10, BurnFrames, isAgentWork: true),
            Sample(ThreadRunState.Waiting, 6, WaitFrames, isAgentWork: false),
            Sample(ThreadRunState.Waiting, 4, WaitFrames, isAgentWork: false),
        });

        Assert.Multiple(() =>
        {
            Assert.That(drain.Samples[1].IsAgentWork, Is.True, "inherited from the immediately preceding running sample");
            Assert.That(drain.Samples[2].IsAgentWork, Is.False, "the thread's previous sample was not Running, so application CPU stays application CPU");
        });
    }

    [Test]
    public void Attribute_running_in_one_drain_then_waiting_in_the_next_substitutes_once()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) });

        var second = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames) });
        var third = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) });

        Assert.Multiple(() =>
        {
            Assert.That(second.Samples.Single().Frames, Is.EqualTo(BurnFrames));
            Assert.That(third.Samples.Single().Frames, Is.EqualTo(WaitFrames));
            Assert.That(third.ValuesNanos, Is.EqualTo(new long[] { 5 }));
        });
    }

    [Test]
    public void Attribute_stamp_with_and_without_the_cpu_source_bit_is_the_same_thread()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, stamp: 0x1234) });

        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames, stamp: 0x1234 | ThreadCpuSample.StatFallbackStampBit) });

        Assert.Multiple(() =>
        {
            Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(BurnFrames), "a CPU-source flip must not look like a new thread");
            Assert.That(a.TrackedThreadCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void Attribute_stamps_differing_in_the_low_bits_are_different_threads_even_with_the_cpu_source_bit()
    {
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, stamp: 0x1234 | ThreadCpuSample.StatFallbackStampBit) });

        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames, stamp: 0x1235 | ThreadCpuSample.StatFallbackStampBit) });

        Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(WaitFrames), "a different thread (reused tid) inherits nothing");
    }

    [Test]
    public void Attribute_unknown_only_then_waiting_ships_its_own_stack_and_delta()
    {
        // A thread never caught running (every visit reads Unknown -- e.g. a failed or unsupported per-thread
        // CPU read) has nothing remembered, ever. A later Waiting sample ships as itself, valued at its own
        // delta -- Unknown must never seed the remembered running stack, or this thread
        // would keep crediting (and span-linking) its CPU to whatever stack/span happened to be live on its
        // very first sample, forever (a stale span link).
        var a = new RunStateAttributor();
        a.Attribute(new[] { Sample(ThreadRunState.Unknown, 10, BurnFrames) });
        a.Attribute(new[] { Sample(ThreadRunState.Unknown, 3, WaitFrames) });
        var waiting = a.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, BurnFrames) });

        Assert.Multiple(() =>
        {
            Assert.That(waiting.ValuesNanos, Is.EqualTo(new long[] { 6 }), "nothing remembered, so it values at its own delta");
            Assert.That(waiting.Samples.Single().Frames, Is.EqualTo(BurnFrames), "nothing remembered, so it ships its own stack");
        });
    }

    [Test]
    public void Attribute_running_sample_becomes_remembered_even_after_a_preceding_unknown_sample()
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
            Assert.That(reused.ValuesNanos, Is.EqualTo(new long[] { 4 }), "stamp 2 must not inherit stamp 1's remembered stack; nothing remembered, so it values at its own delta");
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
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 5, 30, 1 }), "tid 1 has nothing remembered, so it values at its own delta");
            Assert.That(drain.Samples[1].Frames, Is.EqualTo(WaitFrames), "tid 1 has nothing remembered, so it ships its own stack");
            Assert.That(drain.Samples[2].Frames, Is.EqualTo(BurnFrames));
        });
    }

    // ---- age limit on the remembered running sample (drain-clock fallback: samples without a capture time) ----

    [Test]
    public void Attribute_waiting_borrows_when_the_running_sample_is_within_the_age_limit()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) }, 1000);

        clock.Now = 1500; // 1.5 intervals
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) }, 1000);

        Assert.Multiple(() =>
        {
            Assert.That(drain.Samples.Single().Frames, Is.EqualTo(BurnFrames));
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 5 }));
        });
    }

    [Test]
    public void Attribute_waiting_borrows_when_the_running_sample_is_exactly_at_the_age_limit()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) }, 1000);

        clock.Now = 2500; // exactly 2 intervals plus the half-interval jitter allowance
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) }, 1000);

        Assert.That(drain.Samples.Single().Frames, Is.EqualTo(BurnFrames), "exactly at the limit still borrows");
    }

    [Test]
    public void Attribute_waiting_ships_as_itself_when_the_running_sample_is_just_over_the_age_limit_and_clears_it()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) }, 1000);

        clock.Now = 2501; // just over 2 intervals plus the half-interval jitter allowance
        var tooOld = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, span: 0xB) }, 1000);
        clock.Now = 2502; // the too-old running sample was cleared
        var next = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 6, WaitFrames, span: 0xC) }, 1000);

        Assert.Multiple(() =>
        {
            Assert.That(tooOld.Samples.Single().Frames, Is.EqualTo(WaitFrames), "too old to borrow, so it ships its own stack");
            Assert.That(tooOld.Samples.Single().SpanId, Is.EqualTo(0xB));
            Assert.That(tooOld.ValuesNanos, Is.EqualTo(new long[] { 5 }), "still valued at its own delta");
            Assert.That(next.Samples.Single().Frames, Is.EqualTo(WaitFrames), "the too-old running sample was cleared, not kept for a later waiting sample");
            Assert.That(next.ValuesNanos, Is.EqualTo(new long[] { 6 }));
        });
    }

    [TestCase(1000, 2000L, true)]
    [TestCase(1000, 2010L, true)]
    [TestCase(1000, 2500L, true)]
    [TestCase(1000, 2501L, false)]
    [TestCase(10_000, 2001L, true)]
    [TestCase(10_000, 20_000L, true)]
    [TestCase(10_000, 20_010L, true)]
    [TestCase(10_000, 25_000L, true)]
    [TestCase(10_000, 25_001L, false)]
    public void Attribute_age_limit_scales_with_the_configured_interval(int intervalMs, long gapMs, bool borrows)
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) }, intervalMs);

        clock.Now = gapMs;
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) }, intervalMs);

        Assert.That(drain.Samples.Single().Frames, Is.EqualTo(borrows ? BurnFrames : WaitFrames));
    }

    [Test]
    public void Attribute_age_is_measured_from_the_most_recent_running_sample()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, WaitFrames) }, 1000);

        clock.Now = 1900;
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) }, 1000);

        clock.Now = 3800; // 3800 ms after the first running sample, 1900 ms after the second
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) }, 1000);

        Assert.That(drain.Samples.Single().Frames, Is.EqualTo(BurnFrames));
    }

    // ---- age limit measured on native capture times ----

    private const long T0 = 1_700_000_000_000L; // an arbitrary capture time, ms since the epoch

    [TestCase(1000, 2000L, true)]  // exactly 2 intervals
    [TestCase(1000, 2010L, true)]  // a 2-tick gap with tick jitter
    [TestCase(1000, 2500L, true)]  // the inclusive boundary: 2 intervals plus half an interval
    [TestCase(1000, 2501L, false)] // just over
    [TestCase(1000, 1999L, true)]
    [TestCase(1000, 0L, true)]
    [TestCase(10_000, 20_010L, true)]
    [TestCase(10_000, 25_000L, true)]
    [TestCase(10_000, 25_001L, false)]
    public void Attribute_capture_time_age_boundary(int intervalMs, long gapMs, bool borrows)
    {
        var attributor = new RunStateAttributor(new FakeClockMs().Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: T0) }, intervalMs);

        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: T0 + gapMs) }, intervalMs);

        Assert.That(drain.Samples.Single().Frames, Is.EqualTo(borrows ? BurnFrames : WaitFrames));
    }

    [Test]
    public void Attribute_capture_time_two_ticks_in_the_same_drain_borrow_by_their_own_times()
    {
        var attributor = new RunStateAttributor(new FakeClockMs().Read);

        var drain = attributor.Attribute(new[]
        {
            Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: T0),
            Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: T0 + 2000, span: 0xB),
            Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: T0 + 3000),
            Sample(ThreadRunState.Waiting, 6, WaitFrames, captureMs: T0 + 5501, span: 0xC),
        }, 1000);

        Assert.Multiple(() =>
        {
            Assert.That(drain.Samples[1].Frames, Is.EqualTo(BurnFrames), "2000 ms after its running sample, though both are in one drain (drain clock distance 0)");
            Assert.That(drain.Samples[1].SpanId, Is.EqualTo(0xB));
            Assert.That(drain.Samples[3].Frames, Is.EqualTo(WaitFrames), "2501 ms after its running sample, though both are in one drain");
            Assert.That(drain.Samples[3].SpanId, Is.EqualTo(0xC));
        });
    }

    [Test]
    public void Attribute_capture_time_two_tick_gap_drained_late_still_borrows()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: T0) }, 1000);

        clock.Now = 9000; // the waiting tick's drain ran far later than 2 intervals after the running one's
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: T0 + 2000) }, 1000);

        Assert.That(drain.Samples.Single().Frames, Is.EqualTo(BurnFrames));
    }

    [Test]
    public void Attribute_capture_time_far_apart_ticks_drained_close_together_do_not_borrow()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: T0) }, 1000);
        clock.Now = 100;

        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: T0 + 50_000) }, 1000);

        Assert.That(drain.Samples.Single().Frames, Is.EqualTo(WaitFrames), "captured 50 s apart, so too old even though the drains were 100 ms apart");
    }

    [Test]
    public void Attribute_borrowed_sample_keeps_the_waiting_samples_capture_time()
    {
        var attributor = new RunStateAttributor(new FakeClockMs().Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: T0) }, 1000);

        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: T0 + 1000) }, 1000);

        Assert.That(drain.Samples.Single().CaptureTimeMs, Is.EqualTo(T0 + 1000));
    }

    [Test]
    public void Attribute_capture_time_age_is_measured_from_the_most_recent_running_sample()
    {
        var attributor = new RunStateAttributor(new FakeClockMs().Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, WaitFrames, captureMs: T0) }, 1000);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: T0 + 1900) }, 1000);

        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: T0 + 3800) }, 1000);

        Assert.That(drain.Samples.Single().Frames, Is.EqualTo(BurnFrames));
    }

    [Test]
    public void Attribute_falls_back_to_the_drain_clock_when_the_running_sample_has_no_capture_time()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: 0) }, 1000);

        clock.Now = 2000; // drain distance exactly 2 intervals: borrows
        var within = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: T0) }, 1000);

        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: 0) }, 1000);
        clock.Now = 4501; // drain distance just over 2 intervals plus the jitter allowance: does not
        var over = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: T0) }, 1000);

        Assert.Multiple(() =>
        {
            Assert.That(within.Samples.Single().Frames, Is.EqualTo(BurnFrames));
            Assert.That(over.Samples.Single().Frames, Is.EqualTo(WaitFrames));
        });
    }

    [Test]
    public void Attribute_falls_back_to_the_drain_clock_when_the_waiting_sample_has_no_capture_time()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames, captureMs: T0) }, 1000);

        clock.Now = 2501;
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames, captureMs: 0) }, 1000);

        Assert.That(drain.Samples.Single().Frames, Is.EqualTo(WaitFrames), "the capture times are not both known, so the 2501 ms drain distance applies");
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
            Assert.That(next.ValuesNanos, Is.EqualTo(new long[] { 5, 5 }), "remembered stacks must not survive a reset; nothing remembered, so each values at its own delta");
            Assert.That(next.Samples[0].Frames, Is.EqualTo(WaitFrames), "nothing remembered, so it ships its own stack, not BurnFrames from the prior session");
            Assert.That(next.Samples[1].Frames, Is.EqualTo(WaitFrames));
            Assert.That(attributor.TrackedThreadCount, Is.EqualTo(2));
        });
    }

    // ---- eviction of state for threads unseen for longer than EvictAfter ----

    private sealed class FakeClockMs
    {
        public long Now;
        public long Read() => Now;
    }

    // Age limit = 2 x 200 s = 400 s, longer than every gap in the eviction tests, so only eviction can stop a borrow.
    private const int EvictionTestIntervalMs = 200_000;

    [Test]
    public void Eviction_not_yet_at_299_seconds_so_the_remembered_stack_still_applies()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames) });

        clock.Now = 299_000;
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) }, EvictionTestIntervalMs);

        Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 5 }));
    }

    [Test]
    public void Eviction_at_301_seconds_removes_the_remembered_stack()
    {
        var clock = new FakeClockMs();
        var attributor = new RunStateAttributor(clock.Read);
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 10, BurnFrames), Sample(ThreadRunState.Running, 10, BurnFrames, tid: 2) });

        clock.Now = 301_000;
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 4, WaitFrames, tid: 2) }, EvictionTestIntervalMs);

        Assert.Multiple(() =>
        {
            Assert.That(drain.ValuesNanos, Is.EqualTo(new long[] { 4 }), "the evicted remembered stack is never credited; nothing remembered, so it values at its own delta");
            Assert.That(drain.Samples.Single().Frames, Is.EqualTo(WaitFrames), "nothing remembered, so it ships its own stack, not the evicted BurnFrames");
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
        attributor.Attribute(new[] { Sample(ThreadRunState.Running, 1, BurnFrames) });
        clock.Now = 450_000; // 250 s after the last sighting, 450 s after the first
        var drain = attributor.Attribute(new[] { Sample(ThreadRunState.Waiting, 5, WaitFrames) }, EvictionTestIntervalMs);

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

    // ---- stale-span-link regression ----
    // A thread first seen as Unknown must not keep crediting its CPU to a stale span. Drives the production path,
    // RunStateAttributor.Attribute -> OtlpProfileBuilder.Build, exactly as ContinuousProfilingService does.

    private static ManagedThreadSample StaleSpanSample(ThreadRunState state, long delta, string frame, long span, long tid = 7, long stamp = 5) =>
        new ManagedThreadSample("worker", tid, 0x1000 + span, 0x2000 + span, span, new[] { frame, "ThreadPool.Worker()" }, false,
            new ThreadCpuSample(delta, state, stamp));

    [Test]
    public void Waiting_samples_after_an_unknown_first_visit_are_never_credited_or_linked_to_a_stale_span()
    {
        var attributor = new RunStateAttributor();
        const long spanA = 0xA;

        // Drain 1: the thread's first visit. Native has no cache entry for it, so run state is Unknown and the
        // delta is -1. It is valued 0 and -- deliberately -- is NOT stored as LastRunning: an Unknown sample never
        // seeds the remembered running stack.
        var first = attributor.Attribute(new[] { StaleSpanSample(ThreadRunState.Unknown, -1, "HandlerForRequestA()", spanA) });
        Assert.That(first.ValuesNanos[0], Is.EqualTo(0));

        // Drains 2..6: the same thread now serves requests B..F, and the tick catches it waiting each time.
        // With nothing remembered, each ships as itself -- own stack, own delta, and its OWN current span,
        // never request A's stale span (the fix for the original bug).
        foreach (var span in new long[] { 0xB, 0xC, 0xD, 0xE, 0xF })
        {
            var input = StaleSpanSample(ThreadRunState.Waiting, 2_000_000, "Socket.ReceiveAsync()", span);
            var drain = attributor.Attribute(new[] { input });
            var request = OtlpProfileBuilder.Build(drain.Samples, drain.ValuesNanos, 0, 10_000_000_000, "svc", periodNanos: 10_000_000_000);
            var profile = request.ResourceProfiles.Single().ScopeProfiles.Single().Profiles.Single();
            var shipped = profile.Samples.Single();
            var link = request.Dictionary.LinkTable[shipped.LinkIndex];

            Assert.Multiple(() =>
            {
                Assert.That(drain.ValuesNanos[0], Is.EqualTo(2_000_000), "nothing remembered, so it values at its own delta");
                Assert.That(drain.Samples[0].SpanId, Is.EqualTo(span), "shipped sample carries its own current span, never request A's");
                Assert.That(drain.Samples[0].Frames, Is.EqualTo(new[] { "Socket.ReceiveAsync()", "ThreadPool.Worker()" }));
                Assert.That(link.SpanId.ToByteArray().Last(), Is.EqualTo((byte)span), "the OTLP link is this request's own span, never request A's stale one");
            });
        }
    }
}
