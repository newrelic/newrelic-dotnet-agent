/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#include "stdafx.h"
#include "CppUnitTest.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

// Logger globals are defined in ContinuousProfilerLifecycleTest.cpp (LOGGER_DEFINE_STDLOG); this TU must not
// define them again.
#include "../ContinuousProfiler/ContinuousProfiler.h"
#include "../ContinuousProfiler/OnCpuCounterReader.h"
#include "RichStubCorProfilerInfo4.h"

using namespace Microsoft::VisualStudio::CppUnitTestFramework;

namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    namespace
    {
        // Fixed-capacity, allocation-free event log shared by the stub CLR (SuspendRuntime 'S', ResumeRuntime
        // 'U') and the on-CPU counter seam (baseline 'b', under-suspend read 'r'). The seam's phase-1 call runs
        // inside the suspend window, so it may only write into preallocated storage.
        struct OnCpuEventLog
        {
            std::array<char, 1024> Events{};
            size_t Count{ 0 };

            void Push(char e) noexcept
            {
                if (Count < Events.size())
                {
                    Events[Count++] = e;
                }
            }

            void Clear() noexcept
            {
                Count = 0;
            }
        };

        class OnCpuOrderCorProfilerInfo : public ScriptableSuspendResumeCorProfilerInfo
        {
        public:
            OnCpuEventLog* Log{ nullptr };

            virtual HRESULT STDMETHODCALLTYPE SuspendRuntime(void) override
            {
                if (Log != nullptr)
                {
                    Log->Push('S');
                }
                return ScriptableSuspendResumeCorProfilerInfo::SuspendRuntime();
            }

            virtual HRESULT STDMETHODCALLTYPE ResumeRuntime(void) override
            {
                if (Log != nullptr)
                {
                    Log->Push('U');
                }
                return ScriptableSuspendResumeCorProfilerInfo::ResumeRuntime();
            }
        };

        // Preset per-thread counter values for the seam, indexed by (tid - 1) / 2 (MakeThreads' odd tids).
        // Reading them allocates nothing, so the seam is valid in phase 1.
        constexpr size_t MaxSeamThreads = 64;

        struct OnCpuSeamValues
        {
            std::array<int64_t, MaxSeamThreads> Baseline{};
            std::array<int64_t, MaxSeamThreads> UnderSuspend{};
            std::atomic<int> Phase0Calls{ 0 };
            std::atomic<int> Phase1Calls{ 0 };
            OnCpuEventLog* Log{ nullptr };

            int64_t Read(DWORD tid, int phase) noexcept
            {
                const size_t index = static_cast<size_t>((tid - 1) / 2);
                if (phase == 0)
                {
                    ++Phase0Calls;
                    if (Log != nullptr)
                    {
                        Log->Push('b');
                    }
                    return index < MaxSeamThreads ? Baseline[index] : -1;
                }
                ++Phase1Calls;
                if (Log != nullptr)
                {
                    Log->Push('r');
                }
                return index < MaxSeamThreads ? UnderSuspend[index] : -1;
            }
        };

        std::vector<ThreadSnapshotScript> MakeThreads(size_t n)
        {
            std::vector<ThreadSnapshotScript> scripts;
            for (size_t i = 0; i < n; ++i)
            {
                ThreadSnapshotScript s{};
                s.Thread = static_cast<ThreadID>(1 + 2 * i);
                s.Frames = { static_cast<FunctionID>(1000 + i) };
                scripts.push_back(s);
            }
            return scripts;
        }

        // One capture tick, then drain every published batch so the two-slot queue never back-pressures.
        void Tick(ContinuousProfiler& profiler)
        {
            profiler.CaptureOnceForTesting();
            std::vector<unsigned char> drain(4 * 1024 * 1024, 0);
            while (profiler.ReadThreadSamples(static_cast<int32_t>(drain.size()), drain.data()) > 0)
            {
            }
        }

        // A CPU-time reading that always advances, so the always-on skip-idle never drops a thread from the walk.
        // Needed even for MakeThreads' fake odd tids: OpenThread ignores a thread id's low two bits, so a fake tid
        // can alias a real (possibly idle) thread whose real CPU read would then decide the skip.
        ContinuousProfiler::ThreadCpuSample BusyCpuSample(DWORD tid, int64_t& clock)
        {
            ContinuousProfiler::ThreadCpuSample s;
            s.StartStamp = tid;
            s.CpuNanos = (clock += 1000);
            return s;
        }

        uint8_t StateOf(const ContinuousProfiler& profiler, DWORD tid)
        {
            const auto tids = profiler.CapturedOsThreadIdsForTesting();
            const auto states = profiler.CapturedRunStatesForTesting();
            for (size_t i = 0; i < tids.size(); ++i)
            {
                if (tids[i] == tid)
                {
                    return states[i];
                }
            }
            Assert::Fail(L"thread not captured");
            return 0xFF;
        }

        // A real OS thread parked on a condition variable until released. RAII: the destructor releases and
        // joins, so a failing Assert (an exception) can never leave a joinable std::thread behind
        // (std::terminate) or a parked thread blocking the test host.
        class ParkedThread
        {
        public:
            ParkedThread()
                : _thread([this]()
                {
                    std::unique_lock<std::mutex> lock(_m);
                    _tid = ::GetCurrentThreadId();
                    _parked = true;
                    _cv.notify_all();
                    _cv.wait(lock, [this]() { return _release; });
                })
            {
                std::unique_lock<std::mutex> lock(_m);
                _cv.wait(lock, [this]() { return _parked; });
            }

            ~ParkedThread()
            {
                ReleaseAndJoin();
            }

            ParkedThread(const ParkedThread&) = delete;
            ParkedThread& operator=(const ParkedThread&) = delete;

            DWORD Tid() const noexcept
            {
                return _tid;
            }

            void ReleaseAndJoin()
            {
                {
                    std::lock_guard<std::mutex> lock(_m);
                    _release = true;
                }
                _cv.notify_all();
                if (_thread.joinable())
                {
                    _thread.join();
                }
            }

        private:
            std::mutex _m;
            std::condition_variable _cv;
            DWORD _tid{ 0 };
            bool _parked{ false };
            bool _release{ false };
            std::thread _thread; // last: started only after every member above is constructed
        };

        // An exited thread's cycle count is not guaranteed to be frozen the moment join() returns: on a
        // Windows Server 2025 CI runner, two back-to-back reads right after join differed. Tests that assert
        // "exited -> frozen counter" wait, bounded, until two reads 20 ms apart match. False if it never settles.
        bool WaitForCounterToSettle(const OnCpuCounterHandle& handle)
        {
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(2);
            int64_t previous = ReadOnCpuCounter(handle);
            while (std::chrono::steady_clock::now() < deadline)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
                const int64_t current = ReadOnCpuCounter(handle);
                if (current == previous)
                {
                    return true;
                }
                previous = current;
            }
            return false;
        }
    }

    TEST_CLASS(OnCpuRunStateTest)
    {
    public:
        // ---- Pure classification ----

        TEST_METHOD(classify_on_cpu_advanced_is_running)
        {
            Assert::AreEqual(1, static_cast<int>(ClassifyOnCpu(100, 150)));
            Assert::AreEqual(1, static_cast<int>(ClassifyOnCpu(0, 1)));
        }

        TEST_METHOD(classify_on_cpu_unchanged_is_waiting)
        {
            Assert::AreEqual(2, static_cast<int>(ClassifyOnCpu(100, 100)));
            Assert::AreEqual(2, static_cast<int>(ClassifyOnCpu(0, 0)));
            Assert::AreEqual(2, static_cast<int>(ClassifyOnCpu(100, 99)), L"a counter that reads lower never means running");
        }

        TEST_METHOD(classify_on_cpu_failure_is_unknown)
        {
            Assert::AreEqual(0, static_cast<int>(ClassifyOnCpu(-1, 5)));
            Assert::AreEqual(0, static_cast<int>(ClassifyOnCpu(5, -1)));
            Assert::AreEqual(0, static_cast<int>(ClassifyOnCpu(-1, -1)));
        }

        // The run-state constants are wire-v8 byte values (managed BufferParser maps 1/2 and treats anything
        // else as unknown); they must never be renumbered.
        TEST_METHOD(run_state_constants_match_wire_v8)
        {
            Assert::AreEqual(0, static_cast<int>(RunStateUnknown));
            Assert::AreEqual(1, static_cast<int>(RunStateRunning));
            Assert::AreEqual(2, static_cast<int>(RunStateWaiting));
        }

        // The Linux clock id encoding (unsigned arithmetic) matches glibc's signed MAKE_THREAD_CPUCLOCK(tid,
        // CPUCLOCK_SCHED) = ((~(clockid_t)tid) << 3) | 6. Values computed by hand: tid 1 -> ~1 = -2, -2 << 3 =
        // -16, | 6 = -10. Platform-neutral, so it is pinned here on Windows.
        TEST_METHOD(thread_cpu_clock_id_bits_matches_glibc_encoding)
        {
            Assert::AreEqual(-10, static_cast<int>(ThreadCpuClockIdBits(1)));
            Assert::AreEqual(-18, static_cast<int>(ThreadCpuClockIdBits(2)));
            for (const uint32_t tid : { 1u, 7u, 4242u, 32768u, 4194304u })
            {
                const int32_t signedTid = static_cast<int32_t>(tid);
                const int32_t expected = static_cast<int32_t>((~signedTid) * 8) | 6; // == (~tid) << 3 | 6, without UB
                Assert::AreEqual(static_cast<int>(expected), static_cast<int>(ThreadCpuClockIdBits(tid)));
                Assert::AreEqual(6, static_cast<int>(ThreadCpuClockIdBits(tid) & 7), L"low bits: per-thread | sched");
            }
        }

        // ---- Capture-path behaviour (real CaptureAllThreads tick, CoreCLR suspend branch) ----

        // Every phase-1 (second) read falls strictly between SuspendRuntime and ResumeRuntime, and every
        // baseline read happens before SuspendRuntime.
        TEST_METHOD(on_cpu_source_second_read_happens_under_suspend)
        {
            OnCpuEventLog log;
            OnCpuOrderCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.Log = &log;
            corProfilerInfo.SetScripts(MakeThreads(5));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            OnCpuSeamValues seam;
            seam.Log = &log;
            for (size_t i = 0; i < 5; ++i)
            {
                seam.Baseline[i] = 10;
                seam.UnderSuspend[i] = static_cast<int64_t>(10 + i % 2);
            }
            profiler.SetOnCpuCounterForTesting([&seam](DWORD tid, int phase) { return seam.Read(tid, phase); });
            int64_t busyClock = 0; // busy CPU readings: skip-idle never drops a thread (see BusyCpuSample)
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid) { return BusyCpuSample(tid, busyClock); });

            Tick(profiler); // tick 1 caches the tids
            log.Clear();
            Tick(profiler);

            const std::string events(log.Events.data(), log.Count);
            const size_t s = events.find('S');
            const size_t u = events.find('U');
            Assert::IsTrue(s != std::string::npos && u != std::string::npos && s < u, L"one suspend, then one resume");
            Assert::AreEqual(5, static_cast<int>(std::count(events.begin() + static_cast<std::ptrdiff_t>(s), events.begin() + static_cast<std::ptrdiff_t>(u), 'r')),
                L"one under-suspend read per walked thread");
            Assert::AreEqual(5, static_cast<int>(std::count(events.begin(), events.end(), 'r')), L"no phase-1 read outside the window");
            Assert::AreEqual(5, static_cast<int>(std::count(events.begin(), events.begin() + static_cast<std::ptrdiff_t>(s), 'b')), L"baselines before the suspend");
            Assert::AreEqual(5, static_cast<int>(std::count(events.begin(), events.end(), 'b')));
            Assert::AreEqual(0, corProfilerInfo.NetSuspendDepth, L"balanced suspend/resume");

            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }

        // A advanced (10 -> 20) -> running; B unchanged (10 -> 10) -> waiting.
        TEST_METHOD(on_cpu_source_states_shipped)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(2)); // tids 1 (A) and 3 (B)

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            OnCpuSeamValues seam;
            seam.Baseline[0] = 10;
            seam.UnderSuspend[0] = 20;
            seam.Baseline[1] = 10;
            seam.UnderSuspend[1] = 10;
            profiler.SetOnCpuCounterForTesting([&seam](DWORD tid, int phase) { return seam.Read(tid, phase); });
            int64_t busyClock = 0; // busy CPU readings: skip-idle never drops a thread (see BusyCpuSample)
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid) { return BusyCpuSample(tid, busyClock); });

            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, 1)), L"tick 1: nothing cached -> unknown");
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, 3)));

            Tick(profiler);
            Assert::AreEqual(1, static_cast<int>(StateOf(profiler, 1)), L"A advanced -> running");
            Assert::AreEqual(2, static_cast<int>(StateOf(profiler, 3)), L"B unchanged -> waiting");

            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }

        // A thread first seen this tick has no cached tid (no handle, no baseline) -> unknown,
        // and it is never read under suspend.
        TEST_METHOD(on_cpu_source_uncached_thread_unknown)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            auto threads = MakeThreads(3);
            corProfilerInfo.SetScripts(threads);

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            OnCpuSeamValues seam;
            for (size_t i = 0; i < MaxSeamThreads; ++i)
            {
                seam.Baseline[i] = 100;
                seam.UnderSuspend[i] = 200;
            }
            profiler.SetOnCpuCounterForTesting([&seam](DWORD tid, int phase) { return seam.Read(tid, phase); });
            int64_t busyClock = 0; // busy CPU readings: skip-idle never drops a thread (see BusyCpuSample)
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid) { return BusyCpuSample(tid, busyClock); });

            Tick(profiler);
            for (const uint8_t state : profiler.CapturedRunStatesForTesting())
            {
                Assert::AreEqual(0, static_cast<int>(state), L"first tick: every thread is uncached -> unknown");
            }
            Assert::AreEqual(0, seam.Phase0Calls.load(), L"nothing cached -> no baseline read");
            Assert::AreEqual(0, seam.Phase1Calls.load(), L"no baseline -> no under-suspend read");

            ThreadSnapshotScript fresh{};
            fresh.Thread = 7; // tid 7, first seen on tick 2
            fresh.Frames = { 2007 };
            threads.push_back(fresh);
            corProfilerInfo.SetScripts(threads);

            Tick(profiler);
            Assert::AreEqual(1, static_cast<int>(StateOf(profiler, 1)));
            Assert::AreEqual(1, static_cast<int>(StateOf(profiler, 3)));
            Assert::AreEqual(1, static_cast<int>(StateOf(profiler, 5)));
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, 7)), L"a thread first seen this tick -> unknown");
            Assert::AreEqual(3, seam.Phase1Calls.load(), L"only the cached threads are read under suspend");

            Tick(profiler);
            Assert::AreEqual(1, static_cast<int>(StateOf(profiler, 7)), L"cached from the next tick on");

            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }

        // A failed read on either side -> unknown.
        TEST_METHOD(on_cpu_source_read_failure_unknown)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(3)); // tids 1, 3, 5

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            OnCpuSeamValues seam;
            seam.Baseline[0] = 10;
            seam.UnderSuspend[0] = -1; // phase-1 read fails
            seam.Baseline[1] = -1;     // baseline read fails
            seam.UnderSuspend[1] = 50;
            seam.Baseline[2] = 10;     // control: advanced
            seam.UnderSuspend[2] = 11;
            profiler.SetOnCpuCounterForTesting([&seam](DWORD tid, int phase) { return seam.Read(tid, phase); });
            int64_t busyClock = 0; // busy CPU readings: skip-idle never drops a thread (see BusyCpuSample)
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid) { return BusyCpuSample(tid, busyClock); });

            Tick(profiler);
            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, 1)), L"phase-1 read failure -> unknown");
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, 3)), L"baseline read failure -> unknown");
            Assert::AreEqual(1, static_cast<int>(StateOf(profiler, 5)));
            Assert::AreEqual(2, seam.Phase1Calls.load(), L"a failed baseline is not read again under suspend");

            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }

        // ---- Real counter (Windows: QueryThreadCycleTime on an OpenThread handle) ----

        TEST_METHOD(on_cpu_counter_invalid_handle_reads_minus_one)
        {
            Assert::AreEqual(int64_t{ -1 }, ReadOnCpuCounter(OnCpuCounterHandle{}));
            Assert::IsFalse(OnCpuCounterHandle{}.Valid());

            OnCpuCounterHandle none = OpenOnCpuCounter(0);
            Assert::IsFalse(none.Valid(), L"tid 0 never opens");
            Assert::AreEqual(int64_t{ -1 }, ReadOnCpuCounter(none));

            // Far beyond any client-id table slot in use, so it never names a thread.
            OnCpuCounterHandle bogus = OpenOnCpuCounter(0x7FFFFFF0);
            Assert::IsFalse(bogus.Valid(), L"a tid that does not exist fails to open");
            Assert::AreEqual(int64_t{ -1 }, ReadOnCpuCounter(bogus));
            CloseOnCpuCounter(bogus); // closing an invalid handle is a no-op
            Assert::IsFalse(bogus.Valid());
        }

        // The current thread's counter reads >= 0 and advances across a 5 ms spin. Cycles, never converted.
        TEST_METHOD(on_cpu_counter_current_thread_advances_after_spin)
        {
            OnCpuCounterHandle self = OpenOnCpuCounter(::GetCurrentThreadId());
            Assert::IsTrue(self.Valid());
            const int64_t before = ReadOnCpuCounter(self);
            Assert::IsTrue(before >= 0);

            const auto until = std::chrono::steady_clock::now() + std::chrono::milliseconds(5);
            volatile uint64_t sink = 0;
            while (std::chrono::steady_clock::now() < until)
            {
                sink = sink + 1;
            }

            const int64_t after = ReadOnCpuCounter(self);
            Assert::IsTrue(after > before, L"a spinning thread's counter advances");
            Assert::AreEqual(1, static_cast<int>(ClassifyOnCpu(before, after)));

            CloseOnCpuCounter(self);
            Assert::IsFalse(self.Valid());
            Assert::AreEqual(int64_t{ -1 }, ReadOnCpuCounter(self), L"closed -> invalid -> -1");
        }

        // (Windows) A thread that exits after its handle was opened still reads (the handle
        // keeps the thread object alive) -- its final count, unchanged -> waiting. Never a crash.
        TEST_METHOD(on_cpu_counter_exited_thread_still_reads_through_its_handle)
        {
            ParkedThread worker;
            OnCpuCounterHandle handle = OpenOnCpuCounter(worker.Tid());
            worker.ReleaseAndJoin(); // the thread has exited; only our handle keeps its object alive
            Assert::IsTrue(handle.Valid());
            Assert::IsTrue(WaitForCounterToSettle(handle), L"an exited thread's counter stops advancing");

            const int64_t first = ReadOnCpuCounter(handle);
            const int64_t second = ReadOnCpuCounter(handle);
            Assert::IsTrue(first >= 0, L"exited thread still readable through its handle");
            Assert::AreEqual(first, second, L"an exited thread's counter no longer advances");
            Assert::AreEqual(2, static_cast<int>(ClassifyOnCpu(first, second)));
            CloseOnCpuCounter(handle);
        }

        // Real handles through the capture path (no on-CPU seam): a real, parked OS thread (mapped in via the
        // stub's OsThreadIdOverride) gets its handle opened post-resume on tick 1, reads waiting on tick 2, and the
        // handle is closed when its entry is pruned and when the session stops. Fake odd tids fail to open. The
        // CPU-time reading is scripted busy so the always-on skip-idle never drops the parked thread from the walk.
        TEST_METHOD(on_cpu_source_real_handles_opened_post_resume_closed_on_erase_and_stop)
        {
            ParkedThread sleeper; // declared first -> destroyed (released + joined) last, even on a failed Assert
            const DWORD parkedTid = sleeper.Tid();
            std::this_thread::sleep_for(std::chrono::milliseconds(50)); // let it block inside cv.wait

            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            auto threads = MakeThreads(2); // fake tids 1, 3 -> OpenThread fails -> unknown
            ThreadSnapshotScript real{};
            real.Thread = 101;
            real.Frames = { 3101 };
            real.OsThreadIdOverride = parkedTid;
            threads.push_back(real);
            corProfilerInfo.SetScripts(threads);

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            int64_t busyClock = 0;
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid) { return BusyCpuSample(tid, busyClock); });

            Tick(profiler);
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting(), L"handle opened post-resume for the real thread only");
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, parkedTid)), L"tick 1: no baseline yet");

            Tick(profiler);
            Assert::AreEqual(2, static_cast<int>(StateOf(profiler, parkedTid)), L"a parked thread's counter did not advance -> waiting");
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, 1)), L"failed open -> unknown");
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, 3)));
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting());

            // The real thread disappears from the enumeration: its entry is not stamped this tick and is pruned
            // and the handle is closed post-resume.
            corProfilerInfo.SetScripts(MakeThreads(2));
            Tick(profiler);
            Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting(), L"pruned entry's handle closed");

            // No leak across prune / re-add cycles: an erase that dropped the handle without closing it would
            // grow the process handle count by one per cycle (40 here); allow some unrelated noise.
            DWORD handlesBefore = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesBefore) != FALSE);
            for (int cycle = 0; cycle < 40; ++cycle)
            {
                corProfilerInfo.SetScripts(threads);
                Tick(profiler);
                Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting());
                corProfilerInfo.SetScripts(MakeThreads(2));
                Tick(profiler);
                Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting());
            }
            DWORD handlesAfter = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesAfter) != FALSE);
            Assert::IsTrue(handlesAfter < handlesBefore + 10, L"pruned entries' handles are closed, not leaked");

            // Back again: reopened; then Stop() closes it with the rest of the session state.
            corProfilerInfo.SetScripts(threads);
            Tick(profiler);
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting());
            DWORD handlesBeforeStop = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesBeforeStop) != FALSE);
            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting(), L"Stop closes every handle");
            Assert::IsFalse(profiler.HasSamplingResourcesForTesting(), L"Stop releases the on-CPU vectors too");
            DWORD handlesAfterStop = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesAfterStop) != FALSE);
            Assert::IsTrue(handlesAfterStop < handlesBeforeStop, L"Stop actually closed the open handle");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }

        // A ThreadID reused by a new thread that the OS ALSO gave the old (recycled) tid. The tid
        // cache entry's OsThreadId does not change, so only the CPU read's creation stamp reveals the new thread.
        // The cached handle names the exited thread (frozen counter -> waiting forever) and must be closed and
        // reopened. Modeled with the open seam (handles to real threads chosen by the test, read for real): the
        // old thread is a parked thread that exits; the "new thread on the same tid" is the test thread itself,
        // whose counter advances while it runs the capture -> running once the handle follows it.
        TEST_METHOD(on_cpu_handle_reused_thread_id_same_tid_new_stamp_reopened)
        {
            ParkedThread old; // declared first -> destroyed last
            const DWORD oldTid = old.Tid();

            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            ThreadSnapshotScript t{};
            t.Thread = 101;
            t.Frames = { 3101 };
            t.OsThreadIdOverride = 0x7FFFFFF0; // the (recycled) OS tid both threads report; never a real thread
            corProfilerInfo.SetScripts({ t });

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            uint64_t stamp = 111; // creation stamp of whichever thread currently holds the tid
            int64_t busyClock = 0;
            profiler.SetCpuSampleReaderForTesting([&](DWORD)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = stamp;
                s.CpuNanos = (busyClock += 1000); // busy: never idle-skipped
                return s;
            });
            DWORD openTarget = oldTid;
            int opens = 0;
            profiler.SetOnCpuCounterOpenForTesting([&](DWORD) { ++opens; return OpenOnCpuCounter(openTarget); });

            Tick(profiler); // entry created, handle opened to the old thread
            Assert::AreEqual(1, opens);
            OnCpuCounterHandle settleProbe = OpenOnCpuCounter(oldTid); // same thread object as the cached handle
            old.ReleaseAndJoin(); // the old thread exits; only the cached handle keeps its object alive
            Assert::IsTrue(WaitForCounterToSettle(settleProbe), L"precondition: the exited thread's counter stopped advancing");
            CloseOnCpuCounter(settleProbe);

            Tick(profiler);
            Assert::AreEqual(2, static_cast<int>(StateOf(profiler, 0x7FFFFFF0)), L"exited thread: frozen counter -> waiting");

            // The ThreadID is reused by a new thread on the SAME tid (new creation stamp).
            stamp = 222;
            openTarget = ::GetCurrentThreadId();
            Tick(profiler); // read through the stale handle this tick; the stamp change is seen post-resume
            Assert::AreEqual(2, opens, L"a new creation stamp on the same tid closes and reopens the handle");
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting(), L"the old handle was closed, not leaked");

            for (int tick = 0; tick < 3; ++tick)
            {
                Tick(profiler);
                Assert::AreEqual(1, static_cast<int>(StateOf(profiler, 0x7FFFFFF0)),
                    L"the state follows the new thread's advancing counter -> running");
            }
            Assert::AreEqual(2, opens, L"a stable stamp never reopens");

            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting());
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterOpenForTesting(nullptr);
            profiler.Shutdown();
        }

        // Thousands of short-lived threads. 1000 real OS threads in 20 waves of 50. Each wave's
        // threads are enumerated, get their on-CPU handle opened post-resume, are sampled once more through that
        // handle (state known), then exit and disappear -- so every handle goes through one of the two close
        // paths: waves 0,1 / 4,5 / ... reuse the same ThreadIDs (the second wave of each pair remaps every cached
        // ThreadID to a NEW OS thread -> its old handle is closed post-resume), the other waves use fresh
        // ThreadIDs (the previous wave's entries are not enumerated -> pruned and their handles closed post-resume).
        // A leaked handle per thread would grow the process handle count by ~1000; a double close would make
        // it drop below the starting count. Stop then leaves no open counter.
        TEST_METHOD(on_cpu_handles_1000_thread_churn_no_leak)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            int64_t busyClock = 0;
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid) { return BusyCpuSample(tid, busyClock); });

            const size_t waves = 20;
            const size_t perWave = 50;
            size_t threadsRun = 0;
            auto runWave = [&](size_t wave)
            {
                std::vector<std::unique_ptr<ParkedThread>> workers;
                std::vector<ThreadSnapshotScript> scripts;
                const bool reusedIds = (wave % 4) < 2;
                for (size_t i = 0; i < perWave; ++i)
                {
                    workers.push_back(std::unique_ptr<ParkedThread>(new ParkedThread()));
                    ThreadSnapshotScript s{};
                    s.Thread = reusedIds
                        ? static_cast<ThreadID>(1001 + 2 * i)
                        : static_cast<ThreadID>(100001 + 2 * (wave * perWave + i));
                    s.Frames = { static_cast<FunctionID>(5000 + i) };
                    s.OsThreadIdOverride = workers.back()->Tid();
                    scripts.push_back(s);
                }
                corProfilerInfo.SetScripts(scripts);

                Tick(profiler); // (re)maps every ThreadID, opens one handle per live thread post-resume
                Assert::AreEqual(perWave, profiler.OpenOnCpuCounterCountForTesting(), L"one open handle per live thread");
                Tick(profiler); // reads every thread through its handle
                Assert::AreEqual(perWave, profiler.CapturedCountForTesting());
                Assert::AreEqual(perWave, profiler.OpenOnCpuCounterCountForTesting());
                for (const uint8_t state : profiler.CapturedRunStatesForTesting())
                {
                    Assert::IsTrue(state == RunStateRunning || state == RunStateWaiting, L"read through a live handle -> known state");
                }

                workers.clear(); // release + join: the threads exit; only the profiler's handles keep their objects
                threadsRun += perWave;
            };

            // Warm-up wave (not measured) so one-time process handles (thread-creation machinery) settle.
            runWave(0);
            DWORD handlesBefore = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesBefore) != FALSE);

            for (size_t wave = 1; wave < waves; ++wave)
            {
                runWave(wave);
            }
            Assert::AreEqual(waves * perWave, threadsRun);

            // The last wave's threads vanish: their entries are pruned and the handles closed.
            corProfilerInfo.SetScripts({});
            Tick(profiler);
            Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting(), L"every exited thread's handle closed");

            DWORD handlesAfter = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesAfter) != FALSE);
            // handlesBefore still counted the warm-up wave's 50 open handles (closed by wave 1); allow noise both ways.
            Assert::IsTrue(handlesAfter < handlesBefore + 20, L"no handle leaked across 1000 short-lived threads");
            Assert::IsTrue(handlesAfter + perWave + 20 > handlesBefore, L"no unrelated handle closed (no double close)");

            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting());
            Assert::IsFalse(profiler.HasSamplingResourcesForTesting());

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }

        // ---- Exited thread under a reused ThreadID (Windows: the cache's handle keeps the dead thread readable) ----

        // True when `tid` opens AND names a thread that has exited -- i.e. some handle still pins a dead thread's
        // object under that tid. A tid that does not open, or that the OS has reissued to a live thread, is false.
        static bool ExitedThreadStillOpenable(DWORD tid)
        {
            HANDLE h = ::OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, tid);
            if (h == nullptr)
            {
                return false;
            }
            DWORD exitCode = 0;
            const bool exited = ::GetExitCodeThread(h, &exitCode) != FALSE && exitCode != STILL_ACTIVE;
            ::CloseHandle(h);
            return exited;
        }

        // Real threads, the real CPU reader, and real on-CPU handles (no seams; only real tids, so nothing can alias).
        // ThreadID X is captured on OS thread A, then skipped as idle. A exits, and within the same interval X is
        // reused for a live thread B -- no tick without X in between, so X's cache entry is never pruned. The cache
        // entry's own handle keeps A's object alive, so A's tid still opens and reads its final CPU total: a zero
        // delta that would skip X forever while B stayed invisible. The exited reading must instead get X walked
        // (learning B) and release A's handle.
        TEST_METHOD(skip_idle_exited_thread_reused_thread_id_is_walked_and_handle_released)
        {
            ParkedThread b; // declared first -> destroyed last
            std::unique_ptr<ParkedThread> a(new ParkedThread());
            const DWORD aTid = a->Tid();
            const DWORD bTid = b.Tid();
            std::this_thread::sleep_for(std::chrono::milliseconds(50)); // let both block inside cv.wait

            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            ThreadSnapshotScript x{};
            x.Thread = 101;
            x.Frames = { 3101 };
            x.OsThreadIdOverride = aTid;
            corProfilerInfo.SetScripts({ x });

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            Tick(profiler); // X -> A cached, A's handle opened, A's CPU baseline stored
            Assert::AreEqual(size_t{ 1 }, profiler.CapturedCountForTesting());
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting());

            Tick(profiler);
            Assert::AreEqual(1, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"parked A is skipped as idle");
            Assert::AreEqual(size_t{ 0 }, profiler.CapturedCountForTesting());

            a->ReleaseAndJoin(); // A exits; only the profiler's cached handle keeps its object alive
            Assert::IsTrue(ExitedThreadStillOpenable(aTid), L"precondition: the cached handle pins the exited thread under its tid");

            x.OsThreadIdOverride = bTid; // the same ThreadID, now a different, live OS thread
            corProfilerInfo.SetScripts({ x });
            Tick(profiler);
            const auto tids = profiler.CapturedOsThreadIdsForTesting();
            Assert::AreEqual(size_t{ 1 }, tids.size(), L"the exited reading is never skipped: X is walked");
            Assert::AreEqual(bTid, tids[0], L"and remapped to its new OS thread");
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting(), L"one handle: B's");
            Assert::IsFalse(ExitedThreadStillOpenable(aTid), L"the dead thread's handle was closed, not kept");

            Tick(profiler);
            Assert::AreEqual(1, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()),
                L"parked B now skips as idle on its own tid and baseline");

            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting());
            profiler.Shutdown();
        }

        // The same decision through the seams (deterministic): a CPU reading flagged Exited is never skipped, even
        // with a baseline whose delta would be 0, and the entry's handle is dropped that tick (the exiting tick's run
        // state is unknown -- no baseline is read through a dead thread's handle). Fake tids far above any real
        // thread id; the open seam hands the cache real handles to a parked thread chosen by the test.
        TEST_METHOD(skip_idle_exited_reading_walked_handle_dropped_before_the_walk)
        {
            ParkedThread holder; // declared first -> destroyed last
            std::this_thread::sleep_for(std::chrono::milliseconds(50));

            const DWORD oldTid = 0x7FFFFFF0;
            const DWORD newTid = 0x7FFFFFE0;
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            ThreadSnapshotScript x{};
            x.Thread = 101;
            x.Frames = { 3101 };
            x.OsThreadIdOverride = oldTid;
            corProfilerInfo.SetScripts({ x });

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            bool oldExited = false;
            int64_t busyClock = 0;
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                if (tid == oldTid)
                {
                    s.CpuNanos = 5000; // never advances: idle
                    s.Exited = oldExited;
                    return s;
                }
                s.CpuNanos = (busyClock += 1000);
                return s;
            });
            int opens = 0;
            const DWORD holderTid = holder.Tid();
            profiler.SetOnCpuCounterOpenForTesting([&](DWORD) { ++opens; return OpenOnCpuCounter(holderTid); });

            Tick(profiler);
            Assert::AreEqual(1, opens);
            Tick(profiler);
            Assert::AreEqual(1, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"idle, not exited: skipped");

            // Exited, and the ThreadID still names the old tid this tick: walked anyway, run state unknown (the
            // dead thread's handle is not read), and the handle is reopened post-resume for the walked thread.
            oldExited = true;
            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"an exited reading is never skipped");
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, oldTid)), L"no baseline through a dead thread's handle -> unknown");
            Assert::AreEqual(2, opens, L"the dropped handle was replaced post-resume");
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting(), L"the old handle was closed, not leaked");

            // The ThreadID moves to a new tid: walked and remapped; still exactly one handle.
            x.OsThreadIdOverride = newTid;
            corProfilerInfo.SetScripts({ x });
            Tick(profiler);
            const auto movedTids = profiler.CapturedOsThreadIdsForTesting();
            Assert::AreEqual(1, static_cast<int>(std::count(movedTids.begin(), movedTids.end(), newTid)), L"walked on its new tid");
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting());

            // Back on the exited old tid: from the second tick on, every tick reads it exited. No handle leak across
            // those repeated exit detections (each queues and closes one handle post-resume, and opens one).
            x.OsThreadIdOverride = oldTid;
            corProfilerInfo.SetScripts({ x });
            Tick(profiler); // remapped onto the old tid
            DWORD handlesBefore = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesBefore) != FALSE);
            const int opensBefore = opens;
            for (int tick = 0; tick < 40; ++tick)
            {
                Tick(profiler);
            }
            Assert::AreEqual(opensBefore + 40, opens, L"every exit detection dropped the handle, so each tick reopened one");
            DWORD handlesAfter = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesAfter) != FALSE);
            Assert::IsTrue(handlesAfter < handlesBefore + 10, L"exited threads' handles are closed, not leaked");
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting());

            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting());
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterOpenForTesting(nullptr);
            profiler.Shutdown();
        }

        // The same exit probe for a cached entry with NO CPU baseline: the thread was captured once (so it is cached
        // and holds an on-CPU handle) but its CPU read failed, so no baseline was stored. The probe must still run
        // for it -- otherwise a thread that then exits keeps its handle (pinning the dead thread's object) until the
        // ThreadID is next captured. The exited reading defers the handle before the walk (closed post-resume), the
        // thread is walked with unknown state (no baseline is read through the dead thread's handle).
        TEST_METHOD(skip_idle_exited_reading_no_baseline_handle_deferred_before_the_walk)
        {
            ParkedThread holder; // declared first -> destroyed last
            std::this_thread::sleep_for(std::chrono::milliseconds(50));

            const DWORD tid = 0x7FFFFFF0;
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            ThreadSnapshotScript x{};
            x.Thread = 101;
            x.Frames = { 3101 };
            x.OsThreadIdOverride = tid;
            corProfilerInfo.SetScripts({ x });

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            bool readFails = true;
            bool exited = false;
            profiler.SetCpuSampleReaderForTesting([&](DWORD)
            {
                ContinuousProfiler::ThreadCpuSample s; // CpuNanos -1: the read failed, no baseline is stored
                if (!readFails)
                {
                    s.CpuNanos = 5000; // a dead thread's final, unchanged total
                    s.StartStamp = 1;
                    s.Exited = exited;
                }
                return s;
            });
            int opens = 0;
            const DWORD holderTid = holder.Tid();
            profiler.SetOnCpuCounterOpenForTesting([&](DWORD) { ++opens; return OpenOnCpuCounter(holderTid); });

            Tick(profiler); // cached, handle opened, CPU read failed -> no baseline
            Assert::AreEqual(1, opens);
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting());

            // The read now succeeds and reports the thread exited. No baseline, so nothing could skip it -- but the
            // handle still names a dead thread and must be released before the walk.
            readFails = false;
            exited = true;
            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"an exited reading is never skipped");
            Assert::AreEqual(size_t{ 1 }, profiler.CapturedCountForTesting(), L"walked");
            Assert::AreEqual(0, static_cast<int>(StateOf(profiler, tid)), L"no baseline through a dead thread's handle -> unknown");
            Assert::AreEqual(2, opens, L"the dead thread's handle was dropped pre-walk and replaced post-resume");
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting(), L"the old handle was closed, not leaked");

            // Repeated exit detections neither leak nor double close.
            DWORD handlesBefore = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesBefore) != FALSE);
            for (int tick = 0; tick < 20; ++tick)
            {
                Tick(profiler);
            }
            Assert::AreEqual(22, opens, L"each exit detection dropped the handle, so each tick reopened one");
            DWORD handlesAfter = 0;
            Assert::IsTrue(::GetProcessHandleCount(::GetCurrentProcess(), &handlesAfter) != FALSE);
            Assert::IsTrue(handlesAfter < handlesBefore + 10, L"exited threads' handles are closed, not leaked");
            Assert::AreEqual(size_t{ 1 }, profiler.OpenOnCpuCounterCountForTesting());

            Assert::AreEqual(S_OK, profiler.Stop());
            Assert::AreEqual(size_t{ 0 }, profiler.OpenOnCpuCounterCountForTesting(), L"no handle remains open");
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterOpenForTesting(nullptr);
            profiler.Shutdown();
        }

        // ---- The under-suspend counter read is paid only for the entries this tick will WALK ----

        // With far more busy threads than capture slots (capacity is the fixed ThreadCountForReservation = 100),
        // ClassifyWalkOnCpuUnderSuspend must read the on-CPU counter only for the <= capacity entries
        // ProfileAllThreads will actually walk -- NOT for every busy walk-list entry (which could be hundreds).
        // The set read equals the set visited (both use SelectsWalkEntry in identical walk order, including the
        // tie quota the steady-state least-recently-visited selection inevitably produces), so every captured
        // thread has a known run state and the per-tick read count equals the per-tick capture count.
        TEST_METHOD(on_cpu_reads_only_visited_entries_when_busy_threads_exceed_capacity)
        {
            const size_t threadCount = 150; // > the 100 capture slots
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(threadCount));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            std::atomic<int> phase1{ 0 };
            // Constant readings (baseline 10, under-suspend 20 -> every read entry advanced -> running),
            // independent of tid so this scales past OnCpuSeamValues' 64-slot table.
            profiler.SetOnCpuCounterForTesting([&phase1](DWORD, int phase)
            {
                if (phase == 1)
                {
                    ++phase1;
                }
                return phase == 0 ? int64_t{ 10 } : int64_t{ 20 };
            });
            int64_t busyClock = 0; // busy CPU readings: the always-on skip-idle never drops a thread from the walk
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid) { return BusyCpuSample(tid, busyClock); });

            // Warm up so every thread is cached and carries an on-CPU baseline (an overflow process reaches all
            // of them within a few least-recently-visited ticks).
            for (int warm = 0; warm < 4; ++warm)
            {
                Tick(profiler);
            }

            // Steady state: each tick walks exactly `capacity` of the 150 busy threads, and the counter is read
            // once per WALKED thread -- never 150 times (which is what reading every busy entry would cost).
            for (int tick = 0; tick < 4; ++tick)
            {
                phase1.store(0);
                Tick(profiler);
                Assert::AreEqual(size_t{ 100 }, profiler.CapturedCountForTesting(), L"an overflow tick walks exactly the capture-slot count");
                Assert::AreEqual(100, phase1.load(), L"one under-suspend read per WALKED thread, not per busy thread");
                for (const uint8_t state : profiler.CapturedRunStatesForTesting())
                {
                    Assert::AreEqual(1, static_cast<int>(state), L"every walked thread was also the one read -> running; none left unknown");
                }
            }

            // Fairness guard: reading only the visited entries strands no thread -- over successive ticks every
            // one of the 150 is still sampled (least-recently-visited rotation).
            std::set<DWORD> covered;
            for (int tick = 0; tick < 6; ++tick)
            {
                Tick(profiler);
                const auto tids = profiler.CapturedOsThreadIdsForTesting();
                covered.insert(tids.begin(), tids.end());
            }
            Assert::AreEqual(threadCount, covered.size(), L"every busy thread is still sampled over successive ticks");

            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }
    };
}}}
