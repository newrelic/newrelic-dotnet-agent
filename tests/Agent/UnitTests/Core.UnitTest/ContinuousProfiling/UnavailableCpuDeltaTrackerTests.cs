// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using NewRelic.Agent.Core.ContinuousProfiling;
using NUnit.Framework;

namespace NewRelic.Agent.Core.UnitTest.ContinuousProfiling;

[TestFixture]
public class UnavailableCpuDeltaTrackerTests
{
    private static readonly string[] Frames = { "App.Work()" };

    private static ManagedThreadSample Sample(long tid, long delta = -1, long stamp = 1, ThreadRunState runState = ThreadRunState.Running) =>
        new ManagedThreadSample("worker", tid, 0, 0, 0, Frames, false, new ThreadCpuSample(delta, runState, stamp));

    private static ManagedThreadSample[] Drain(params ManagedThreadSample[] samples) => samples;

    [Test]
    public void Track_a_single_steady_thread_warns_on_the_third_all_unknown_drain()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var first = tracker.Track(Drain(Sample(1)));
        var second = tracker.Track(Drain(Sample(1)));
        var third = tracker.Track(Drain(Sample(1)));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.False, "the first drain only sees the thread");
            Assert.That(second, Is.False, "one revisiting drain is below the threshold");
            Assert.That(third, Is.True);
            Assert.That(tracker.ConsecutiveUnavailableDrains, Is.EqualTo(3));
        });
    }

    [Test]
    public void Track_after_warning_keeps_counting_but_never_warns_again_this_session()
    {
        var tracker = new UnavailableCpuDeltaTracker();
        for (var i = 0; i < 3; i++)
            tracker.Track(Drain(Sample(1)));

        var later = Enumerable.Range(0, 5).Select(_ => tracker.Track(Drain(Sample(1)))).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(later, Has.All.False);
            Assert.That(tracker.ConsecutiveUnavailableDrains, Is.EqualTo(8));
        });
    }

    [Test]
    public void Track_drains_of_only_first_visits_never_warn()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var results = Enumerable.Range(0, 10).Select(i => tracker.Track(Drain(Sample(100 + i)))).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(results, Has.All.False);
            Assert.That(tracker.ConsecutiveUnavailableDrains, Is.EqualTo(10));
        });
    }

    [Test]
    public void Track_a_stamp_with_and_without_the_cpu_source_bit_is_the_same_thread()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var first = tracker.Track(Drain(Sample(1, stamp: 0x1234)));
        var second = tracker.Track(Drain(Sample(1, stamp: 0x1234 | ThreadCpuSample.StatFallbackStampBit)));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.False);
            Assert.That(second, Is.False);
            Assert.That(tracker.Track(Drain(Sample(1, stamp: 0x1234))), Is.True, "all three visits were the same thread, so the second revisiting drain warns");
        });
    }

    [Test]
    public void Track_stamps_differing_in_the_low_bits_are_different_threads()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var results = new[]
        {
            tracker.Track(Drain(Sample(1, stamp: 0x1234))),
            tracker.Track(Drain(Sample(1, stamp: 0x1235 | ThreadCpuSample.StatFallbackStampBit))),
            tracker.Track(Drain(Sample(1, stamp: 0x1236))),
        };

        Assert.That(results, Has.All.False, "every drain is a first visit of a distinct thread");
    }

    [Test]
    public void Track_a_repeat_within_one_drain_counts_as_a_revisit()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var first = tracker.Track(Drain(Sample(1), Sample(1)));
        var second = tracker.Track(Drain(Sample(1)));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.False);
            Assert.That(second, Is.True, "the in-drain repeat was the first revisiting drain, so this is the second");
        });
    }

    [Test]
    public void Track_the_same_os_thread_id_with_a_different_stamp_is_a_first_visit()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var results = new[]
        {
            tracker.Track(Drain(Sample(1, stamp: 1))),
            tracker.Track(Drain(Sample(1, stamp: 2))),
            tracker.Track(Drain(Sample(1, stamp: 3))),
        };

        Assert.That(results, Has.All.False, "a reused OS thread id (new stamp) is a different thread with no baseline yet");
    }

    [Test]
    public void Track_a_known_delta_resets_the_run_and_forgets_the_seen_threads()
    {
        var tracker = new UnavailableCpuDeltaTracker();
        tracker.Track(Drain(Sample(1)));
        tracker.Track(Drain(Sample(1))); // one revisiting drain

        var known = tracker.Track(Drain(Sample(1), Sample(2, delta: 5_000)));
        var countAfterKnown = tracker.ConsecutiveUnavailableDrains;
        var afterReset = new[] { tracker.Track(Drain(Sample(1))), tracker.Track(Drain(Sample(1))) };

        Assert.Multiple(() =>
        {
            Assert.That(known, Is.False);
            Assert.That(countAfterKnown, Is.EqualTo(0));
            Assert.That(afterReset, Has.All.False, "thread 1 is a first visit again and the revisit count restarted");
            Assert.That(tracker.ConsecutiveUnavailableDrains, Is.EqualTo(2));
        });
    }

    [Test]
    public void Track_a_zero_delta_counts_as_a_known_delta()
    {
        var tracker = new UnavailableCpuDeltaTracker();
        tracker.Track(Drain(Sample(1)));
        tracker.Track(Drain(Sample(1)));

        var zero = tracker.Track(Drain(Sample(1, delta: 0, runState: ThreadRunState.Waiting)));

        Assert.Multiple(() =>
        {
            Assert.That(zero, Is.False);
            Assert.That(tracker.ConsecutiveUnavailableDrains, Is.EqualTo(0), "only -1 means unknown; a measured idle thread is a real delta");
        });
    }

    [Test]
    public void Track_an_empty_drain_counts_as_all_unknown_without_a_revisit()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var result = tracker.Track(Drain());

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.False);
            Assert.That(tracker.ConsecutiveUnavailableDrains, Is.EqualTo(1));
        });
    }

    [Test]
    public void Track_past_the_seen_cap_adds_no_new_keys_but_held_keys_still_detect_a_revisit()
    {
        var tracker = new UnavailableCpuDeltaTracker();
        var overCap = Enumerable.Range(0, UnavailableCpuDeltaTracker.MaxSeenThreads + 1).Select(i => Sample(i)).ToArray();
        var notHeld = Sample(UnavailableCpuDeltaTracker.MaxSeenThreads);

        var fill = tracker.Track(overCap);
        var notHeldAgain = tracker.Track(Drain(notHeld));
        var heldFirst = tracker.Track(Drain(Sample(0)));
        var heldSecond = tracker.Track(Drain(Sample(0)));

        Assert.Multiple(() =>
        {
            Assert.That(fill, Is.False);
            Assert.That(notHeldAgain, Is.False, "the key past the cap was never added, so seeing it again is not a revisit");
            Assert.That(heldFirst, Is.False, "first revisiting drain");
            Assert.That(heldSecond, Is.True, "second revisiting drain reaches the threshold");
        });
    }

    [Test]
    public void Reset_clears_the_run_but_keeps_the_warn_once_latch()
    {
        var tracker = new UnavailableCpuDeltaTracker();
        for (var i = 0; i < 3; i++)
            tracker.Track(Drain(Sample(1)));

        tracker.Reset();
        var countAfterReset = tracker.ConsecutiveUnavailableDrains;
        var again = Enumerable.Range(0, 4).Select(_ => tracker.Track(Drain(Sample(1)))).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(countAfterReset, Is.EqualTo(0));
            Assert.That(again, Has.All.False, "the session already warned");
            Assert.That(tracker.ConsecutiveUnavailableDrains, Is.EqualTo(4));
        });
    }

    [Test]
    public void Reset_forgets_the_seen_threads()
    {
        var tracker = new UnavailableCpuDeltaTracker();
        tracker.Track(Drain(Sample(1)));
        tracker.Track(Drain(Sample(1))); // one revisiting drain

        tracker.Reset();
        var first = tracker.Track(Drain(Sample(1)));
        var second = tracker.Track(Drain(Sample(1)));
        var third = tracker.Track(Drain(Sample(1)));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.False, "thread 1 is a first visit again");
            Assert.That(second, Is.False, "the revisit count restarted");
            Assert.That(third, Is.True);
        });
    }

    [Test]
    public void ResetForNewSession_rearms_the_warning()
    {
        var tracker = new UnavailableCpuDeltaTracker();
        for (var i = 0; i < 3; i++)
            tracker.Track(Drain(Sample(1)));

        tracker.ResetForNewSession();
        var countAfterReset = tracker.ConsecutiveUnavailableDrains;
        var results = Enumerable.Range(0, 3).Select(_ => tracker.Track(Drain(Sample(1)))).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(countAfterReset, Is.EqualTo(0));
            Assert.That(results, Is.EqualTo(new[] { false, false, true }));
        });
    }

    [Test]
    public void DrainThreshold_and_MaxSeenThreads_have_the_documented_values()
    {
        Assert.Multiple(() =>
        {
            Assert.That(UnavailableCpuDeltaTracker.DrainThreshold, Is.EqualTo(2));
            Assert.That(UnavailableCpuDeltaTracker.MaxSeenThreads, Is.EqualTo(4096));
        });
    }

    [Test]
    public void Track_an_old_batch_version_warns_on_the_first_drain()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var result = tracker.Track(Drain(Sample(1)), BufferParser.MinBatchVersionWithCpuDeltas - 1);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True, "a stale wire version can never produce a delta, so there is nothing to wait for");
            Assert.That(tracker.WarningReason, Is.EqualTo(UnavailableCpuDeltaWarningReason.StaleProfilerVersion));
        });
    }

    [Test]
    public void Track_an_old_batch_version_warns_only_once_per_session()
    {
        var tracker = new UnavailableCpuDeltaTracker();
        var oldVersion = BufferParser.MinBatchVersionWithCpuDeltas - 1;

        var first = tracker.Track(Drain(Sample(1)), oldVersion);
        var subsequent = Enumerable.Range(0, 3).Select(_ => tracker.Track(Drain(Sample(1)), oldVersion)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.True);
            Assert.That(subsequent, Has.All.False);
        });
    }

    [Test]
    public void Track_a_current_batch_version_with_unknown_deltas_still_uses_the_revisit_rule()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var first = tracker.Track(Drain(Sample(1)), BufferParser.MinBatchVersionWithCpuDeltas);
        var second = tracker.Track(Drain(Sample(1)), BufferParser.MinBatchVersionWithCpuDeltas);
        var third = tracker.Track(Drain(Sample(1)), BufferParser.MinBatchVersionWithCpuDeltas);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.False, "the first drain only sees the thread");
            Assert.That(second, Is.False, "one revisiting drain is below the threshold");
            Assert.That(third, Is.True);
            Assert.That(tracker.WarningReason, Is.EqualTo(UnavailableCpuDeltaWarningReason.RuntimeCpuReadUnavailable));
        });
    }

    [Test]
    public void Track_a_current_batch_version_with_known_deltas_never_warns()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var results = Enumerable.Range(0, 5)
            .Select(_ => tracker.Track(Drain(Sample(1, delta: 5_000)), BufferParser.MinBatchVersionWithCpuDeltas))
            .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(results, Has.All.False);
            Assert.That(tracker.WarningReason, Is.EqualTo(UnavailableCpuDeltaWarningReason.None));
        });
    }

    [Test]
    public void Track_zero_batch_version_is_treated_as_current()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var first = tracker.Track(Drain(Sample(1)), 0);
        var second = tracker.Track(Drain(Sample(1)), 0);
        var third = tracker.Track(Drain(Sample(1)), 0);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.False);
            Assert.That(second, Is.False);
            Assert.That(third, Is.True, "an unknown (zero) batch version falls back to the revisit heuristic, not the version check");
        });
    }

    [Test]
    public void Track_without_a_version_argument_defaults_to_current_version_behavior()
    {
        var tracker = new UnavailableCpuDeltaTracker();

        var first = tracker.Track(Drain(Sample(1)));
        var second = tracker.Track(Drain(Sample(1)));
        var third = tracker.Track(Drain(Sample(1)));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.False);
            Assert.That(second, Is.False);
            Assert.That(third, Is.True);
        });
    }
}
