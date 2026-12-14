/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#include "stdafx.h"
#include "CppUnitTest.h"

#include <cstdint>
#include <unordered_map>
#include <utility>
#include <vector>

// The STDLOG/logging globals ContinuousProfiler.h pulls in via Logger.h are defined in exactly ONE TU
// per test binary (ContinuousProfilerLifecycleTest.cpp owns LOGGER_DEFINE_STDLOG). This TU only
// references them, so it must NOT define the macro again.
#include "../ContinuousProfiler/ContinuousProfiler.h"

using namespace Microsoft::VisualStudio::CppUnitTestFramework;

namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    // Tests for the cross-tick CPU baseline map merge/prune (ContinuousProfiler::MergeCpuBaselines and
    // CpuBaselinePruneHorizon).
    //
    // The hazard being guarded: EnrichCapturedThreads used to `_prevCpuSamples.swap(seenThisTick)` --
    // wholesale REPLACING the cross-tick baseline map with only the threads captured this tick. Once the
    // live thread set exceeded the capture capacity, PlanCaptureWindow rotates which threads are sampled
    // each tick, so a thread's baseline was evicted before its next visit -- and its next reading then had no
    // baseline (delta unknown) every time. At >~2x capacity that made every delta unknown. The fix MERGES this
    // tick's readings into the map (keeping rotated-out threads' baselines) and prunes only threads that
    // have gone unrefreshed past a full rotation cycle (i.e. are dead). These tests drive the pure
    // merge/prune directly; no live CLR needed.
    TEST_CLASS(CpuBaselineMergeTest)
    {
    private:
        using BaselineMap = std::unordered_map<DWORD, ContinuousProfiler::CpuBaseline>;
        using SeenList = std::vector<std::pair<DWORD, ContinuousProfiler::ThreadCpuSample>>;

        static ContinuousProfiler::ThreadCpuSample Sample(int64_t cpuNanos, uint64_t startStamp)
        {
            ContinuousProfiler::ThreadCpuSample sample;
            sample.CpuNanos = cpuNanos;
            sample.StartStamp = startStamp;
            return sample;
        }

        static bool Has(const BaselineMap& baselines, DWORD tid)
        {
            return baselines.find(tid) != baselines.end();
        }

    public:
        // The core anti-regression: a thread that is NOT captured for a tick (rotated out of the window)
        // must keep its baseline, so when it is revisited its CPU delta is still computed
        // against its own prior reading. Under the old swap-replace this baseline was gone and the revisit
        // had no baseline (delta -1). Models 5 live threads over a capacity of 2 (> 2x capacity, the regression zone).
        TEST_METHOD(baseline_survives_a_thread_rotating_out_of_the_capture_window)
        {
            const size_t threadCount = 5;
            const size_t capacity = 2;
            const uint64_t horizon = ContinuousProfiler::CpuBaselinePruneHorizon(threadCount, capacity);

            BaselineMap baselines;
            const DWORD tid = 100;
            const uint64_t stamp = 7;

            // Tick 1: thread 100 is in the window, first reading recorded.
            uint64_t tick = 1;
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { tid, Sample(1000, stamp) } }, tick, horizon);
            Assert::IsTrue(Has(baselines, tid), L"baseline must exist after the thread's first capture");

            // Ticks 2 and 3: thread 100 is rotated OUT (window covers other threads only). Its baseline
            // must be retained across both -- the swap-replace bug wiped it on the very next tick.
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { 200, Sample(50, 8) } }, ++tick, horizon);
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { 300, Sample(50, 9) } }, ++tick, horizon);
            Assert::IsTrue(Has(baselines, tid), L"baseline must survive the thread being rotated out for a full window");

            // Tick 4: thread 100 is revisited with a higher CPU total. Because its baseline survived, it is
            // delta covers every tick it missed. This is the assertion that fails under swap-replace.
            const auto prev = baselines.find(tid);
            const int64_t delta = ContinuousProfiler::ComputeCpuDeltaNanos(prev->second.Sample, Sample(1500, stamp));
            Assert::AreEqual(static_cast<int64_t>(500), delta, L"a revisited thread must get its delta against its retained baseline, spanning the ticks it missed");
        }

        // Memory bound: a thread that genuinely dies (never revisited) is pruned once it has gone
        // unrefreshed for the prune horizon, so the map does not accumulate dead tids without bound.
        TEST_METHOD(dead_thread_is_pruned_after_the_prune_horizon)
        {
            const size_t threadCount = 5;
            const size_t capacity = 2;
            const uint64_t horizon = ContinuousProfiler::CpuBaselinePruneHorizon(threadCount, capacity);

            BaselineMap baselines;
            const DWORD deadTid = 200;

            // Tick 1: thread 200 seen once, then never again (it exits).
            uint64_t tick = 1;
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { deadTid, Sample(500, 3) } }, tick, horizon);

            // Advance ticks with 200 absent. It must remain until its age reaches the horizon, then vanish.
            while (tick - 1 < horizon - 1)
            {
                ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { 999, Sample(1, 1) } }, ++tick, horizon);
                Assert::IsTrue(Has(baselines, deadTid), L"a not-yet-stale baseline must be retained (could just be rotated out)");
            }

            // One more tick pushes 200's age to == horizon -> pruned.
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { 999, Sample(1, 1) } }, ++tick, horizon);
            Assert::IsFalse(Has(baselines, deadTid), L"a baseline unrefreshed for the full horizon must be pruned as dead");
        }

        // A revisit refreshes LastSeenTick, so a still-live thread that is sampled every cycle is never
        // pruned no matter how long the process runs.
        TEST_METHOD(revisited_thread_is_never_pruned)
        {
            const size_t threadCount = 5;
            const size_t capacity = 2;
            const uint64_t horizon = ContinuousProfiler::CpuBaselinePruneHorizon(threadCount, capacity);

            BaselineMap baselines;
            const DWORD tid = 100;

            for (uint64_t tick = 1; tick <= horizon * 4; ++tick)
            {
                // Seen every other tick (models rotation), always within the horizon.
                SeenList seen;
                if (tick % 2 == 1)
                {
                    seen.emplace_back(tid, Sample(static_cast<int64_t>(tick) * 10, 7));
                }
                else
                {
                    seen.emplace_back(500, Sample(1, 1));
                }
                ContinuousProfiler::MergeCpuBaselines(baselines, seen, tick, horizon);
                Assert::IsTrue(Has(baselines, tid), L"a thread revisited within the horizon must never be pruned");
            }
        }

        // Latest reading wins on a revisit: merging overwrites the stored sample (and stamp), so a recycled
        // tid does not keep the dead holder's baseline once the new thread is captured. ComputeCpuDeltaNanos's stamp
        // check already blocks a cross-thread comparison on the transition tick; this confirms the map
        // itself then adopts the new thread's reading.
        TEST_METHOD(merge_overwrites_baseline_on_revisit)
        {
            const uint64_t horizon = ContinuousProfiler::CpuBaselinePruneHorizon(5, 2);

            BaselineMap baselines;
            const DWORD tid = 100;

            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { tid, Sample(1000, 7) } }, 1, horizon);
            // Same tid reappears with a DIFFERENT creation stamp -> the OS recycled it onto a new thread.
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { tid, Sample(20, 42) } }, 2, horizon);

            const auto stored = baselines.find(tid);
            Assert::IsTrue(stored != baselines.end());
            Assert::AreEqual(static_cast<int64_t>(20), stored->second.Sample.CpuNanos, L"stored reading must be the newest capture");
            Assert::AreEqual(static_cast<uint64_t>(42), stored->second.Sample.StartStamp, L"stored stamp must be the newest capture's");
        }

        // Guards the C++11/C++14 construction contract: CpuBaseline has default member initializers, so
        // brace construction with positional args (`CpuBaseline{ sample, tick }`) is only an aggregate-init
        // under C++14 -- under C++11 (the Linux glibc build) it requires the explicit ctor. This constructs it
        // that way to keep both build standards honest at compile time. (Root cause of a prior Linux-only build break: commit 4319676b9.)
        TEST_METHOD(cpu_baseline_constructs_from_positional_brace_init)
        {
            const ContinuousProfiler::ThreadCpuSample sample = Sample(1234, 56);
            const ContinuousProfiler::CpuBaseline baseline{ sample, 78 };

            Assert::AreEqual(static_cast<int64_t>(1234), baseline.Sample.CpuNanos);
            Assert::AreEqual(static_cast<uint64_t>(56), baseline.Sample.StartStamp);
            Assert::AreEqual(static_cast<uint64_t>(78), baseline.LastSeenTick);

            // Default construction must still work -- unordered_map::operator[] relies on it.
            const ContinuousProfiler::CpuBaseline defaulted{};
            Assert::AreEqual(static_cast<uint64_t>(0), defaulted.LastSeenTick);
        }

        // The prune horizon must cover a full rotation cycle (plus margin) so that a merely-rotated-out
        // thread is never mistaken for dead. Within capacity the cycle is one tick; on overflow it is
        // ceil(threadCount/capacity) ticks.
        TEST_METHOD(prune_horizon_covers_a_full_rotation_cycle)
        {
            // Within capacity: every thread is visited every tick -> cycle of 1, horizon 2*1+1.
            Assert::AreEqual(static_cast<uint64_t>(3), ContinuousProfiler::CpuBaselinePruneHorizon(8, 100));
            Assert::AreEqual(static_cast<uint64_t>(3), ContinuousProfiler::CpuBaselinePruneHorizon(100, 100));

            // Overflow: ceil(250/100) = 3 ticks per cycle -> horizon 2*3+1 = 7.
            Assert::AreEqual(static_cast<uint64_t>(7), ContinuousProfiler::CpuBaselinePruneHorizon(250, 100));

            // Non-multiple exercises the ceil: ceil(137/100) = 2 -> horizon 5.
            Assert::AreEqual(static_cast<uint64_t>(5), ContinuousProfiler::CpuBaselinePruneHorizon(137, 100));

            // Degenerate zero-capacity is treated as a one-tick cycle so stale entries still prune.
            Assert::AreEqual(static_cast<uint64_t>(3), ContinuousProfiler::CpuBaselinePruneHorizon(5, 0));
        }

        // ---- Reserve before the publish, commit after it (ReserveCpuBaselineSlots / CommitCpuBaselines) ----

        // Only the delivered readings (the first emittedReadingCount, in capture order) become baselines. An
        // undelivered reading leaves its thread's old baseline UNCHANGED (only kept alive), so the next delta
        // still spans the interval whose sample was lost.
        TEST_METHOD(commit_advances_only_delivered_readings)
        {
            const uint64_t horizon = ContinuousProfiler::CpuBaselinePruneHorizon(5, 2);
            BaselineMap baselines;
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { 1, Sample(1000, 7) }, { 2, Sample(1000, 8) } }, 1, horizon);

            const SeenList readings{ { 1, Sample(2000, 7) }, { 2, Sample(3000, 8) } };
            ContinuousProfiler::ReserveCpuBaselineSlots(baselines, readings);
            ContinuousProfiler::CommitCpuBaselines(baselines, readings, /*emittedReadingCount*/ 1, 2, horizon);

            Assert::AreEqual(int64_t{ 2000 }, baselines.find(1)->second.Sample.CpuNanos, L"delivered -> advanced");
            Assert::AreEqual(uint64_t{ 2 }, baselines.find(1)->second.LastSeenTick);
            Assert::AreEqual(int64_t{ 1000 }, baselines.find(2)->second.Sample.CpuNanos, L"undelivered -> old baseline kept");
            Assert::AreEqual(uint64_t{ 2 }, baselines.find(2)->second.LastSeenTick, L"undelivered -> kept alive");
            Assert::AreEqual(int64_t{ 2000 }, ContinuousProfiler::ComputeCpuDeltaNanos(baselines.find(2)->second.Sample, Sample(3000, 8)),
                L"the next delta covers the lost interval too");
        }

        // A dropped batch (nothing delivered): no baseline advances, and a thread seen for the first time gets
        // no baseline at all -- its reserved placeholder is dropped.
        TEST_METHOD(commit_with_nothing_delivered_keeps_old_baselines_and_drops_placeholders)
        {
            const uint64_t horizon = ContinuousProfiler::CpuBaselinePruneHorizon(5, 2);
            BaselineMap baselines;
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { 1, Sample(1000, 7) } }, 1, horizon);

            const SeenList readings{ { 1, Sample(2000, 7) }, { 9, Sample(500, 9) } };
            ContinuousProfiler::ReserveCpuBaselineSlots(baselines, readings);
            Assert::IsTrue(Has(baselines, 9), L"the reservation creates a slot for the new thread");
            Assert::IsTrue(ContinuousProfiler::IsCpuBaselinePlaceholder(baselines.find(9)->second));
            Assert::AreEqual(int64_t{ -1 }, ContinuousProfiler::ComputeCpuDeltaNanos(baselines.find(9)->second.Sample, Sample(500, 9)),
                L"a placeholder never yields a delta");

            ContinuousProfiler::CommitCpuBaselines(baselines, readings, 0, 2, horizon);
            Assert::AreEqual(int64_t{ 1000 }, baselines.find(1)->second.Sample.CpuNanos, L"nothing delivered -> unchanged");
            Assert::IsFalse(Has(baselines, 9), L"an unfilled placeholder is dropped");
        }

        // The reservation never disturbs an existing baseline, and a tid that is both delivered and undelivered
        // in one tick (two ThreadIDs sharing it) ends with the delivered reading.
        TEST_METHOD(reserve_keeps_existing_baselines_and_delivered_reading_wins)
        {
            const uint64_t horizon = ContinuousProfiler::CpuBaselinePruneHorizon(5, 2);
            BaselineMap baselines;
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { 4, Sample(1000, 7) } }, 1, horizon);

            const SeenList readings{ { 4, Sample(2500, 7) }, { 4, Sample(9999, 7) } };
            ContinuousProfiler::ReserveCpuBaselineSlots(baselines, readings);
            Assert::AreEqual(int64_t{ 1000 }, baselines.find(4)->second.Sample.CpuNanos, L"reservation leaves a real baseline alone");

            ContinuousProfiler::CommitCpuBaselines(baselines, readings, 1, 2, horizon);
            Assert::AreEqual(int64_t{ 2500 }, baselines.find(4)->second.Sample.CpuNanos, L"the delivered reading wins");
        }

        // A placeholder left behind by a tick abandoned between the reservation and the commit is pruned by the
        // next commit, whatever its age.
        TEST_METHOD(abandoned_placeholder_is_pruned_by_the_next_commit)
        {
            const uint64_t horizon = ContinuousProfiler::CpuBaselinePruneHorizon(5, 2);
            BaselineMap baselines;
            ContinuousProfiler::ReserveCpuBaselineSlots(baselines, SeenList{ { 3, Sample(100, 3) } });
            ContinuousProfiler::MergeCpuBaselines(baselines, SeenList{ { 5, Sample(100, 5) } }, 1, horizon);
            Assert::IsFalse(Has(baselines, 3));
            Assert::IsTrue(Has(baselines, 5));
        }
    };
}}}
