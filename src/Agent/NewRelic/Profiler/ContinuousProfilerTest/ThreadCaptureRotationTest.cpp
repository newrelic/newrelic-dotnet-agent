/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#include "stdafx.h"
#include "CppUnitTest.h"

#include <algorithm>
#include <cstdint>
#include <limits>
#include <set>
#include <vector>

// The STDLOG/logging globals ContinuousProfiler.h pulls in via Logger.h are defined in exactly ONE TU
// per test binary (ContinuousProfilerLifecycleTest.cpp owns LOGGER_DEFINE_STDLOG). This TU only
// references them, so it must NOT define the macro again.
#include "../ContinuousProfiler/ContinuousProfiler.h"

using namespace Microsoft::VisualStudio::CppUnitTestFramework;

namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    // Tests for the round-robin thread-capture window planner (ContinuousProfiler::PlanCaptureWindow).
    //
    // The hazard being guarded: a process with more live managed threads than the fixed capture-slot
    // count used to drop the SAME tail of threads on every tick, because EnumThreads returns stable CLR
    // ThreadStore order. That turned overflow into a permanent sampling blind spot. PlanCaptureWindow
    // advances the start offset by the visited count each tick so the drop rotates -- every thread is
    // sampled over successive ticks. These tests drive the pure arithmetic directly; no live CLR needed.
    TEST_CLASS(ThreadCaptureRotationTest)
    {
    private:
        // Simulate one tick's visited thread-list indices given a rotation offset, and report the offset
        // to carry into the next tick. Mirrors exactly what ProfileAllThreads does: visit
        // (start + i) % threadCount for i in [0, visitCount).
        static std::vector<size_t> VisitedIndices(size_t threadCount, size_t capacity, size_t& offset)
        {
            const auto window = ContinuousProfiler::PlanCaptureWindow(threadCount, capacity, offset);
            std::vector<size_t> indices;
            indices.reserve(window.visitCount);
            for (size_t i = 0; i < window.visitCount; ++i)
            {
                indices.push_back((window.start + i) % threadCount);
            }
            offset = window.nextOffset;
            return indices;
        }

    public:
        // When live threads fit within the slot capacity, every thread is visited and the start offset
        // does NOT drift across ticks (advancing by a full cycle is a no-op mod threadCount) -- an
        // under-capacity process must see zero rotation churn.
        TEST_METHOD(within_capacity_visits_all_threads_without_rotating)
        {
            const size_t threadCount = 8;
            const size_t capacity = 100;
            size_t offset = 0;

            for (int tick = 0; tick < 5; ++tick)
            {
                const auto visited = VisitedIndices(threadCount, capacity, offset);
                Assert::AreEqual(threadCount, visited.size(), L"every thread must be visited when they fit");
                Assert::AreEqual(static_cast<size_t>(0), visited.front(), L"start must stay at 0 with no overflow");
                // Confirms full, in-order coverage each tick.
                for (size_t i = 0; i < threadCount; ++i)
                {
                    Assert::AreEqual(i, visited[i], L"within-capacity ticks visit indices 0..N-1 in order");
                }
            }
        }

        // capacity == threadCount is the boundary of the within-capacity case: still no overflow, no
        // rotation, full coverage.
        TEST_METHOD(capacity_equal_to_thread_count_visits_all)
        {
            const size_t threadCount = 100;
            size_t offset = 0;
            const auto visited = VisitedIndices(threadCount, /*capacity*/ 100, offset);
            Assert::AreEqual(threadCount, visited.size());
            Assert::AreEqual(threadCount, offset, L"offset advances by a full cycle == threadCount");
        }

        // The core anti-regression: with more threads than slots, consecutive ticks must visit DIFFERENT
        // windows. The old from-index-0 logic visited the same 0..capacity-1 set every tick (permanent
        // blind spot); rotation must break that.
        TEST_METHOD(overflow_rotates_window_across_consecutive_ticks)
        {
            const size_t threadCount = 250;
            const size_t capacity = 100;
            size_t offset = 0;

            const auto tick0 = VisitedIndices(threadCount, capacity, offset);
            const auto tick1 = VisitedIndices(threadCount, capacity, offset);
            const auto tick2 = VisitedIndices(threadCount, capacity, offset);

            Assert::AreEqual(capacity, tick0.size(), L"an overflow tick visits exactly capacity threads");
            Assert::AreEqual(capacity, tick1.size());
            Assert::AreEqual(capacity, tick2.size());

            // Different starting index each tick -> a different dropped subset each tick.
            Assert::AreEqual(static_cast<size_t>(0), tick0.front());
            Assert::AreEqual(static_cast<size_t>(100), tick1.front());
            Assert::AreEqual(static_cast<size_t>(200), tick2.front());

            const std::set<size_t> set0(tick0.begin(), tick0.end());
            const std::set<size_t> set1(tick1.begin(), tick1.end());
            Assert::IsFalse(set0 == set1, L"consecutive overflow ticks must not sample the identical thread set");
        }

        // Fairness: over enough ticks every thread is sampled at least once -- no permanent blind spot.
        // threadCount not a multiple of capacity exercises the wrap-around path.
        TEST_METHOD(overflow_covers_every_thread_over_successive_ticks)
        {
            const size_t threadCount = 250;
            const size_t capacity = 100;
            size_t offset = 0;

            std::set<size_t> covered;
            // ceil(250/100) = 3 ticks are sufficient given the contiguous advancing window; run a few
            // extra to be robust to the wrap alignment.
            for (int tick = 0; tick < 5 && covered.size() < threadCount; ++tick)
            {
                const auto visited = VisitedIndices(threadCount, capacity, offset);
                covered.insert(visited.begin(), visited.end());
            }

            Assert::AreEqual(threadCount, covered.size(), L"every thread index must be sampled over successive ticks");
        }

        // Every visited index this tick must be in range and unique -- the wrap-around must never revisit
        // a thread within a single tick nor produce an out-of-range index.
        TEST_METHOD(a_single_tick_visits_unique_in_range_indices)
        {
            const size_t threadCount = 137; // prime-ish, forces wrap misalignment across ticks
            const size_t capacity = 100;
            size_t offset = 0;

            for (int tick = 0; tick < 10; ++tick)
            {
                const auto visited = VisitedIndices(threadCount, capacity, offset);
                std::set<size_t> unique(visited.begin(), visited.end());
                Assert::AreEqual(visited.size(), unique.size(), L"no thread visited twice in one tick");
                for (const auto idx : visited)
                {
                    Assert::IsTrue(idx < threadCount, L"visited index must be within the thread list");
                }
            }
        }

        // A tick that sees no live threads is a safe no-op: nothing visited, offset unchanged (so a
        // transient zero-thread enumeration can't perturb the rotation).
        TEST_METHOD(zero_threads_is_a_safe_noop)
        {
            size_t offset = 42;
            const auto window = ContinuousProfiler::PlanCaptureWindow(/*threadCount*/ 0, /*capacity*/ 100, offset);
            Assert::AreEqual(static_cast<size_t>(0), window.visitCount, L"no threads to visit");
            Assert::AreEqual(static_cast<size_t>(42), window.nextOffset, L"offset must be preserved on an empty tick");
        }

        // A huge accumulated offset (as would build up over a long-lived process) still maps to a valid
        // in-range start via the modulo -- unbounded growth is harmless by design.
        TEST_METHOD(large_accumulated_offset_stays_in_range)
        {
            const size_t threadCount = 137;
            const size_t capacity = 100;
            // Near SIZE_MAX so the modulo reduction is exercised close to the accumulator's wrap point;
            // width-portable (x86 size_t is 32-bit) unlike a fixed large shift.
            size_t offset = SIZE_MAX - 5;

            const auto window = ContinuousProfiler::PlanCaptureWindow(threadCount, capacity, offset);
            Assert::IsTrue(window.start < threadCount, L"start must be reduced into range regardless of offset size");
            Assert::AreEqual(capacity, window.visitCount);
        }

        // ---- PlanVisits: least-recently-visited capture selection over the walk list. ----

        // Walk-list indices PlanVisits' plan visits, computed through the SAME SelectsWalkEntry rule that both
        // ProfileAllThreads and ClassifyWalkOnCpuUnderSuspend use (so this helper can never drift from the product
        // code it models). ProfileAllThreads also stops after min(size, capacity) visits; pass `stopAfter` to
        // model that cap (default: uncapped, the plan alone).
        static std::vector<size_t> PlannedIndices(const std::vector<uint64_t>& ticks, ContinuousProfiler::VisitPlan plan,
            size_t stopAfter = static_cast<size_t>(-1))
        {
            std::vector<size_t> visited;
            size_t tiesLeft = plan.tieQuota;
            for (size_t i = 0; i < ticks.size() && visited.size() < stopAfter; ++i)
            {
                if (ContinuousProfiler::SelectsWalkEntry(ticks[i], plan.threshold, tiesLeft))
                {
                    visited.push_back(i);
                }
            }
            return visited;
        }

        static ContinuousProfiler::VisitPlan Plan(const std::vector<uint64_t>& ticks, size_t capacity)
        {
            std::vector<uint64_t> visitScratch;
            visitScratch.reserve(ticks.size());
            return ContinuousProfiler::PlanVisits(ticks, capacity, visitScratch);
        }

        TEST_METHOD(plan_visits_under_capacity_visits_everything)
        {
            const std::vector<uint64_t> ticks{ 3, 1, 2 };
            const auto plan = Plan(ticks, 5);
            Assert::IsTrue((std::numeric_limits<uint64_t>::max)() == plan.threshold);
            Assert::AreEqual(size_t{ 3 }, plan.tieQuota);
            Assert::IsTrue(std::vector<size_t>{ 0, 1, 2 } == PlannedIndices(ticks, plan));
        }

        TEST_METHOD(plan_visits_picks_the_least_recently_visited)
        {
            const std::vector<uint64_t> ticks{ 5, 1, 3, 1, 9 };
            const auto plan = Plan(ticks, 2);
            Assert::AreEqual(uint64_t{ 1 }, plan.threshold);
            Assert::AreEqual(size_t{ 2 }, plan.tieQuota);
            Assert::IsTrue(std::vector<size_t>{ 1, 3 } == PlannedIndices(ticks, plan));
        }

        TEST_METHOD(plan_visits_splits_ties_by_quota)
        {
            const std::vector<uint64_t> ticks{ 2, 2, 2, 7 };
            const auto plan = Plan(ticks, 2);
            Assert::AreEqual(uint64_t{ 2 }, plan.threshold);
            Assert::AreEqual(size_t{ 2 }, plan.tieQuota);
            Assert::IsTrue(std::vector<size_t>{ 0, 1 } == PlannedIndices(ticks, plan), L"ties are taken in walk order");
        }

        TEST_METHOD(plan_visits_never_visited_threads_come_first)
        {
            const std::vector<uint64_t> ticks{ 4, 0, 6, 0 };
            const auto plan = Plan(ticks, 3);
            Assert::AreEqual(uint64_t{ 4 }, plan.threshold);
            Assert::AreEqual(size_t{ 1 }, plan.tieQuota);
            Assert::IsTrue(std::vector<size_t>{ 0, 1, 3 } == PlannedIndices(ticks, plan));
        }

        TEST_METHOD(plan_visits_zero_capacity_visits_nothing)
        {
            const std::vector<uint64_t> ticks{ 3, 0, 2 };
            const auto plan = Plan(ticks, 0);
            Assert::AreEqual(uint64_t{ 0 }, plan.threshold, L"no tick is below the threshold");
            Assert::AreEqual(size_t{ 0 }, plan.tieQuota);
            Assert::IsTrue(PlannedIndices(ticks, plan).empty());
        }

        // Exactly min(size, capacity) indices are visited for every capacity, and the scratch buffer is reused
        // without growing.
        TEST_METHOD(plan_visits_always_visits_min_of_size_and_capacity)
        {
            const std::vector<uint64_t> ticks{ 7, 3, 3, 0, 9, 3, 0, 5, 7, 1 };
            std::vector<uint64_t> visitScratch;
            visitScratch.reserve(ticks.size());
            const auto reserved = visitScratch.capacity();
            for (size_t capacity = 0; capacity <= ticks.size() + 2; ++capacity)
            {
                const auto plan = ContinuousProfiler::PlanVisits(ticks, capacity, visitScratch);
                const auto visited = PlannedIndices(ticks, plan);
                Assert::AreEqual(capacity < ticks.size() ? capacity : ticks.size(), visited.size());
                // Every visited tick is <= every unvisited tick (least recently visited first).
                for (const size_t v : visited)
                {
                    for (size_t i = 0; i < ticks.size(); ++i)
                    {
                        if (std::find(visited.begin(), visited.end(), i) == visited.end())
                        {
                            Assert::IsTrue(ticks[v] <= ticks[i]);
                        }
                    }
                }
                Assert::AreEqual(reserved, visitScratch.capacity(), L"scratch never reallocates");
            }
        }

        // A visitScratch buffer too small for the walk list (never in production: ReserveWalkBuffers sizes it) must not
        // allocate (PlanVisits runs under suspend, from PrepareWalkList): the plan degrades to walk order, and
        // ProfileAllThreads' min(size, capacity) visit cap takes the first `capacity` entries.
        TEST_METHOD(plan_visits_short_scratch_falls_back_to_walk_order_without_allocating)
        {
            const std::vector<uint64_t> ticks{ 5, 1, 3, 1, 9 };
            std::vector<uint64_t> visitScratch;
            const auto plan = ContinuousProfiler::PlanVisits(ticks, 2, visitScratch);
            Assert::AreEqual(size_t{ 0 }, visitScratch.capacity(), L"no allocation");
            Assert::IsTrue(std::vector<size_t>{ 0, 1 } == PlannedIndices(ticks, plan, 2));
        }

        // ---- SelectsWalkEntry: the single rule shared by the stack-walk pass (ProfileAllThreads) and the
        //      under-suspend counter-read pass (ClassifyWalkOnCpuUnderSuspend). ----

        // Entries strictly below the threshold are always taken, entries above never, and ties are consumed in
        // walk order until the quota is spent -- so the two passes, iterating the same walk list with a tiesLeft
        // seeded from the same plan, visit the byte-identical set.
        TEST_METHOD(selects_walk_entry_below_above_and_tie_quota)
        {
            size_t tiesLeft = 2;
            const uint64_t threshold = 5;
            Assert::IsTrue(ContinuousProfiler::SelectsWalkEntry(4, threshold, tiesLeft), L"below threshold: always taken");
            Assert::AreEqual(size_t{ 2 }, tiesLeft, L"a below-threshold entry does not consume the tie quota");
            Assert::IsFalse(ContinuousProfiler::SelectsWalkEntry(6, threshold, tiesLeft), L"above threshold: never taken");
            Assert::AreEqual(size_t{ 2 }, tiesLeft);
            Assert::IsTrue(ContinuousProfiler::SelectsWalkEntry(5, threshold, tiesLeft), L"first tie taken");
            Assert::AreEqual(size_t{ 1 }, tiesLeft);
            Assert::IsTrue(ContinuousProfiler::SelectsWalkEntry(5, threshold, tiesLeft), L"second tie taken");
            Assert::AreEqual(size_t{ 0 }, tiesLeft);
            Assert::IsFalse(ContinuousProfiler::SelectsWalkEntry(5, threshold, tiesLeft), L"quota spent: further ties dropped");
        }

        // Driving SelectsWalkEntry over a walk list with a plan produces exactly min(size, capacity) selected
        // entries, identical to what PlannedIndices computes -- and a SECOND independent pass over the same list
        // with a freshly seeded tiesLeft selects the identical set (the classify pass vs the walk pass).
        TEST_METHOD(selects_walk_entry_two_passes_pick_identical_set_including_ties)
        {
            const std::vector<uint64_t> ticks{ 7, 3, 3, 0, 9, 3, 0, 5, 7, 1 };
            const size_t capacity = 6;
            const auto plan = Plan(ticks, capacity);

            auto runPass = [&]() {
                std::vector<size_t> selected;
                size_t tiesLeft = plan.tieQuota;
                for (size_t i = 0; i < ticks.size(); ++i)
                {
                    if (ContinuousProfiler::SelectsWalkEntry(ticks[i], plan.threshold, tiesLeft))
                    {
                        selected.push_back(i);
                    }
                }
                return selected;
            };

            const auto walkPass = runPass();   // ProfileAllThreads order
            const auto classifyPass = runPass(); // ClassifyWalkOnCpuUnderSuspend order
            Assert::AreEqual(capacity, walkPass.size(), L"exactly min(size, capacity) entries selected");
            Assert::IsTrue(walkPass == classifyPass, L"both passes select the byte-identical set");
            Assert::IsTrue(walkPass == PlannedIndices(ticks, plan), L"and it matches the plan");
        }

        // Skip-idle: a skipped thread's baseline is kept alive (LastSeenTick refreshed) but its CPU reading is
        // NOT replaced, so its next visit's delta covers every tick it spent skipped. Unknown tids are ignored.
        TEST_METHOD(touch_cpu_baselines_refreshes_tick_without_changing_sample)
        {
            std::unordered_map<DWORD, ContinuousProfiler::CpuBaseline> baselines;
            ContinuousProfiler::ThreadCpuSample sample;
            sample.CpuNanos = 5000;
            sample.StartStamp = 42;
            baselines[7] = ContinuousProfiler::CpuBaseline(sample, 3);
            baselines[9] = ContinuousProfiler::CpuBaseline(sample, 3);

            ContinuousProfiler::TouchCpuBaselines(baselines, { 7, 1234 }, 10);

            Assert::AreEqual(uint64_t{ 10 }, baselines[7].LastSeenTick, L"skipped thread's baseline is kept alive");
            Assert::AreEqual(int64_t{ 5000 }, baselines[7].Sample.CpuNanos, L"its CPU reading is unchanged");
            Assert::AreEqual(uint64_t{ 42 }, baselines[7].Sample.StartStamp);
            Assert::AreEqual(uint64_t{ 3 }, baselines[9].LastSeenTick, L"threads not skipped are untouched");
            Assert::AreEqual(size_t{ 2 }, baselines.size(), L"an unknown tid is not inserted");

            // Kept alive -> survives a merge whose prune horizon would otherwise evict it.
            ContinuousProfiler::MergeCpuBaselines(baselines, {}, 10, 5);
            Assert::AreEqual(size_t{ 1 }, baselines.count(7));
            Assert::AreEqual(size_t{ 0 }, baselines.count(9), L"an untouched stale baseline is still pruned");
        }
    };
}}}
