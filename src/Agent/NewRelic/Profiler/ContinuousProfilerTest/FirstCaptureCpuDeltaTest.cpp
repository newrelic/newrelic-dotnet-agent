/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#include "stdafx.h"
#include "CppUnitTest.h"

#include <algorithm>
#include <cstdint>
#include <limits>
#include <string>
#include <utility>
#include <vector>

// Logger globals are defined in ContinuousProfilerLifecycleTest.cpp (LOGGER_DEFINE_STDLOG); this TU only
// references them, so it must NOT define the macro again.
#include "../ContinuousProfiler/ContinuousProfiler.h"
#include "RichStubCorProfilerInfo4.h"

using namespace Microsoft::VisualStudio::CppUnitTestFramework;

namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    // First-capture CPU recovery: credit the CPU a thread burned before its FIRST capture. A thread with no baseline whose creation
    // stamp is at/after the session-start reference ships its whole since-creation CPU (clamped to the session's
    // elapsed time); a thread older than the session, a failed/zero stamp, or no reference keeps the safe -1.
    //
    // On this Windows test host the reference and creation stamps are FILETIME 100-ns ticks, so the session
    // elapsed (ns) = (now - reference) * 100. The reference and "now" are driven through the test seams, and the
    // per-thread CPU reading (cumulative + creation stamp) through SetCpuSampleReaderForTesting.
    namespace
    {
        std::vector<ThreadSnapshotScript> OneThread(DWORD osTid)
        {
            ThreadSnapshotScript s{};
            s.Thread = static_cast<ThreadID>(osTid); // GetThreadInfo maps ThreadID -> this OS tid 1:1
            s.Frames = { static_cast<FunctionID>(4000) };
            return { s };
        }

        void Tick(ContinuousProfiler& profiler)
        {
            profiler.CaptureOnceForTesting();
            std::vector<unsigned char> drain(4 * 1024 * 1024, 0);
            while (profiler.ReadThreadSamples(static_cast<int32_t>(drain.size()), drain.data()) > 0)
            {
            }
        }

        int64_t DeltaOf(const ContinuousProfiler& profiler, DWORD tid)
        {
            const auto tids = profiler.CapturedOsThreadIdsForTesting();
            const auto deltas = profiler.CapturedCpuDeltasForTesting();
            for (size_t i = 0; i < tids.size(); ++i)
            {
                if (tids[i] == tid)
                {
                    return deltas[i];
                }
            }
            Assert::Fail(L"thread not captured");
            return -999;
        }

        // A CPU-sample seam whose scripted cumulative total and creation stamp the test controls per tick.
        struct ScriptedCpu
        {
            int64_t Cpu{ 0 };
            uint64_t Stamp{ 0 };

            ContinuousProfiler::ThreadCpuSample operator()(DWORD) const
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.CpuNanos = Cpu;
                s.StartStamp = Stamp;
                return s;
            }
        };
    }

    TEST_CLASS(FirstCaptureCpuDeltaTest)
    {
    public:
        // ---- Pure decision: CreationStampIdentity (source-tag mask) ----

        TEST_METHOD(creation_stamp_identity_masks_only_the_source_bit)
        {
            Assert::AreEqual(uint64_t{ 2000 }, ContinuousProfiler::CreationStampIdentity(2000), L"untagged stamp unchanged");
            Assert::AreEqual(uint64_t{ 2000 }, ContinuousProfiler::CreationStampIdentity(2000 | StatFallbackStampBit),
                L"stat-fallback tag masked off");
            Assert::AreEqual(uint64_t{ 0 }, ContinuousProfiler::CreationStampIdentity(0));
            Assert::AreEqual(uint64_t{ 0 }, ContinuousProfiler::CreationStampIdentity(StatFallbackStampBit), L"tag-only -> 0");
        }

        // ---- Pure decision: FirstCaptureCpuDeltaNanos (the clamp) ----

        TEST_METHOD(first_capture_delta_after_reference_is_cumulative)
        {
            Assert::AreEqual(int64_t{ 5000 }, ContinuousProfiler::FirstCaptureCpuDeltaNanos(5000, /*createdAfter*/ true, /*elapsed*/ 1000000));
        }

        TEST_METHOD(first_capture_delta_clamped_to_elapsed)
        {
            Assert::AreEqual(int64_t{ 10000 }, ContinuousProfiler::FirstCaptureCpuDeltaNanos(50000, true, 10000),
                L"cannot have burned more CPU than the session has existed");
            Assert::AreEqual(int64_t{ 10000 }, ContinuousProfiler::FirstCaptureCpuDeltaNanos(10000, true, 10000),
                L"equal is not clamped away");
        }

        TEST_METHOD(first_capture_delta_before_reference_is_unknown)
        {
            Assert::AreEqual(int64_t{ -1 }, ContinuousProfiler::FirstCaptureCpuDeltaNanos(5000, /*createdAfter*/ false, 1000000));
        }

        TEST_METHOD(first_capture_delta_unavailable_reading_is_unknown)
        {
            Assert::AreEqual(int64_t{ -1 }, ContinuousProfiler::FirstCaptureCpuDeltaNanos(-1, true, 1000000));
        }

        TEST_METHOD(first_capture_delta_unknown_elapsed_skips_clamp)
        {
            // elapsed < 0 models "now unavailable": keep the cumulative reading rather than clamping to nonsense.
            Assert::AreEqual(int64_t{ 5000 }, ContinuousProfiler::FirstCaptureCpuDeltaNanos(5000, true, -1));
        }

        // ---- Capture-path behaviour through the real EnrichCapturedThreads ----

        TEST_METHOD(new_thread_after_reference_ships_cumulative)
        {
            ScriptableSuspendResumeCorProfilerInfo cor; // must outlive the profiler
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, /*isCoreClr*/ true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; }); // run state not under test
            ScriptedCpu cpu{ 5000, 2000 };
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);   // session started at 1000
            profiler.SetNowReferenceForTesting(1000000);          // elapsed huge -> no clamp

            Tick(profiler);
            Assert::AreEqual(int64_t{ 5000 }, DeltaOf(profiler, 1), L"created after the session -> whole cumulative CPU");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        TEST_METHOD(new_thread_cumulative_is_clamped_to_session_elapsed)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            ScriptedCpu cpu{ 50000, 2000 };
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1100); // elapsed = (1100-1000)*100 = 10000 ns < cumulative

            Tick(profiler);
            Assert::AreEqual(int64_t{ 10000 }, DeltaOf(profiler, 1), L"clamped to the session's elapsed time");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        TEST_METHOD(thread_created_before_reference_is_unknown)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            ScriptedCpu cpu{ 5000, 2000 }; // created at 2000, before the 5000 reference
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(5000);
            profiler.SetNowReferenceForTesting(6000);

            Tick(profiler);
            Assert::AreEqual(int64_t{ -1 }, DeltaOf(profiler, 1), L"older than the session -> no first delta");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        TEST_METHOD(zero_stamp_is_unknown)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            ScriptedCpu cpu{ 5000, 0 }; // stamp 0 = failed creation-stamp read
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000);

            Tick(profiler);
            Assert::AreEqual(int64_t{ -1 }, DeltaOf(profiler, 1), L"unknown creation stamp -> safe -1");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        TEST_METHOD(no_reference_is_unknown)
        {
            // CaptureOnceForTesting never runs StartLocked, so without the seed the reference stays 0 -> -1.
            // This is why every existing capture test still sees first-visit -1.
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            ScriptedCpu cpu{ 5000, 2000 };
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetNowReferenceForTesting(1000000); // reference left at 0

            Assert::AreEqual(uint64_t{ 0 }, profiler.SessionStartReferenceForTesting());
            Tick(profiler);
            Assert::AreEqual(int64_t{ -1 }, DeltaOf(profiler, 1), L"no session reference -> -1");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        TEST_METHOD(tagged_stamp_is_compared_with_the_source_bit_masked)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            // Linux stat-fallback stamp: the real creation time 2000 is BELOW the 5000 reference. Only correct if
            // the tag bit is masked before comparing -- unmasked, the stamp is ~2^63 and would read "after".
            ScriptedCpu cpu{ 5000, 2000 | StatFallbackStampBit };
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(5000);
            profiler.SetNowReferenceForTesting(6000);

            Tick(profiler);
            Assert::AreEqual(int64_t{ -1 }, DeltaOf(profiler, 1), L"masked stamp 2000 < 5000 -> before -> -1");

            // And a tagged stamp genuinely after the reference still ships cumulative.
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000);
            cor.SetScripts(OneThread(3));
            cpu = ScriptedCpu{ 7000, 2000 | StatFallbackStampBit };
            Tick(profiler);
            Assert::AreEqual(int64_t{ 7000 }, DeltaOf(profiler, 3), L"masked stamp 2000 >= 1000 -> after -> cumulative");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        TEST_METHOD(reused_tid_with_new_stamp_after_reference_ships_cumulative)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            ScriptedCpu cpu{ 5000, 2000 };
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000);

            Tick(profiler);
            Assert::AreEqual(int64_t{ 5000 }, DeltaOf(profiler, 1), L"first thread on the tid");

            // The SAME tid is reused by a NEW thread (different creation stamp, also after the reference). The
            // stale baseline's stamp differs, so ComputeCpuDeltaNanos rejects it and the first-capture rule
            // applies to the new thread -- not a bogus delta against the dead thread's total.
            cpu = ScriptedCpu{ 3000, 7000 };
            Tick(profiler);
            Assert::AreEqual(int64_t{ 3000 }, DeltaOf(profiler, 1), L"reused tid, new stamp -> the new thread's cumulative");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        TEST_METHOD(session_restart_recaptures_reference_so_a_between_sessions_thread_is_before)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            ScriptedCpu cpu{ 5000, 2000 }; // thread created at 2000
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });

            // Session 1 started at 1000: the thread (created at 2000) is after it -> cumulative.
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 5000 }, DeltaOf(profiler, 1));

            // Stop drops the baselines AND the session reference.
            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(uint64_t{ 0 }, profiler.SessionStartReferenceForTesting(), L"Stop clears the reference");

            // Session 2 started at 3000: the same thread (still created at 2000) is now BEFORE it -> -1. Its
            // pause-time CPU must not be re-credited across the restart.
            profiler.SetSessionStartReferenceForTesting(3000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ -1 }, DeltaOf(profiler, 1), L"created before the restarted session -> -1");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // A source switch (schedstat <-> stat fallback) on the SAME thread flips only StatFallbackStampBit, so
        // the raw stamps differ and ComputeCpuDeltaNanos returns -1 -- but the thread already shipped CPU under
        // this baseline, so it must NOT re-ship via the first-capture path. Same creation identity -> stays -1.
        TEST_METHOD(source_switch_same_identity_does_not_reship)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(OneThread(1));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            ScriptedCpu cpu{ 5000, 2000 }; // schedstat-sourced stamp (untagged)
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000);

            Tick(profiler);
            Assert::AreEqual(int64_t{ 5000 }, DeltaOf(profiler, 1), L"first capture ships cumulative");

            // The SAME thread, now read via the stat fallback: identity 2000 unchanged, only the source tag added.
            cpu = ScriptedCpu{ 8000, 2000 | StatFallbackStampBit };
            Tick(profiler);
            Assert::AreEqual(int64_t{ -1 }, DeltaOf(profiler, 1), L"source switch is not a new thread -> no re-ship");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // A busy thread older than the capture capacity can have its CPU baseline pruned by visit age while it
        // stays alive (sustained >100 new threads/tick). On its next visit there is no baseline, but the tid
        // cache (pruned by enumeration, not visit age) still remembers it -> its whole lifetime must NOT be
        // re-shipped. Here one OLD thread is kept enumerated but perpetually deferred behind 100 fresh
        // never-visited threads each tick until its baseline ages out, then revisited alone.
        TEST_METHOD(pruned_live_thread_revisited_is_not_cumulative)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            // Busy (advancing) CPU so nothing is idle-skipped; distinct stamps per tid, all after the reference.
            int64_t clock = 0;
            profiler.SetCpuSampleReaderForTesting([&clock](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = 2000 + tid;
                s.CpuNanos = (clock += 1000);
                return s;
            });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000000); // elapsed huge -> clamp never interferes

            const DWORD oldTid = 1;
            auto withFresh = [oldTid](DWORD freshBase)
            {
                std::vector<ThreadSnapshotScript> v;
                ThreadSnapshotScript o{}; o.Thread = static_cast<ThreadID>(oldTid); o.Frames = { 4000 };
                v.push_back(o);
                for (size_t i = 0; i < 100; ++i) // exactly fill the 100 capture slots with never-visited threads
                {
                    ThreadSnapshotScript s{}; s.Thread = static_cast<ThreadID>(freshBase + i);
                    s.Frames = { static_cast<FunctionID>(5000 + i) };
                    v.push_back(s);
                }
                return v;
            };

            // Tick 1: OLD alone -> captured; baseline + tid-cache entry (with its creation stamp) established.
            cor.SetScripts(OneThread(oldTid));
            Tick(profiler);
            Assert::IsTrue(DeltaOf(profiler, oldTid) >= 0, L"OLD shipped CPU on its first capture");

            // Ticks 2..7: OLD stays enumerated but is always deferred behind 100 fresh never-visited threads
            // (distinct each tick), so its baseline ages past CpuBaselinePruneHorizon(101, 100) == 5 and is pruned.
            for (int tick = 2; tick <= 7; ++tick)
            {
                cor.SetScripts(withFresh(static_cast<DWORD>(100000 + tick * 1000)));
                Tick(profiler);
                const auto tids = profiler.CapturedOsThreadIdsForTesting();
                Assert::IsTrue(std::find(tids.begin(), tids.end(), oldTid) == tids.end(), L"OLD is deferred, never captured");
            }

            // Tick 8: OLD alone again -> revisited with no baseline, but still the same live thread. Must be -1,
            // NOT its re-shipped lifetime CPU.
            cor.SetScripts(OneThread(oldTid));
            Tick(profiler);
            Assert::AreEqual(size_t{ 1 }, profiler.CapturedCountForTesting());
            Assert::AreEqual(int64_t{ -1 }, DeltaOf(profiler, oldTid), L"pruned-but-live revisit must not re-ship cumulative");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // StartLocked captures a non-zero reference (via the now seam here), and Stop/Shutdown clear it.
        TEST_METHOD(start_captures_reference_stop_clears_it)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts({}); // no threads: the worker's captures are trivial
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetNowReferenceForTesting(123456);

            Assert::AreEqual(uint64_t{ 0 }, profiler.SessionStartReferenceForTesting(), L"not captured before start");
            Assert::AreEqual(S_OK, profiler.Start(600000)); // long interval: the worker sleeps after one capture
            Assert::AreEqual(uint64_t{ 123456 }, profiler.SessionStartReferenceForTesting(), L"start captures the reference");
            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(uint64_t{ 0 }, profiler.SessionStartReferenceForTesting(), L"stop clears it");

            profiler.Shutdown();
        }

        // A Start() on an already-active session keeps the reference (the CPU baselines are kept across it, so
        // moving the reference would re-classify threads already accounted against it). Only a start from
        // inactive -- including after Stop -- captures a new one.
        TEST_METHOD(start_while_active_keeps_reference)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts({}); // no threads: the worker's captures are trivial
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);

            profiler.SetNowReferenceForTesting(123456);
            Assert::AreEqual(S_OK, profiler.Start(600000));
            Assert::AreEqual(uint64_t{ 123456 }, profiler.SessionStartReferenceForTesting());

            profiler.SetNowReferenceForTesting(999999);
            Assert::AreEqual(S_OK, profiler.Start(600000)); // already active (e.g. an interval retune)
            Assert::AreEqual(uint64_t{ 123456 }, profiler.SessionStartReferenceForTesting(), L"a start while active keeps the reference");

            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(S_OK, profiler.Start(600000));
            Assert::AreEqual(uint64_t{ 999999 }, profiler.SessionStartReferenceForTesting(), L"a start from inactive captures a new one");

            profiler.Shutdown();
        }
    };

    // CPU of samples that never reach the reader. A batch dropped because both sample buffers are full, or a
    // sample cut by the encode-buffer truncation, never delivers its CPU delta -- so its thread's baseline must
    // NOT advance: the next delivered sample's delta then includes the lost interval. A thread whose first
    // sample was lost still gets its first-capture credit later, exactly once.
    TEST_CLASS(UndeliveredSampleCpuTest)
    {
    private:
        // Per-tid scripted cumulative CPU with a fixed creation stamp.
        struct PerTidCpu
        {
            std::vector<std::pair<DWORD, int64_t>> Cpu;
            uint64_t Stamp{ 500 };

            ContinuousProfiler::ThreadCpuSample operator()(DWORD tid) const
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = Stamp;
                for (const auto& entry : Cpu)
                {
                    if (entry.first == tid)
                    {
                        s.CpuNanos = entry.second;
                    }
                }
                return s;
            }

            void Set(DWORD tid, int64_t cpu)
            {
                for (auto& entry : Cpu)
                {
                    if (entry.first == tid)
                    {
                        entry.second = cpu;
                        return;
                    }
                }
                Cpu.emplace_back(tid, cpu);
            }
        };

        static std::vector<ThreadSnapshotScript> Threads(const std::vector<DWORD>& tids)
        {
            std::vector<ThreadSnapshotScript> scripts;
            for (const DWORD tid : tids)
            {
                ThreadSnapshotScript s{};
                s.Thread = static_cast<ThreadID>(tid);
                s.Frames = { static_cast<FunctionID>(4000 + tid) };
                scripts.push_back(s);
            }
            return scripts;
        }

    public:
        // Publish failure: the dropped tick's delta is not lost -- the next published tick's delta covers both
        // intervals, and the tick after that is back to a normal single-interval delta.
        TEST_METHOD(publish_failure_next_delta_includes_both_intervals)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(Threads({ 1 }));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            PerTidCpu cpu; // stamp 500: created before the session reference -> first delta -1
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000);

            cpu.Set(1, 1000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ -1 }, DeltaOf(profiler, 1), L"pre-session thread: first delta unknown, baseline 1000");

            cpu.Set(1, 3000);
            profiler.SetFailPublishForTesting(true);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 2000 }, DeltaOf(profiler, 1), L"computed, but its batch is dropped");
            profiler.SetFailPublishForTesting(false);

            cpu.Set(1, 6000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 5000 }, DeltaOf(profiler, 1), L"the delivered delta covers the dropped interval too");

            cpu.Set(1, 7000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 1000 }, DeltaOf(profiler, 1), L"then back to one interval");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // Encode truncation: the delivered thread's baseline advances normally, the truncated one keeps its old
        // baseline so its next delivered delta covers the truncated interval too.
        TEST_METHOD(truncated_sample_next_delta_includes_both_intervals_delivered_one_is_normal)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(Threads({ 1, 3 }));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            PerTidCpu cpu;
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000);

            cpu.Set(1, 1000);
            cpu.Set(3, 1000);
            Tick(profiler);
            Assert::AreEqual(size_t{ 2 }, profiler.CapturedCountForTesting());

            cpu.Set(1, 2000);
            cpu.Set(3, 3000);
            profiler.SetEncodeSampleLimitForTesting(1); // only the first captured sample fits
            Tick(profiler);
            profiler.SetEncodeSampleLimitForTesting((std::numeric_limits<size_t>::max)());
            const auto order = profiler.CapturedOsThreadIdsForTesting();
            Assert::AreEqual(size_t{ 2 }, order.size());
            const DWORD delivered = order[0];
            const DWORD truncated = order[1];

            cpu.Set(delivered, (delivered == 1 ? 2000 : 3000) + 500);
            cpu.Set(truncated, (truncated == 1 ? 2000 : 3000) + 700);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 500 }, DeltaOf(profiler, delivered), L"delivered last tick -> its baseline advanced");
            Assert::AreEqual(int64_t{ (truncated == 1 ? 1000 : 2000) + 700 }, DeltaOf(profiler, truncated),
                L"truncated last tick -> the delta covers both intervals");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // A brand-new thread (created after the session reference) whose FIRST sample is dropped is not
        // mistaken for a pruned already-reported thread: its next delivered sample ships its whole cumulative
        // CPU (both intervals), and only once -- the following tick is a normal delta.
        TEST_METHOD(first_capture_dropped_is_credited_once_on_the_next_delivery)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(Threads({ 1 }));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            PerTidCpu cpu;
            cpu.Stamp = 2000; // created after the 1000 reference
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000000);

            cpu.Set(1, 5000);
            profiler.SetFailPublishForTesting(true);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 5000 }, DeltaOf(profiler, 1), L"first capture computed, batch dropped");
            profiler.SetFailPublishForTesting(false);

            cpu.Set(1, 8000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 8000 }, DeltaOf(profiler, 1), L"still owed: the whole cumulative CPU, covering both ticks");

            cpu.Set(1, 9000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 1000 }, DeltaOf(profiler, 1), L"credited once: a normal delta afterwards");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // Same as above via the encode truncation: a new thread whose first sample is cut still gets its
        // first-capture credit on its next delivered sample.
        TEST_METHOD(first_capture_truncated_is_credited_once_on_the_next_delivery)
        {
            ScriptableSuspendResumeCorProfilerInfo cor;
            cor.SetScripts(Threads({ 1 }));
            ContinuousProfiler profiler;
            profiler.Init(&cor, true);
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });
            PerTidCpu cpu;
            cpu.Stamp = 2000;
            profiler.SetCpuSampleReaderForTesting([&cpu](DWORD t) { return cpu(t); });
            profiler.SetSessionStartReferenceForTesting(1000);
            profiler.SetNowReferenceForTesting(1000000000);

            cpu.Set(1, 5000);
            profiler.SetEncodeSampleLimitForTesting(0);
            Tick(profiler);
            profiler.SetEncodeSampleLimitForTesting((std::numeric_limits<size_t>::max)());

            cpu.Set(1, 8000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 8000 }, DeltaOf(profiler, 1), L"still owed: the whole cumulative CPU");

            cpu.Set(1, 9000);
            Tick(profiler);
            Assert::AreEqual(int64_t{ 1000 }, DeltaOf(profiler, 1));

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }
    };
}}}
