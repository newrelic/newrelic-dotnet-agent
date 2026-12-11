/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#include "stdafx.h"
#include "CppUnitTest.h"

#include <algorithm>
#include <array>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <cwchar>
#include <functional>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

// Logger's StdLog/logging_available globals are defined in ContinuousProfilerLifecycleTest.cpp
// (LOGGER_DEFINE_STDLOG there); this TU only uses them, so it must NOT define the macro again (ODR).
#include "../ContinuousProfiler/ContinuousProfiler.h"
#include "StubCorProfilerInfo4.h"
#include "RichStubCorProfilerInfo4.h"

using namespace Microsoft::VisualStudio::CppUnitTestFramework;

namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    // Cluster J / M1: real execution coverage for the risky capture mechanisms that the boundary stub
    // (StubCorProfilerInfo4, which E_NOTIMPL's the whole pipeline) otherwise leaves completely unexercised.
    //
    // Two seams do the reaching, both without a live CLR:
    //   - DriveStackFrameCallbackForTesting drives the real static per-frame callback directly, covering the
    //     128-frame overflow abort and the leaf-vs-root retention fix.
    //   - ProfileAllThreadsForTesting drives the real ProfileAllThreads sweep against RichStubCorProfilerInfo4
    //     (a stub that returns a live thread list and scripted DoStackSnapshot behavior), covering the
    //     failed-snapshot drop and the deliberately-truncated (too-deep) keep-and-count path.
    TEST_CLASS(ContinuousProfilerCaptureTest)
    {
    private:
        static void AssertFramesEqual(const std::vector<FunctionID>& expected, const std::vector<FunctionID>& actual, const wchar_t* what)
        {
            Assert::AreEqual(static_cast<int>(expected.size()), static_cast<int>(actual.size()), what);
            for (size_t i = 0; i < expected.size(); ++i)
            {
                Assert::IsTrue(expected[i] == actual[i], what);
            }
        }

    public:
        // The core of the leaf-vs-root retention fix the code's own comment calls out: a stack deeper than
        // MaxStackFramesSupported must abort the walk and KEEP the leaf-most (first-delivered) frames, and
        // report the deliberate truncation. The old wrap-to-begin behavior kept a rotated subset (as few as
        // one frame) and reported a normal, successful capture -- a regression reintroducing it would ship
        // undetected without this. Retaining exactly the FIRST MaxStackFramesSupported delivered frames, in
        // order, plus Truncated == true, is what pins the fix.
        TEST_METHOD(deep_stack_walk_truncates_and_keeps_the_leaf_most_frames)
        {
            ContinuousProfiler profiler;

            const size_t cap = ContinuousProfiler::StackFrameCallbackResultForTesting{}.MaxFramesSupported;

            // Deliver far more than the cap, leaf (id 1) first. The CLR would call the callback per frame
            // until it aborts.
            std::vector<FunctionID> delivered;
            for (size_t i = 1; i <= cap + 72; ++i) // + an arbitrary >0 tail so an off-by-one is visible
            {
                delivered.push_back(static_cast<FunctionID>(i));
            }

            const auto result = profiler.DriveStackFrameCallbackForTesting(/*managedTID*/ 42, delivered);

            Assert::IsTrue(result.Truncated, L"a stack deeper than the cap must be flagged truncated");
            Assert::AreEqual(static_cast<int>(cap), static_cast<int>(result.RetainedFunctionIds.size()),
                L"exactly MaxStackFramesSupported frames must be retained on overflow");

            // The retained frames must be the FIRST `cap` delivered (leaf-most) -- ids 1..cap -- NOT a
            // wrapped/rotated subset.
            std::vector<FunctionID> expected;
            for (size_t i = 1; i <= cap; ++i)
            {
                expected.push_back(static_cast<FunctionID>(i));
            }
            AssertFramesEqual(expected, result.RetainedFunctionIds, L"overflow must retain the leaf-most frames in order");
        }

        // Exactly MaxStackFramesSupported frames is the boundary: it must fill the buffer WITHOUT being
        // reported as truncated (the abort fires only when a frame arrives with the buffer already full).
        TEST_METHOD(exactly_max_frames_fills_the_buffer_without_truncating)
        {
            ContinuousProfiler profiler;
            const size_t cap = ContinuousProfiler::StackFrameCallbackResultForTesting{}.MaxFramesSupported;

            std::vector<FunctionID> delivered;
            for (size_t i = 1; i <= cap; ++i)
            {
                delivered.push_back(static_cast<FunctionID>(i));
            }

            const auto result = profiler.DriveStackFrameCallbackForTesting(7, delivered);

            Assert::IsFalse(result.Truncated, L"a stack exactly at the cap must not be flagged truncated");
            AssertFramesEqual(delivered, result.RetainedFunctionIds, L"all cap frames must be retained at the boundary");
        }

        // A normal (shallow) walk retains every delivered frame, leaf->root, and is not truncated.
        TEST_METHOD(shallow_stack_walk_retains_all_frames_in_order)
        {
            ContinuousProfiler profiler;

            const std::vector<FunctionID> delivered{ 10, 20, 30, 40, 50 };
            const auto result = profiler.DriveStackFrameCallbackForTesting(7, delivered);

            Assert::IsFalse(result.Truncated, L"a shallow walk must not truncate");
            AssertFramesEqual(delivered, result.RetainedFunctionIds, L"a shallow walk must retain every frame in order");
        }

        // StaticStackFrameCallback stamps the thread's trace context on its FIRST invocation (the one point
        // in the whole capture guaranteed suspended on every platform). A seeded context must come back
        // stamped on the result.
        TEST_METHOD(stack_walk_stamps_seeded_trace_context)
        {
            ContinuousProfiler profiler;

            const ThreadID tid = 42;
            profiler.SeedTraceContextForTesting(tid, 0x1111, 0x2222, 0x3333);

            const std::vector<FunctionID> delivered{ 1, 2, 3 };
            const auto result = profiler.DriveStackFrameCallbackForTesting(tid, delivered);

            Assert::AreEqual(static_cast<int64_t>(0x1111), result.StampedContext.TraceIdHigh, L"trace id high must be stamped");
            Assert::AreEqual(static_cast<int64_t>(0x2222), result.StampedContext.TraceIdLow, L"trace id low must be stamped");
            Assert::AreEqual(static_cast<int64_t>(0x3333), result.StampedContext.SpanId, L"span id must be stamped");
        }

        // A thread with no seeded context leaves the stamped context zeroed (a genuine "no correlation"
        // sample), never garbage.
        TEST_METHOD(stack_walk_without_seeded_context_leaves_zeroed_context)
        {
            ContinuousProfiler profiler;

            const std::vector<FunctionID> delivered{ 1, 2, 3 };
            const auto result = profiler.DriveStackFrameCallbackForTesting(/*unseeded*/ 999, delivered);

            Assert::AreEqual(static_cast<int64_t>(0), result.StampedContext.TraceIdHigh);
            Assert::AreEqual(static_cast<int64_t>(0), result.StampedContext.TraceIdLow);
            Assert::AreEqual(static_cast<int64_t>(0), result.StampedContext.SpanId);
        }

        // ProfileAllThreads must: drop a thread whose DoStackSnapshot fails (count it as a failed snapshot),
        // KEEP a thread whose too-deep walk was deliberately aborted (count it as truncated, not failed), and
        // retain a successful thread's frames leaf->root. This is the failure/truncation handling the
        // E_NOTIMPL boundary stub could never reach.
        TEST_METHOD(profile_all_threads_drops_failed_keeps_truncated_and_successful)
        {
            RichStubCorProfilerInfo4 corProfilerInfo;

            const size_t cap = ContinuousProfiler::ProfileAllThreadsResultForTesting{}.MaxFramesSupported;

            ThreadSnapshotScript ok{};
            ok.Thread = 100;
            ok.Frames = { 1, 2, 3 };
            ok.HrIfNoAbort = S_OK;

            ThreadSnapshotScript failed{};
            failed.Thread = 200;
            failed.FailImmediately = true;
            failed.HrIfNoAbort = E_FAIL;

            ThreadSnapshotScript tooDeep{};
            tooDeep.Thread = 300;
            for (size_t i = 0; i < cap + 72; ++i)
            {
                tooDeep.Frames.push_back(static_cast<FunctionID>(1001 + i)); // distinct id space so retention is checkable
            }
            tooDeep.HrIfNoAbort = S_OK; // unused: the callback aborts before completion

            corProfilerInfo.SetScripts({ ok, failed, tooDeep });

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ false);

            const auto result = profiler.ProfileAllThreadsForTesting();

            Assert::AreEqual(1, static_cast<int>(result.FailedSnapshotCount), L"the failed snapshot must be counted");
            Assert::AreEqual(1, static_cast<int>(result.TruncatedStackCount), L"the too-deep walk must be counted as truncated");
            Assert::AreEqual(0, static_cast<int>(result.OverflowCount), L"three threads fit the slots -- no round-robin overflow");
            Assert::AreEqual(0, static_cast<int>(result.ExceptionCount), L"no exception path is exercised here");
            Assert::AreEqual(2, static_cast<int>(result.CapturedCount), L"the failed thread is dropped; the other two are kept");

            // The successful thread is retained first (slot 0), the truncated thread second (the failed one
            // between them was dropped via continue).
            AssertFramesEqual(ok.Frames, result.RetainedFunctionIds.at(0), L"the successful thread retains its frames in order");

            Assert::AreEqual(static_cast<int>(cap), static_cast<int>(result.RetainedFunctionIds.at(1).size()),
                L"the truncated thread retains exactly the cap of leaf-most frames");
            std::vector<FunctionID> expectedTruncated;
            for (size_t i = 0; i < cap; ++i)
            {
                expectedTruncated.push_back(static_cast<FunctionID>(1001 + i));
            }
            AssertFramesEqual(expectedTruncated, result.RetainedFunctionIds.at(1), L"the truncated thread keeps the leaf-most frames");

            profiler.Shutdown();
        }

        // With every thread's snapshot succeeding, every thread is retained and no failure/truncation is
        // reported -- the positive control for the drop/keep test above.
        TEST_METHOD(profile_all_threads_retains_every_successful_thread)
        {
            RichStubCorProfilerInfo4 corProfilerInfo;

            ThreadSnapshotScript a{};
            a.Thread = 11;
            a.Frames = { 5, 6 };
            ThreadSnapshotScript b{};
            b.Thread = 22;
            b.Frames = { 7, 8, 9 };
            corProfilerInfo.SetScripts({ a, b });

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ false);

            const auto result = profiler.ProfileAllThreadsForTesting();

            Assert::AreEqual(2, static_cast<int>(result.CapturedCount), L"both threads must be captured");
            Assert::AreEqual(0, static_cast<int>(result.FailedSnapshotCount));
            Assert::AreEqual(0, static_cast<int>(result.TruncatedStackCount));
            AssertFramesEqual(a.Frames, result.RetainedFunctionIds.at(0), L"first thread frames");
            AssertFramesEqual(b.Frames, result.RetainedFunctionIds.at(1), L"second thread frames");

            profiler.Shutdown();
        }

        // GetThreadInfo's HRESULT must be checked: two threads whose Thread* -> OS id resolution both fail
        // must NOT collapse onto the same OsThreadId (the old unchecked code left OsThreadId at 0 for both,
        // colliding on _prevCpuSamples[0] and cross-contaminating each other's on-CPU baseline). Each failure
        // must mint its own distinct synthetic id, and neither must collide with a thread whose resolution
        // actually succeeded.
        TEST_METHOD(profile_all_threads_gives_distinct_synthetic_ids_to_threads_whose_get_thread_info_fails)
        {
            RichStubCorProfilerInfo4 corProfilerInfo;

            ThreadSnapshotScript resolvable{};
            resolvable.Thread = 100;
            resolvable.Frames = { 1 };

            ThreadSnapshotScript unresolvableA{};
            unresolvableA.Thread = 200;
            unresolvableA.Frames = { 2 };
            unresolvableA.FailGetThreadInfo = true;

            ThreadSnapshotScript unresolvableB{};
            unresolvableB.Thread = 300;
            unresolvableB.Frames = { 3 };
            unresolvableB.FailGetThreadInfo = true;

            corProfilerInfo.SetScripts({ resolvable, unresolvableA, unresolvableB });

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ false);

            const auto result = profiler.ProfileAllThreadsForTesting();

            Assert::AreEqual(3, static_cast<int>(result.CapturedCount), L"all three threads must be captured");
            const DWORD resolvedId = result.CapturedOsThreadIds.at(0);
            const DWORD failedIdA = result.CapturedOsThreadIds.at(1);
            const DWORD failedIdB = result.CapturedOsThreadIds.at(2);

            Assert::AreNotEqual(static_cast<uint32_t>(0), static_cast<uint32_t>(failedIdA),
                L"a failed GetThreadInfo must not leave OsThreadId at 0");
            Assert::AreNotEqual(static_cast<uint32_t>(0), static_cast<uint32_t>(failedIdB),
                L"a failed GetThreadInfo must not leave OsThreadId at 0");
            Assert::AreNotEqual(static_cast<uint32_t>(failedIdA), static_cast<uint32_t>(failedIdB),
                L"two different unresolved threads must not collide on the same synthetic id");
            Assert::AreNotEqual(static_cast<uint32_t>(resolvedId), static_cast<uint32_t>(failedIdA),
                L"a synthetic id must not collide with a genuinely resolved OS thread id");
            Assert::AreNotEqual(static_cast<uint32_t>(resolvedId), static_cast<uint32_t>(failedIdB),
                L"a synthetic id must not collide with a genuinely resolved OS thread id");

            profiler.Shutdown();
        }
    };

    // Cluster 1 (Round 6): the CoreCLR stop-the-world suspend/resume lifecycle. Its correctness invariant --
    // "every SuspendRuntime that actually stopped the runtime is matched by exactly one ResumeRuntime, even
    // when the capture in between fails or throws" -- had ZERO test coverage: the base stubs refuse
    // ICorProfilerInfo10, so the entire _isCoreClr branch in CaptureAllThreads (SuspendRuntime -> walk ->
    // ResumeRuntime, and its three failure branches) never executed under any C++ unit test. A refactor that
    // let an exception or a failed suspend skip or duplicate ResumeRuntime would hang the instrumented
    // process on the next tick, undetected.
    //
    // ScriptableSuspendResumeCorProfilerInfo hands out ICorProfilerInfo10 (so Init populates
    // _corProfilerInfo10 and the CoreCLR branch runs) with return-code-controllable SuspendRuntime/
    // ResumeRuntime and call counting. CaptureOnceForTesting drives exactly one synchronous capture on the
    // calling thread. NetSuspendDepth (== SuspendCallCount-on-success minus ResumeCallCount) landing back at
    // 0 is the balanced-pairing assertion each test shares.
    TEST_CLASS(ContinuousProfilerSuspendResumeTest)
    {
    public:
        // Positive control: a normal CoreCLR tick suspends once, resumes once, and ends balanced. Without
        // this, a regression that stopped calling either would be invisible to the failure tests below
        // (which only assert relative counts).
        TEST_METHOD(coreclr_capture_suspends_then_resumes_in_a_balanced_pair)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            profiler.CaptureOnceForTesting();

            Assert::AreEqual(1, corProfilerInfo.SuspendCallCount, L"a CoreCLR tick must SuspendRuntime exactly once");
            Assert::AreEqual(1, corProfilerInfo.ResumeCallCount, L"a CoreCLR tick must ResumeRuntime exactly once");
            Assert::AreEqual(0, corProfilerInfo.NetSuspendDepth, L"suspend and resume must be balanced");

            profiler.Shutdown();
        }

        // Branch 1 (the critical one): an exception thrown INSIDE the suspend window must NOT escape
        // CaptureAllThreads AND must still let ResumeRuntime run. If the catch(...) were removed or narrowed,
        // or ResumeRuntime moved inside the try, the exception would skip ResumeRuntime and leave the runtime
        // permanently suspended -- a full-process hang on the next tick. This test fails (unbalanced /
        // resume-not-called, or an escaped exception) against any such regression.
        TEST_METHOD(coreclr_exception_in_suspend_window_still_resumes)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            profiler.SetCaptureWindowFailpointForTesting([]() { throw std::runtime_error("forced fault inside suspend window (test seam)"); });

            // Must not throw out of the capture -- the catch(...) inside the suspend window swallows it.
            profiler.CaptureOnceForTesting();

            Assert::AreEqual(1, corProfilerInfo.SuspendCallCount, L"the runtime was suspended before the fault");
            Assert::AreEqual(1, corProfilerInfo.ResumeCallCount, L"ResumeRuntime MUST still run after an exception in the window");
            Assert::AreEqual(0, corProfilerInfo.NetSuspendDepth, L"an exception must not leave the runtime suspended");

            profiler.SetCaptureWindowFailpointForTesting(nullptr);
            profiler.Shutdown();
        }

        // Branch 2: a FAILED SuspendRuntime means the runtime never actually stopped, so ResumeRuntime must
        // NOT run -- resuming a suspend we do not own would corrupt the CLR's own suspend refcount. The tick
        // bails early, publishing nothing. A regression that resumed unconditionally would make ResumeCallCount
        // == 1 here and fail this test.
        TEST_METHOD(coreclr_failed_suspend_does_not_resume)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SuspendRuntimeResult = E_FAIL;

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            profiler.CaptureOnceForTesting();

            Assert::AreEqual(1, corProfilerInfo.SuspendCallCount, L"SuspendRuntime is attempted once");
            Assert::AreEqual(0, corProfilerInfo.ResumeCallCount, L"a failed suspend must NOT be followed by a resume");
            Assert::AreEqual(0, corProfilerInfo.NetSuspendDepth, L"no suspend was owned, so nothing to resume");

            profiler.Shutdown();
        }

        // Branch 3: a FAILED ResumeRuntime must be handled (warning path) without crashing or throwing, and
        // must still count as the single resume for the tick. The suspend succeeded, so the pair is still
        // attempted once each; the failure is logged, not fatal.
        TEST_METHOD(coreclr_failed_resume_is_handled_without_crashing)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.ResumeRuntimeResult = E_FAIL;

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            // Must not throw or crash -- the failed resume only warns.
            profiler.CaptureOnceForTesting();

            Assert::AreEqual(1, corProfilerInfo.SuspendCallCount, L"the runtime was suspended");
            Assert::AreEqual(1, corProfilerInfo.ResumeCallCount, L"ResumeRuntime is attempted once even though it fails");

            profiler.Shutdown();
        }

        // Branch at the top of the CoreCLR path: isCoreClr==true but the runtime does not expose
        // ICorProfilerInfo10 (RefuseInfo10). CaptureAllThreads must take the "cannot suspend" early return --
        // neither SuspendRuntime nor ResumeRuntime is called -- and must not crash. Repeated ticks stay quiet
        // (the warning is once-only), which this drives by capturing twice.
        TEST_METHOD(coreclr_without_icorprofilerinfo10_neither_suspends_nor_resumes)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.RefuseInfo10 = true;

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            profiler.CaptureOnceForTesting();
            profiler.CaptureOnceForTesting();

            Assert::AreEqual(0, corProfilerInfo.SuspendCallCount, L"a runtime without Info10 must never be suspended");
            Assert::AreEqual(0, corProfilerInfo.ResumeCallCount, L"a runtime without Info10 must never be resumed");

            profiler.Shutdown();
        }

        // THE regression test for the original production bug.
        //
        // Thread A pushes a trace context and then goes idle forever (its slot is never cleared, because
        // Transaction.End ran on a different thread). Thread B retires the span. Thread A's very NEXT
        // sample must read as no-link -- immediately, with no delay, no clock, and no second sampling tick.
        // The reverted TTL fix could only satisfy this after 3x the sampling interval had elapsed.
        TEST_METHOD(a_span_retired_from_another_thread_is_not_linked_on_the_very_next_read)
        {
            ContinuousProfiler profiler;
            const ThreadID idleThread = static_cast<ThreadID>(0x1000);
            const int64_t spanId = 0x1122334455667788LL;

            // Thread A's push. The slot belongs to idleThread, not to whatever thread runs this test --
            // exactly the cross-thread shape of the bug.
            profiler.SeedTraceContextForTesting(idleThread, 111, 222, spanId);

            // Baseline: the link is live before retirement.
            const auto before = profiler.DriveStackFrameCallbackForTesting(idleThread, { 1, 2, 3 });
            Assert::AreEqual(spanId, before.StampedContext.SpanId);
            Assert::AreEqual(static_cast<int64_t>(111), before.StampedContext.TraceIdHigh);

            // Thread B retires it -- a DIFFERENT OS thread from the one that pushed, and one that never
            // touches idleThread's slot.
            std::thread retirer([&profiler, spanId]() {
                profiler.RetireSpansForTesting({ spanId });
            });
            retirer.join();

            // The very next read: no link. No sleep, no tick, no clock anywhere in the decision.
            const auto after = profiler.DriveStackFrameCallbackForTesting(idleThread, { 1, 2, 3 });
            Assert::AreEqual(static_cast<int64_t>(0), after.StampedContext.SpanId);
            Assert::AreEqual(static_cast<int64_t>(0), after.StampedContext.TraceIdHigh);
            Assert::AreEqual(static_cast<int64_t>(0), after.StampedContext.TraceIdLow);

            // The frames themselves are unaffected -- only the link is dropped, matching the existing
            // zero-context behaviour.
            Assert::AreEqual(static_cast<size_t>(3), after.RetainedFunctionIds.size());
        }

        // Retiring one span must not disturb any other thread's live link.
        TEST_METHOD(retiring_one_span_leaves_other_threads_links_intact)
        {
            ContinuousProfiler profiler;
            const ThreadID threadA = static_cast<ThreadID>(0x1000);
            const ThreadID threadB = static_cast<ThreadID>(0x2000);

            profiler.SeedTraceContextForTesting(threadA, 1, 2, 111);
            profiler.SeedTraceContextForTesting(threadB, 3, 4, 222);

            profiler.RetireSpansForTesting({ 111 });

            const auto a = profiler.DriveStackFrameCallbackForTesting(threadA, { 1 });
            const auto b = profiler.DriveStackFrameCallbackForTesting(threadB, { 1 });

            Assert::AreEqual(static_cast<int64_t>(0), a.StampedContext.SpanId);
            Assert::AreEqual(static_cast<int64_t>(222), b.StampedContext.SpanId);
            Assert::AreEqual(static_cast<int64_t>(3), b.StampedContext.TraceIdHigh);
        }

        TEST_METHOD(retiring_a_span_nobody_pushed_changes_nothing)
        {
            ContinuousProfiler profiler;
            const ThreadID thread = static_cast<ThreadID>(0x1000);
            profiler.SeedTraceContextForTesting(thread, 1, 2, 111);

            // Over-retirement is expected and harmless: the managed side retires every materialized span
            // id, which is a superset of the pushed ones.
            profiler.RetireSpansForTesting({ 999, 888, 777 });

            const auto result = profiler.DriveStackFrameCallbackForTesting(thread, { 1 });
            Assert::AreEqual(static_cast<int64_t>(111), result.StampedContext.SpanId);
        }

        TEST_METHOD(retire_spans_tolerates_an_empty_batch_and_zero_ids)
        {
            ContinuousProfiler profiler;
            const ThreadID thread = static_cast<ThreadID>(0x1000);
            profiler.SeedTraceContextForTesting(thread, 1, 2, 111);

            profiler.RetireSpansForTesting({});
            profiler.RetireSpansForTesting({ 0, 0 });

            // A zero span id must never be retired -- it is the "no context" value every unset slot holds,
            // so treating it as a real key would make every unlinked slot read as retired.
            const auto result = profiler.DriveStackFrameCallbackForTesting(thread, { 1 });
            Assert::AreEqual(static_cast<int64_t>(111), result.StampedContext.SpanId);
        }

        // THE differentiator the TTL design structurally could not satisfy: a segment held open far
        // longer than any plausible fixed interval keeps its link for its entire duration, because nothing
        // in this design consults a clock. At the MINIMUM configurable sampling interval (1000ms) the
        // reverted TTL was 3000ms, so this exact scenario lost its link while still executing.
        //
        // Deliberately a real 11-second wall-clock test. It is the only way to prove the absence of a
        // duration-dependent cutoff empirically rather than by inspection. Do not shorten it.
        TEST_METHOD(a_segment_held_open_for_over_ten_seconds_stays_linked_the_whole_time)
        {
            ContinuousProfiler profiler;
            const ThreadID thread = static_cast<ThreadID>(0x1000);
            const int64_t spanId = 0x0BADC0DE0BADC0DELL;

            profiler.SeedTraceContextForTesting(thread, 111, 222, spanId);

            const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(11000);
            int reads = 0;
            while (std::chrono::steady_clock::now() < deadline)
            {
                const auto result = profiler.DriveStackFrameCallbackForTesting(thread, { 1 });
                Assert::AreEqual(spanId, result.StampedContext.SpanId);
                Assert::AreEqual(static_cast<int64_t>(111), result.StampedContext.TraceIdHigh);
                ++reads;
                std::this_thread::sleep_for(std::chrono::milliseconds(500));
            }

            Assert::IsTrue(reads >= 20);

            // And it still ends on an event, not a timer: retirement is what drops the link, whenever it
            // finally arrives.
            profiler.RetireSpansForTesting({ spanId });
            const auto afterRetire = profiler.DriveStackFrameCallbackForTesting(thread, { 1 });
            Assert::AreEqual(static_cast<int64_t>(0), afterRetire.StampedContext.SpanId);
        }

        // Compaction must not resurrect a link: an entry kept because a live slot references it keeps
        // rejecting that slot's samples across as many passes as it takes.
        TEST_METHOD(a_retired_span_stays_rejected_across_compaction_passes)
        {
            ContinuousProfiler profiler;
            const ThreadID idleThread = static_cast<ThreadID>(0x1000);
            const int64_t spanId = 555;

            profiler.SeedTraceContextForTesting(idleThread, 1, 2, spanId);
            profiler.RetireSpansForTesting({ spanId });

            for (int pass = 0; pass < 3; ++pass)
            {
                profiler.CompactRetiredSpansForTesting();
                const auto result = profiler.DriveStackFrameCallbackForTesting(idleThread, { 1 });
                Assert::AreEqual(static_cast<int64_t>(0), result.StampedContext.SpanId);
            }
        }

        // A null batch with a positive count is the one input RetireSpans rejects outright: it is a managed
        // marshalling bug, not a transaction with nothing to retire, and silently succeeding would hide it.
        TEST_METHOD(retire_spans_rejects_a_null_batch_with_a_positive_count)
        {
            ContinuousProfiler profiler;

            Assert::AreEqual(E_INVALIDARG, profiler.RetireSpans(nullptr, 5));

            // A null batch with no count is simply an empty transaction, which is normal and must succeed.
            Assert::AreEqual(S_OK, profiler.RetireSpans(nullptr, 0));
            Assert::AreEqual(S_OK, profiler.RetireSpans(nullptr, -1));
        }

        // Overflow must degrade, not fail: retirements past the registry's capacity are DROPPED (warned
        // about and counted, never silent), every retirement that did land keeps rejecting its span, and no
        // unrelated thread's live link is disturbed. Drives the edge-triggered overflow warning too --
        // including the re-arm branch, by retiring again with no new drops.
        TEST_METHOD(retiring_far_more_spans_than_the_registry_holds_degrades_without_disturbing_live_links)
        {
            ContinuousProfiler profiler;
            const ThreadID thread = static_cast<ThreadID>(0x1000);
            const int64_t liveSpan = 0x5A5A5A5A5A5A5A5ALL;

            profiler.SeedTraceContextForTesting(thread, 111, 222, liveSpan);

            // Comfortably past the registry's 65536 slots, so the probe budget is genuinely exhausted.
            std::vector<int64_t> spanIds;
            spanIds.reserve(150000);
            for (int64_t i = 1; i <= 150000; ++i)
            {
                spanIds.push_back(i);
            }
            profiler.RetireSpansForTesting(spanIds);

            // The live link is untouched: overflow drops RETIREMENTS, it never invents one.
            const auto stillLinked = profiler.DriveStackFrameCallbackForTesting(thread, { 1 });
            Assert::AreEqual(liveSpan, stillLinked.StampedContext.SpanId);

            // A span that did land is still rejected, and a second batch with no new drops re-arms the
            // warning latch rather than crashing or looping.
            profiler.SeedTraceContextForTesting(thread, 111, 222, 1);
            profiler.RetireSpansForTesting({ 1 });
            const auto rejected = profiler.DriveStackFrameCallbackForTesting(thread, { 1 });
            Assert::AreEqual(static_cast<int64_t>(0), rejected.StampedContext.SpanId);
        }
    };

    // M4b -- stale-FunctionID guard during post-resume resolution. ResolveCapturedFrames resolves this
    // tick's captured FunctionIDs AFTER ResumeRuntime; a collectible-ALC / module unload (ModuleUnloadStarted
    // -> InvalidateNameCache) landing during that loop frees the MethodDesc*/Module* those FunctionIDs point
    // at, so a subsequent ResolveIntoCache (GetTokenAndMetaDataFromFunction / GetFunctionInfo /
    // GetMethodProps) would dereference freed memory -- an uncatchable AV/SIGSEGV. The guard re-checks
    // _nameCacheInvalidationPending (acquire) before EVERY resolve; the first observation clears the cache
    // once and resolves nothing further this tick (every remaining frame emits as unknown). The flag is left
    // set for the next tick's top to absorb. These tests drive the real ResolveCapturedFrames via the
    // ResolveCapturedFramesForTesting seam, with no live CLR.

    // Counts GetTokenAndMetaDataFromFunction calls -- the first metadata call ResolveIntoCache makes for an
    // uncached FunctionID -- and, on a configurable call number, invokes a hook. The test uses the hook to
    // flip the invalidation flag, modelling a ModuleUnloadStarted landing mid-resolution. Always returns
    // E_NOTIMPL so the resolve bails (the frame stays unknown); the test asserts on the call count and the
    // resolved frame names, not on produced names from this stub.
    class CountingMetadataStub : public StubCorProfilerInfo4
    {
    public:
        int MetadataCallCount{ 0 };
        int InvokeHookOnCall{ 0 }; // 1-based call number on which to fire Hook; 0 == never.
        std::function<void()> Hook;

        virtual HRESULT STDMETHODCALLTYPE GetTokenAndMetaDataFromFunction(FunctionID, REFIID, IUnknown**, mdToken*) override
        {
            ++MetadataCallCount;
            if (Hook && MetadataCallCount == InvokeHookOnCall)
            {
                Hook();
            }
            return E_NOTIMPL;
        }
    };

    TEST_CLASS(ContinuousProfilerResolveUnloadTest)
    {
    private:
        static NewRelic::Profiler::ContinuousProfiler::PreallocTypeName MakeTypeName(const std::wstring& s)
        {
            NewRelic::Profiler::ContinuousProfiler::PreallocTypeName p{};
            const size_t n = std::min<size_t>(s.size(), p.first.size() - 1);
            std::copy_n(s.c_str(), n, p.first.data());
            p.first[n] = 0;
            p.second = static_cast<ULONG>(n + 1);
            return p;
        }

        static NewRelic::Profiler::ContinuousProfiler::PreallocMethodName MakeMethodName(const std::wstring& s)
        {
            NewRelic::Profiler::ContinuousProfiler::PreallocMethodName p{};
            const size_t n = std::min<size_t>(s.size(), p.first.size() - 1);
            std::copy_n(s.c_str(), n, p.first.data());
            p.first[n] = 0;
            p.second = static_cast<ULONG>(n + 1);
            return p;
        }

        static std::wstring Unknown(FunctionID fid)
        {
            return L"UnknownClass.UnknownMethod(" + std::to_wstring(static_cast<unsigned long>(fid)) + L")";
        }

    public:
        // An unload signalled on the Nth metadata call (mid-loop): frames resolved before it keep their
        // names; the triggering frame and every frame after it are unknown; a cached frame AFTER the trigger
        // is unknown too (the cache was cleared); and no metadata resolution happens past the first frame
        // following the signal. Without the per-frame re-check, the trailing uncached frame would resolve too
        // (MetadataCallCount == 2) and the trailing cached frame would still report its stale name.
        TEST_METHOD(unload_signalled_mid_resolve_stops_resolution_and_clears_the_cache)
        {
            CountingMetadataStub stub;
            ContinuousProfiler profiler;
            profiler.Init(&stub, /*isCoreClr*/ false);

            // Two frames pre-resolved into the cache, as a prior tick's resolution would have left them.
            profiler.NameCacheForTesting().insert(1, 10, 100, MakeTypeName(L"Alpha"), MakeMethodName(L"One")); // fid 10 -> Alpha.One
            profiler.NameCacheForTesting().insert(2, 20, 200, MakeTypeName(L"Beta"), MakeMethodName(L"Two"));  // fid 20 -> Beta.Two

            // Fire the unload signal the first time ResolveIntoCache reaches a metadata call (for fid 99).
            stub.InvokeHookOnCall = 1;
            stub.Hook = [&profiler]() { profiler.InvalidateNameCache(); };

            // One thread: cached(10), uncached(99) -> trips the unload, uncached(100), cached(20).
            const auto names = profiler.ResolveCapturedFramesForTesting({ { 10, 99, 100, 20 } });

            Assert::AreEqual(static_cast<size_t>(1), names.size(), L"one captured thread");
            const auto& frames = names[0];
            Assert::AreEqual(static_cast<size_t>(4), frames.size(), L"all four frames are emitted");

            Assert::IsTrue(frames[0] == L"Alpha.One", L"a frame resolved before the unload keeps its name");
            Assert::IsTrue(frames[1] == Unknown(99), L"the triggering frame is unknown -- its metadata call bailed");
            Assert::IsTrue(frames[2] == Unknown(100), L"a frame after the unload is not resolved");
            Assert::IsTrue(frames[3] == Unknown(20), L"a cached frame after the unload is unknown too -- the cache was cleared");

            Assert::AreEqual(1, stub.MetadataCallCount, L"resolution stops at the first frame after the unload is observed");
            Assert::IsFalse(profiler.NameCacheForTesting().has_fid(10), L"the cache was cleared on detection");
            Assert::IsFalse(profiler.NameCacheForTesting().has_fid(20), L"the cache was cleared on detection");

            profiler.Shutdown();
        }

        // The pre-loop case: an unload already signalled before resolution begins clears the cache and
        // resolves nothing -- every frame, including cached ones, emits as unknown, and zero metadata calls
        // are made.
        TEST_METHOD(unload_signalled_before_the_loop_skips_all_resolution)
        {
            CountingMetadataStub stub;
            ContinuousProfiler profiler;
            profiler.Init(&stub, /*isCoreClr*/ false);

            profiler.NameCacheForTesting().insert(1, 10, 100, MakeTypeName(L"Alpha"), MakeMethodName(L"One"));

            profiler.InvalidateNameCache(); // unload signalled before any resolve

            const auto names = profiler.ResolveCapturedFramesForTesting({ { 10, 99 } });

            const auto& frames = names[0];
            Assert::IsTrue(frames[0] == Unknown(10), L"the pre-loop clear wipes even the cached name");
            Assert::IsTrue(frames[1] == Unknown(99), L"the uncached frame is unknown");
            Assert::AreEqual(0, stub.MetadataCallCount, L"no metadata resolution happens when the flag is already set");
            Assert::IsFalse(profiler.NameCacheForTesting().has_fid(10), L"the cache was cleared");

            profiler.Shutdown();
        }

        // A capture tick AFTER the unload resolves normally again: the tick top (CaptureAllThreads) consumes
        // the flag via its exchange and clears the cache, so the next resolution sees a clean flag -- the
        // pre-loop clear does NOT fire, a freshly cached frame resolves, and an uncached frame is resolved
        // (one metadata call, not skipped).
        TEST_METHOD(a_tick_after_the_unload_resolves_normally_again)
        {
            CountingMetadataStub stub;
            ContinuousProfiler profiler;
            profiler.Init(&stub, /*isCoreClr*/ false);

            profiler.InvalidateNameCache();   // unload signalled
            profiler.CaptureOnceForTesting(); // a capture tick: the tick-top exchange consumes the flag + clears the cache

            // Seed AFTER the intervening tick, as that tick's own resolution would have.
            profiler.NameCacheForTesting().insert(1, 10, 100, MakeTypeName(L"Alpha"), MakeMethodName(L"One"));
            stub.MetadataCallCount = 0;

            const auto names = profiler.ResolveCapturedFramesForTesting({ { 10, 99 } });

            const auto& frames = names[0];
            Assert::IsTrue(frames[0] == L"Alpha.One", L"the cached frame resolves -- the prior tick cleared the flag");
            Assert::IsTrue(frames[1] == Unknown(99), L"the uncached frame resolves to unknown via a real metadata call");
            Assert::AreEqual(1, stub.MetadataCallCount, L"resolution proceeds normally on a tick after the unload");

            profiler.Shutdown();
        }
    };

    // Records the order of EnumThreads ('E') and SuspendRuntime ('S') into a shared event
    // log, so a test can interleave them with the profiler's OS-read seams ('C' CPU read, 'R' on-CPU counter
    // baseline read) and assert that no OS read happens inside the EnumThreads -> SuspendRuntime
    // exited-thread window. When Profiler is set it also samples the walk-list selection count
    // (WalkListGenerationForTesting) at each call, so a test can tell whether the selection ran before
    // enumeration, inside the window, or after SuspendRuntime.
    class CallOrderCorProfilerInfo : public ScriptableSuspendResumeCorProfilerInfo
    {
    public:
        std::string Events;
        const ContinuousProfiler* Profiler{ nullptr };
        uint64_t SelectionsAtEnumThreads{ 0 };
        uint64_t SelectionsAtSuspendRuntime{ 0 };

        virtual HRESULT STDMETHODCALLTYPE EnumThreads(ICorProfilerThreadEnum** ppEnum) override
        {
            Events.push_back('E');
            if (Profiler != nullptr)
            {
                SelectionsAtEnumThreads = Profiler->WalkListGenerationForTesting();
            }
            return ScriptableSuspendResumeCorProfilerInfo::EnumThreads(ppEnum);
        }

        virtual HRESULT STDMETHODCALLTYPE SuspendRuntime(void) override
        {
            Events.push_back('S');
            if (Profiler != nullptr)
            {
                SelectionsAtSuspendRuntime = Profiler->WalkListGenerationForTesting();
            }
            return ScriptableSuspendResumeCorProfilerInfo::SuspendRuntime();
        }
    };

    // Production walk behavior, hardwired (no configuration surface): fixed 100-slot capture with round-robin
    // over larger thread sets, skip-idle (read before enumeration, decided under suspend), and the on-CPU
    // run-state source. Driven through the real ProfileAllThreads sweep (RichStub) and the real CaptureAllThreads
    // tick (ScriptableSuspendResume, CoreCLR branch).
    TEST_CLASS(ContinuousProfilerWalkTest)
    {
    private:
        // n threads with distinct, odd ThreadIDs (GetThreadInfo maps ThreadID -> OS tid 1:1). These are NOT
        // guaranteed to name no real thread: OpenThread ignores the low two bits of a thread id, so an odd fake
        // tid can alias some real thread on the machine, and its real CPU read / on-CPU counter can succeed.
        // Any test that runs more than one tick and asserts skip or run-state outcomes therefore installs the
        // CPU-sample and on-CPU counter seams, so no real OS read decides the result.
        static std::vector<ThreadSnapshotScript> MakeThreads(size_t n)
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

        // Fake OS tids with the low two bits clear (OpenThread ignores them, so 4k+1..3 would alias real thread 4k),
        // high enough to name no real thread. ThreadID == tid (GetThreadInfo maps 1:1).
        static DWORD AlignedTid(size_t i)
        {
            return static_cast<DWORD>(0x7FFF0000u + 4u * static_cast<uint32_t>(i));
        }

        static size_t AlignedIndex(DWORD tid)
        {
            return tid >= 0x7FFF0000u ? static_cast<size_t>((tid - 0x7FFF0000u) / 4u) : static_cast<size_t>(-1);
        }

        static std::vector<ThreadSnapshotScript> MakeAlignedThreads(size_t n)
        {
            std::vector<ThreadSnapshotScript> scripts;
            for (size_t i = 0; i < n; ++i)
            {
                ThreadSnapshotScript s{};
                s.Thread = static_cast<ThreadID>(AlignedTid(i));
                s.Frames = { static_cast<FunctionID>(1000 + i) };
                scripts.push_back(s);
            }
            return scripts;
        }

        // One capture tick, then drain every published batch (the two-slot queue would otherwise apply
        // back-pressure and skip the 3rd+ undrained tick). Returns the last drained batch.
        static std::vector<unsigned char> Tick(ContinuousProfiler& profiler)
        {
            profiler.CaptureOnceForTesting();
            std::vector<unsigned char> drain(4 * 1024 * 1024, 0);
            std::vector<unsigned char> last;
            int32_t drained = 0;
            while ((drained = profiler.ReadThreadSamples(static_cast<int32_t>(drain.size()), drain.data())) > 0)
            {
                last.assign(drain.begin(), drain.begin() + drained);
            }
            return last;
        }

    public:
        // Fixed sizing: never more than 100 capture slots, even with more threads than slots -- round-robin
        // defers the rest. The prune horizon is sized to that fixed capacity.
        TEST_METHOD(fixed_sizing_never_grows)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(150));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            profiler.CaptureOnceForTesting();

            Assert::AreEqual(size_t{ 100 }, profiler.CaptureSlotCountForTesting());
            Assert::AreEqual(size_t{ 100 }, profiler.ResolvedSlotCountForTesting());
            Assert::IsTrue(profiler.ReservationIsFullyCompleteForTesting());
            Assert::AreEqual(size_t{ 100 }, profiler.CapturedCountForTesting());
            Assert::AreEqual(50, static_cast<int>(profiler.LastTickDeferredCountForTesting()));
            Assert::AreEqual(ContinuousProfiler::CpuBaselinePruneHorizon(150, 100), profiler.CpuBaselinePruneHorizonForTesting());

            profiler.Shutdown();
        }

        // Round-robin + CPU baselines: with 250 busy threads over the fixed 100
        // slots, every thread is deferred for one or two ticks between visits. Its baseline must survive those
        // deferred ticks (CpuBaselinePruneHorizon), so the delta shipped on its next visit covers ALL the CPU it
        // used since its previous visit -- never only the last tick's share, never unknown. Each thread burns
        // rate(tid) ns per tick; the test tracks each thread's last visit tick from the captured tids and checks
        // every shipped delta exactly, then that the per-thread sum of deltas equals the CPU used between its
        // first and last visit (nothing lost, nothing double counted).
        TEST_METHOD(round_robin_deferred_thread_delta_covers_all_cpu_since_last_visit)
        {
            const size_t threadCount = 250;
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(threadCount));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            // CPU total of a thread = tickNo * rate. Every read within one tick (the pre-enumeration skip-idle
            // read and the post-resume delta read) sees the same total; between ticks every thread advances, so
            // no thread is ever idle-skipped and the window alone decides who is visited.
            int64_t tickNo = 0;
            auto rate = [](DWORD tid) { return int64_t{ 1000 } * static_cast<int64_t>((tid - 1) / 2 + 1); };
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = tickNo * rate(tid);
                return s;
            });
            // Fake tids can alias real threads (OpenThread ignores a tid's low two bits), so the on-CPU counter is
            // scripted too; run state is not under test here.
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });

            std::vector<int64_t> lastVisit(threadCount, 0);
            std::vector<int64_t> firstVisit(threadCount, 0);
            std::vector<int64_t> deltaSum(threadCount, 0);
            int64_t maxGap = 0;
            int checkedRevisits = 0;
            for (int tick = 0; tick < 15; ++tick)
            {
                ++tickNo;
                Tick(profiler);
                Assert::AreEqual(size_t{ 100 }, profiler.CapturedCountForTesting(), L"fixed 100-slot window");
                Assert::AreEqual(150, static_cast<int>(profiler.LastTickDeferredCountForTesting()), L"the rest are deferred");
                Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"busy threads are never skipped");

                const auto tids = profiler.CapturedOsThreadIdsForTesting();
                const auto deltas = profiler.CapturedCpuDeltasForTesting();
                Assert::AreEqual(tids.size(), deltas.size());
                for (size_t i = 0; i < tids.size(); ++i)
                {
                    const size_t index = (static_cast<size_t>(tids[i]) - 1) / 2;
                    if (lastVisit[index] == 0)
                    {
                        Assert::AreEqual(int64_t{ -1 }, deltas[i], L"first visit: no baseline -> unknown");
                        firstVisit[index] = tickNo;
                    }
                    else
                    {
                        const int64_t gap = tickNo - lastVisit[index];
                        maxGap = gap > maxGap ? gap : maxGap;
                        Assert::AreEqual(gap * rate(tids[i]), deltas[i],
                            L"a deferred thread's delta covers every tick since its last visit");
                        deltaSum[index] += deltas[i];
                        ++checkedRevisits;
                    }
                    lastVisit[index] = tickNo;
                }
            }

            Assert::IsTrue(maxGap >= 3, L"some threads were deferred for two ticks between visits");
            Assert::IsTrue(checkedRevisits > 1000, L"enough revisits were checked");
            for (size_t index = 0; index < threadCount; ++index)
            {
                const DWORD tid = static_cast<DWORD>(1 + 2 * index);
                Assert::AreEqual((lastVisit[index] - firstVisit[index]) * rate(tid), deltaSum[index],
                    L"per thread, the shipped deltas sum to exactly the CPU used between its first and last visit");
            }

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // Skip-idle is always on: once a thread has a cached OS tid and a CPU baseline, a thread whose CPU did
        // not advance since its last visit is not walked (and counted in idleSkippedThreads); a busy one is.
        TEST_METHOD(skip_idle_always_on_idle_thread_not_walked)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(3)); // tids 1 (busy), 3 (idle), 5 (busy)

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            int64_t busyClock = 0;
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = tid == 3 ? 5000 : (busyClock += 1000);
                return s;
            });

            Tick(profiler);
            Assert::AreEqual(size_t{ 3 }, profiler.CapturedCountForTesting(), L"first tick: nothing cached -> everything walked");
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));

            for (int tick = 0; tick < 3; ++tick)
            {
                Tick(profiler);
                const auto tids = profiler.CapturedOsThreadIdsForTesting();
                Assert::AreEqual(size_t{ 2 }, tids.size(), L"the idle thread is not walked");
                Assert::AreEqual(0, static_cast<int>(std::count(tids.begin(), tids.end(), DWORD{ 3 })));
                Assert::AreEqual(1, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));
            }

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }

        // Skip-idle with > 100 threads under the fixed 100 slots. 150 threads, 120 of them idle (zero CPU
        // delta). Once every thread has a cached OS tid and a baseline, one tick walks all 30 non-idle threads,
        // skips the 120 idle ones WITHOUT charging them against the 100-slot window, and reports deferred == 0
        // and idleSkippedThreads == 120. Further ticks keep skipping (skipped threads' baselines stay alive --
        // they are not pruned for being skipped).
        TEST_METHOD(skip_idle_does_not_consume_window_capacity)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(150));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            // Threads 0..29 burn CPU between every read; 30..149 never do. Stamp == tid (one stable thread per tid).
            int64_t busyClock = 0;
            std::vector<int> depthAtRead;
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                const size_t index = (static_cast<size_t>(tid) - 1) / 2;
                s.CpuNanos = index < 30 ? (busyClock += 1000) : 5000;
                depthAtRead.push_back(corProfilerInfo.NetSuspendDepth);
                return s;
            });
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; }); // every read fails

            // Tick 1: nothing cached yet -> nothing can be skipped; fixed window walks 100, defers 50.
            Tick(profiler);
            Assert::AreEqual(size_t{ 100 }, profiler.CapturedCountForTesting());
            Assert::AreEqual(50, static_cast<int>(profiler.LastTickDeferredCountForTesting()));
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));

            // Tick 2: threads 30..99 are cached + idle -> skipped (70); the other 80 fit the window.
            Tick(profiler);
            Assert::AreEqual(70, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));
            Assert::AreEqual(size_t{ 80 }, profiler.CapturedCountForTesting());
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickDeferredCountForTesting()));

            // Tick 3 onward: every thread cached; all 120 idle skipped, all 30 busy walked, nothing deferred.
            // Run past the CPU-baseline prune horizon (2*2+1 = 5 ticks) to prove skipped baselines survive.
            for (int tick = 0; tick < 8; ++tick)
            {
                Tick(profiler);
                Assert::AreEqual(120, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"idle threads stay skipped");
                Assert::AreEqual(size_t{ 30 }, profiler.CapturedCountForTesting(), L"every non-idle thread is walked in one tick");
                Assert::AreEqual(0, static_cast<int>(profiler.LastTickDeferredCountForTesting()),
                    L"skipped threads never count as deferred");
                for (const DWORD tid : profiler.CapturedOsThreadIdsForTesting())
                {
                    Assert::IsTrue((tid - 1) / 2 < 30, L"only busy threads are walked");
                }
            }

            const auto stamps = profiler.CapturedThreadStampsForTesting();
            const auto tids = profiler.CapturedOsThreadIdsForTesting();
            Assert::AreEqual(tids.size(), stamps.size());
            for (size_t i = 0; i < tids.size(); ++i)
            {
                Assert::AreEqual(static_cast<int64_t>(tids[i]), stamps[i], L"each sample ships its CPU-baseline creation stamp");
            }
            for (const uint8_t state : profiler.CapturedRunStatesForTesting())
            {
                Assert::AreEqual(0, static_cast<int>(state), L"unreadable on-CPU counter -> unknown");
            }
            for (const int depth : depthAtRead)
            {
                Assert::AreEqual(0, depth, L"CPU reads never happen while the runtime is suspended");
            }

            // The published batch is v8 and carries idleSkippedThreads == 120 as its last BatchStats field.
            const auto batch = Tick(profiler);
            Assert::IsTrue(batch.size() > 10, L"the tick published a batch");
            Assert::AreEqual(8, static_cast<int>(batch[1]), L"published batches are wire v8");
            const size_t n = batch.size();
            Assert::AreEqual(0x06, static_cast<int>(batch[n - 1]), L"EndBatch closes the batch");
            const int32_t idle = (batch[n - 5] << 24) | (batch[n - 4] << 16) | (batch[n - 3] << 8) | batch[n - 2];
            Assert::AreEqual(120, idle, L"BatchStats idleSkippedThreads");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // The run state is always the on-CPU source: each walked thread's state comes from its own CPU counter
        // (baseline before EnumThreads, second read under suspend) -- the counter seam here. There is no
        // machine-wide scheduler query left to make. The first tick has no cached tid (all unknown); later ticks
        // ship each walked thread's classified state, and the reads happen on the documented sides of the suspend.
        TEST_METHOD(run_state_always_on_cpu_no_machine_wide_query)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(10));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            // Every thread burns CPU between ticks, so skip-idle walks all of them.
            int64_t busyClock = 0;
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = (busyClock += 1000);
                return s;
            });

            // Even-index threads advance between the two reads (running), odd-index ones do not (waiting).
            // Depths are recorded into preallocated arrays (phase 1 runs inside the suspend window).
            auto expected = [](DWORD tid) { return static_cast<uint8_t>(((tid - 1) / 2) % 2 == 0 ? 1 : 2); };
            std::array<int, 64> phase0Depths{};
            std::array<int, 64> phase1Depths{};
            size_t phase0Calls = 0;
            size_t phase1Calls = 0;
            profiler.SetOnCpuCounterForTesting([&](DWORD tid, int phase) -> int64_t
            {
                const bool running = ((tid - 1) / 2) % 2 == 0;
                if (phase == 0)
                {
                    if (phase0Calls < phase0Depths.size())
                    {
                        phase0Depths[phase0Calls] = corProfilerInfo.NetSuspendDepth;
                    }
                    ++phase0Calls;
                    return 100;
                }
                if (phase1Calls < phase1Depths.size())
                {
                    phase1Depths[phase1Calls] = corProfilerInfo.NetSuspendDepth;
                }
                ++phase1Calls;
                return running ? 150 : 100;
            });

            Tick(profiler);
            Assert::AreEqual(size_t{ 10 }, profiler.CapturedCountForTesting());
            for (const uint8_t state : profiler.CapturedRunStatesForTesting())
            {
                Assert::AreEqual(0, static_cast<int>(state), L"no cached tid on the first tick -> unknown");
            }
            Assert::AreEqual(size_t{ 0 }, phase0Calls, L"nothing to read without a cached tid");
            Assert::AreEqual(size_t{ 0 }, phase1Calls);

            Tick(profiler);
            const auto tids = profiler.CapturedOsThreadIdsForTesting();
            const auto states = profiler.CapturedRunStatesForTesting();
            Assert::AreEqual(size_t{ 10 }, states.size());
            for (size_t i = 0; i < tids.size(); ++i)
            {
                Assert::AreEqual(static_cast<int>(expected(tids[i])), static_cast<int>(states[i]), L"state from the counter seam");
            }
            Assert::AreEqual(size_t{ 10 }, phase0Calls, L"one baseline read per cached thread");
            Assert::AreEqual(size_t{ 10 }, phase1Calls, L"one under-suspend read per walked thread with a baseline");
            for (size_t i = 0; i < phase0Calls; ++i)
            {
                Assert::AreEqual(0, phase0Depths[i], L"the baseline is read before SuspendRuntime");
            }
            for (size_t i = 0; i < phase1Calls; ++i)
            {
                Assert::AreEqual(1, phase1Depths[i], L"the second read happens while the runtime is suspended");
            }
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"busy threads are never skipped");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // ThreadIDs whose cached OS tid is ambiguous or unreadable are never
        // skipped. Two ThreadIDs sharing an OS tid (Thread* reuse racing OS tid reuse) are both walked; a
        // thread whose CPU read fails (exited, -1) is walked; a ThreadID that disappears is pruned from the
        // cache, so when the same ThreadID comes back (a reused Thread*) on a different OS tid it is walked
        // rather than skipped on the stale tid's idle baseline.
        TEST_METHOD(skip_idle_ambiguous_or_stale_tid_is_walked)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            ThreadSnapshotScript a{}; a.Thread = 1; a.Frames = { 1001 }; a.OsThreadIdOverride = 501;
            ThreadSnapshotScript b{}; b.Thread = 3; b.Frames = { 1003 }; b.OsThreadIdOverride = 501;
            ThreadSnapshotScript c{}; c.Thread = 5; c.Frames = { 1005 };  // idle -> skipped once cached
            ThreadSnapshotScript d{}; d.Thread = 7; d.Frames = { 1007 };  // CPU read fails -> walked
            ThreadSnapshotScript x{}; x.Thread = 9; x.Frames = { 1009 };  // idle; later vanishes and returns
            corProfilerInfo.SetScripts({ a, b, c, d, x });

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            profiler.SetCpuSampleReaderForTesting([](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                if (tid == 7)
                {
                    return s; // CpuNanos -1: unreadable / exited
                }
                s.StartStamp = tid;
                s.CpuNanos = 5000; // everyone else idle
                return s;
            });

            Tick(profiler);
            Assert::AreEqual(size_t{ 5 }, profiler.CapturedCountForTesting());

            Tick(profiler);
            Assert::AreEqual(2, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"only c and x are skipped");
            auto tids = profiler.CapturedOsThreadIdsForTesting();
            Assert::AreEqual(size_t{ 3 }, tids.size(), L"a and b (shared tid) and d (unreadable) are walked");
            Assert::AreEqual(2, static_cast<int>(std::count(tids.begin(), tids.end(), DWORD{ 501 })));
            Assert::AreEqual(1, static_cast<int>(std::count(tids.begin(), tids.end(), DWORD{ 7 })));

            // x vanishes -> its cache entry is pruned.
            corProfilerInfo.SetScripts({ a, b, c, d });
            Tick(profiler);
            Assert::AreEqual(1, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));

            // The same ThreadID returns on a NEW OS tid (11). Its old tid (9) still reads idle, so a stale cache
            // entry would skip it; the pruned cache walks it instead and learns tid 11.
            ThreadSnapshotScript reused = x;
            reused.OsThreadIdOverride = 11;
            corProfilerInfo.SetScripts({ a, b, c, d, reused });
            Tick(profiler);
            tids = profiler.CapturedOsThreadIdsForTesting();
            Assert::AreEqual(1, static_cast<int>(std::count(tids.begin(), tids.end(), DWORD{ 11 })),
                L"a reused ThreadID is walked and mapped to its new OS tid");
            Assert::AreEqual(1, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"only c is skipped");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.Shutdown();
        }

        // The walk list is built under suspend, where nothing may allocate: its vectors are reserved before
        // enumeration from the previous tick's thread count plus headroom. A tick
        // whose enumeration outgrows that reservation (10 -> 400 threads here) takes the full-walk fallback instead
        // of growing a vector -- no skips that tick, every thread a walk candidate -- while still keeping its live
        // tid-cache entries (they are stamped, not pruned). The next tick has reserved for 400 and skips again.
        TEST_METHOD(walk_list_enumeration_outgrows_reservation_full_walk_then_recovers)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(10));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            // The first 10 threads (tids 1..19) are idle; every later thread is busy.
            int64_t busyClock = 0;
            profiler.SetCpuSampleReaderForTesting([&busyClock](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = tid < 20 ? 5000 : (busyClock += 1000);
                return s;
            });
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });

            Tick(profiler);
            Tick(profiler);
            Assert::AreEqual(10, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"steady state: the idle ten are skipped");

            corProfilerInfo.SetScripts(MakeThreads(400));
            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"outgrown buffers: full walk, no skips");
            Assert::AreEqual(size_t{ 100 }, profiler.CapturedCountForTesting());
            Assert::AreEqual(300, static_cast<int>(profiler.LastTickDeferredCountForTesting()), L"every enumerated thread was a walk candidate");

            Tick(profiler);
            Assert::AreEqual(10, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()),
                L"reserved for the new count: the idle ten skip again -- their cache entries survived the fallback tick");
            Assert::AreEqual(290, static_cast<int>(profiler.LastTickDeferredCountForTesting()), L"390 walk candidates over 100 slots");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // The full-walk fallback tick stamps the positional window it walked (StampVisitedThreads, fallback branch:
        // _fallbackVisitStart / _fallbackVisitCount), the same as a walk-list tick stamps its visited entries. All
        // 400 threads are busy and 100 are visited in the fallback tick (the first window); the next, walk-list
        // tick must prefer the threads the fallback did NOT visit. Without the fallback stamp the visited entries
        // keep their old (never-visited) priority and tie with the unvisited ones in walk order, so the next tick
        // would re-visit part of the fallback window.
        TEST_METHOD(walk_list_fallback_tick_stamps_its_visited_window_next_tick_prefers_the_unvisited)
        {
            const size_t total = 400;
            auto scripts = MakeAlignedThreads(total);
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(std::vector<ThreadSnapshotScript>(scripts.begin(), scripts.begin() + 10));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            // Every thread is busy: its cumulative CPU advances with each tick, so nothing is skipped as idle.
            int64_t tickNo = 0;
            profiler.SetCpuSampleReaderForTesting([&tickNo](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = 1000 * tickNo + 1;
                return s;
            });
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });

            ++tickNo;
            Tick(profiler);
            ++tickNo;
            Tick(profiler);

            // 10 -> 400 threads outgrows the walk-list reservation: full-walk fallback, first window = 100 threads.
            corProfilerInfo.SetScripts(scripts);
            ++tickNo;
            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"outgrown buffers: full walk fallback");
            Assert::AreEqual(300, static_cast<int>(profiler.LastTickDeferredCountForTesting()), L"fallback: 400 candidates over 100 slots");
            const auto fallbackTids = profiler.CapturedOsThreadIdsForTesting();
            Assert::AreEqual(size_t{ 100 }, fallbackTids.size());

            // The next tick reserved for 400: walk-list selection, least recently visited first.
            ++tickNo;
            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"every thread is busy");
            Assert::AreEqual(300, static_cast<int>(profiler.LastTickDeferredCountForTesting()), L"walk list: 400 candidates over 100 slots");
            const auto nextTids = profiler.CapturedOsThreadIdsForTesting();
            Assert::AreEqual(size_t{ 100 }, nextTids.size());
            for (const DWORD tid : nextTids)
            {
                Assert::IsTrue(std::find(fallbackTids.begin(), fallbackTids.end(), tid) == fallbackTids.end(),
                    L"a thread the fallback tick visited was stamped, so the unvisited threads go first");
            }

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // Stop releases every walk buffer, including the ThreadID -> tid cache: a mapping must never survive
        // into the next session (its Thread* may be freed and reused by then).
        TEST_METHOD(stop_releases_walk_state)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(10));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            profiler.SetCpuSampleReaderForTesting([](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = 5000;
                return s;
            });
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return 10; });

            Tick(profiler);
            Tick(profiler);
            Assert::AreEqual(10, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));

            profiler.Stop();
            Assert::IsFalse(profiler.HasSamplingResourcesForTesting(), L"Stop frees the walk state too");
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));

            // Next session starts with an empty cache: nothing can be skipped on its first tick.
            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));
            Assert::AreEqual(size_t{ 10 }, profiler.CapturedCountForTesting());

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // Every per-thread OS read made before the suspend (the CPU read for skip-idle, the
        // on-CPU counter baseline) runs BEFORE EnumThreads -- none between EnumThreads and SuspendRuntime -- and
        // the walk-list results are the same as reading after enumeration: idle cached threads skipped, busy
        // ones walked with their run state, a brand-new (uncached) thread walked with state unknown.
        TEST_METHOD(pre_suspend_reads_happen_before_enumeration_walk_list_unchanged)
        {
            CallOrderCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.Events.reserve(4096); // the phase-1 seam must not allocate under suspend
            auto threads = MakeThreads(10);
            corProfilerInfo.SetScripts(threads);

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            // Threads 0..4 busy (running), 5..9 and the later new thread idle (waiting). Stamp == tid.
            int64_t busyClock = 0;
            auto isBusy = [](DWORD tid) { return tid < 100 && (tid - 1) / 2 < 5; };
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                corProfilerInfo.Events.push_back('C');
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = isBusy(tid) ? (busyClock += 1000) : 5000;
                return s;
            });
            // 'R' = the on-CPU baseline read (phase 0). The phase-1 read is under suspend, after 'S'.
            profiler.SetOnCpuCounterForTesting([&](DWORD tid, int phase) -> int64_t
            {
                if (phase == 0)
                {
                    corProfilerInfo.Events.push_back('R');
                    return 10;
                }
                return isBusy(tid) ? 11 : 10;
            });

            // No OS read between the tick's 'E' and the next 'S'.
            auto assertNoReadInWindow = [&]()
            {
                const std::string& ev = corProfilerInfo.Events;
                const size_t e = ev.rfind('E');
                Assert::IsTrue(e != std::string::npos, L"the tick enumerated");
                const size_t s = ev.find('S', e);
                Assert::IsTrue(s != std::string::npos, L"the tick suspended after enumerating");
                for (size_t i = e + 1; i < s; ++i)
                {
                    Assert::IsTrue(ev[i] != 'C' && ev[i] != 'R', L"no OS read between EnumThreads and SuspendRuntime");
                }
            };

            // Tick 1: nothing cached -> nothing read before enumeration; all walked.
            Tick(profiler);
            assertNoReadInWindow();
            Assert::AreEqual(size_t{ 0 }, corProfilerInfo.Events.find('E'), L"tick 1: no pre-enumeration reads without a cache");
            Assert::AreEqual(size_t{ 10 }, profiler.CapturedCountForTesting());

            // Tick 2 adds a brand-new thread: walked (uncached), state unknown.
            ThreadSnapshotScript fresh{};
            fresh.Thread = 101;
            fresh.Frames = { 2101 };
            threads.push_back(fresh);
            corProfilerInfo.SetScripts(threads);
            corProfilerInfo.Events.clear();
            Tick(profiler);
            assertNoReadInWindow();
            {
                const std::string& ev = corProfilerInfo.Events;
                const auto e = ev.begin() + static_cast<std::ptrdiff_t>(ev.find('E'));
                Assert::AreEqual(10, static_cast<int>(std::count(ev.begin(), e, 'C')), L"one pre-enumeration CPU read per cached thread");
                Assert::AreEqual(5, static_cast<int>(std::count(ev.begin(), e, 'R')),
                    L"one pre-enumeration on-CPU baseline read per cached, non-skipped thread");
            }
            Assert::AreEqual(5, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"idle cached threads skipped");
            const auto tids = profiler.CapturedOsThreadIdsForTesting();
            const auto states = profiler.CapturedRunStatesForTesting();
            Assert::AreEqual(size_t{ 6 }, tids.size(), L"5 busy + 1 new thread walked");
            for (size_t i = 0; i < tids.size(); ++i)
            {
                if (tids[i] == 101)
                {
                    Assert::AreEqual(0, static_cast<int>(states[i]), L"uncached thread -> unknown");
                }
                else
                {
                    Assert::IsTrue(isBusy(tids[i]), L"only busy cached threads walked");
                    Assert::AreEqual(1, static_cast<int>(states[i]), L"run state from the on-CPU counter");
                }
            }

            // Tick 3: the new thread is now cached and idle -> skipped as well.
            corProfilerInfo.Events.clear();
            Tick(profiler);
            assertNoReadInWindow();
            Assert::AreEqual(6, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()));
            Assert::AreEqual(size_t{ 5 }, profiler.CapturedCountForTesting());

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // The walk-list selection (skip-idle, the ambiguous-tid check, the capture plan) runs after SuspendRuntime
        // succeeds -- never between EnumThreads and SuspendRuntime, so that exited-thread window holds nothing at
        // all: no OS read, no selection. A failed SuspendRuntime returns before the selection, so that tick leaves
        // the walk state untouched, and the next tick selects (and skips idle threads) normally.
        TEST_METHOD(walk_list_selection_runs_under_suspend_not_between_enumeration_and_suspend)
        {
            CallOrderCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.Events.reserve(4096);
            corProfilerInfo.SetScripts(MakeThreads(10));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            corProfilerInfo.Profiler = &profiler;

            // Threads 0..4 busy, 5..9 idle. Stamp == tid.
            int64_t busyClock = 0;
            auto isBusy = [](DWORD tid) { return (tid - 1) / 2 < 5; };
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                corProfilerInfo.Events.push_back('C');
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = isBusy(tid) ? (busyClock += 1000) : 5000;
                return s;
            });
            profiler.SetOnCpuCounterForTesting([&](DWORD, int phase) -> int64_t
            {
                if (phase == 0)
                {
                    corProfilerInfo.Events.push_back('R');
                }
                return 10;
            });

            for (int tick = 1; tick <= 3; ++tick)
            {
                corProfilerInfo.Events.clear();
                const uint64_t before = profiler.WalkListGenerationForTesting();
                Tick(profiler);

                Assert::AreEqual(before, corProfilerInfo.SelectionsAtEnumThreads, L"no selection before enumeration");
                Assert::AreEqual(before, corProfilerInfo.SelectionsAtSuspendRuntime,
                    L"no selection between EnumThreads and SuspendRuntime");
                Assert::AreEqual(before + 1, profiler.WalkListGenerationForTesting(), L"exactly one selection, after the suspend");

                const std::string& ev = corProfilerInfo.Events;
                const size_t e = ev.find('E');
                Assert::IsTrue(e != std::string::npos && e + 1 < ev.size(), L"the tick enumerated");
                Assert::AreEqual('S', ev[e + 1], L"SuspendRuntime follows EnumThreads with nothing in between");
            }
            Assert::AreEqual(5, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"the selection still skips idle threads");
            Assert::AreEqual(size_t{ 5 }, profiler.CapturedCountForTesting());

            // A failed suspend: no selection, no walk, no resume.
            corProfilerInfo.SuspendRuntimeResult = E_FAIL;
            const uint64_t beforeFailed = profiler.WalkListGenerationForTesting();
            Tick(profiler);
            Assert::AreEqual(beforeFailed, profiler.WalkListGenerationForTesting(), L"a failed suspend runs no selection");
            Assert::AreEqual(0, corProfilerInfo.NetSuspendDepth);

            // The next tick is unaffected: the walk state left by the last good tick still holds.
            corProfilerInfo.SuspendRuntimeResult = S_OK;
            Tick(profiler);
            Assert::AreEqual(beforeFailed + 1, profiler.WalkListGenerationForTesting());
            Assert::AreEqual(5, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"idle threads still skipped after the failed tick");
            Assert::AreEqual(size_t{ 5 }, profiler.CapturedCountForTesting());

            corProfilerInfo.Profiler = nullptr;
            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // A failure in the pre-enumeration reads is contained: that tick walks every thread with state unknown
        // (the full walk), and the next tick resumes normally.
        TEST_METHOD(pre_enumeration_read_failure_falls_back_to_full_walk)
        {
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeThreads(10));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            int64_t busyClock = 0;
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                s.StartStamp = tid;
                s.CpuNanos = (tid - 1) / 2 < 5 ? (busyClock += 1000) : 5000;
                return s;
            });
            bool fail = false;
            profiler.SetOnCpuCounterForTesting([&](DWORD, int phase) -> int64_t
            {
                if (phase == 0 && fail)
                {
                    throw std::runtime_error("modeled pre-enumeration read failure");
                }
                return phase == 0 ? 10 : 11;
            });

            Tick(profiler);
            Tick(profiler);
            Assert::AreEqual(5, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"warm: idle threads skipped");

            fail = true;
            Tick(profiler);
            Assert::AreEqual(0, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"failed reads -> nothing skipped");
            Assert::AreEqual(size_t{ 10 }, profiler.CapturedCountForTesting(), L"failed reads -> every thread walked");
            for (const uint8_t state : profiler.CapturedRunStatesForTesting())
            {
                Assert::AreEqual(0, static_cast<int>(state), L"failed reads -> unknown");
            }
            Assert::AreEqual(0, corProfilerInfo.NetSuspendDepth);

            fail = false;
            Tick(profiler);
            Assert::AreEqual(5, static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()), L"next tick recovers");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // With more busy threads than the 100 slots and an idle set that changes every tick, the sampler visits
        // the least recently visited busy threads first. A busy thread (CPU advanced since its last visit, so it is
        // never skipped as idle) therefore waits at most ceil((N-1)/cap) busy ticks, N = enumerated threads (no new
        // threads here), and its CPU baseline is never pruned: every revisit ships exactly the CPU used since the
        // previous visit, never -1. Phases: warm-up; a deterministic idle pattern that starves thread 124 under a
        // positional rotation (its walk-list position always lands just past the window); 60 seeded-random ticks;
        // drain; then 10 ticks of 80 busy threads, all visited every tick.
        TEST_METHOD(walk_list_over_capacity_changing_idle_set_no_busy_thread_starves)
        {
            const size_t n = 250;
            const size_t cap = 100;
            const size_t bound = (n - 1 + cap - 1) / cap; // ceil((N-1)/cap) == 3
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(MakeAlignedThreads(n));

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);

            // Cumulative CPU per thread; every read within one tick sees the same total.
            std::vector<int64_t> cpu(n, 0);
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                const size_t index = AlignedIndex(tid);
                if (index < n)
                {
                    s.StartStamp = tid;
                    s.CpuNanos = cpu[index];
                }
                return s;
            });
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; }); // run state not under test

            std::vector<bool> everVisited(n, false);
            std::vector<int64_t> cpuAtVisit(n, 0);
            std::vector<size_t> streak(n, 0); // consecutive busy ticks unvisited
            int tickNo = 0;

            // Burn CPU for `burns`, run one tick, check it, return how many threads were walk candidates.
            auto runTick = [&](const std::vector<bool>& burns) -> size_t
            {
                ++tickNo;
                for (size_t i = 0; i < n; ++i)
                {
                    if (burns[i])
                    {
                        cpu[i] += 1000 + static_cast<int64_t>(i);
                    }
                }
                // Walk candidate: never visited (uncached) or CPU advanced since its last visit (not idle).
                std::vector<bool> candidate(n, false);
                size_t candidates = 0;
                for (size_t i = 0; i < n; ++i)
                {
                    candidate[i] = !everVisited[i] || cpu[i] != cpuAtVisit[i];
                    candidates += candidate[i] ? 1 : 0;
                }

                Tick(profiler);

                const auto tids = profiler.CapturedOsThreadIdsForTesting();
                const auto deltas = profiler.CapturedCpuDeltasForTesting();
                Assert::AreEqual(tids.size(), deltas.size());
                std::vector<bool> visited(n, false);
                for (size_t k = 0; k < tids.size(); ++k)
                {
                    const size_t index = AlignedIndex(tids[k]);
                    Assert::IsTrue(index < n, L"captured tid is one of the scripted threads");
                    Assert::IsFalse(visited[index], L"no thread is visited twice in one tick");
                    visited[index] = true;
                }
                for (size_t i = 0; i < n; ++i)
                {
                    if (candidate[i] && !visited[i])
                    {
                        ++streak[i];
                        if (streak[i] > bound)
                        {
                            wchar_t message[160];
                            swprintf_s(message, L"tick %d: busy thread %u unvisited for %u busy ticks (bound %u)",
                                tickNo, static_cast<unsigned>(i), static_cast<unsigned>(streak[i]), static_cast<unsigned>(bound));
                            Assert::Fail(message);
                        }
                    }
                    else if (visited[i])
                    {
                        streak[i] = 0;
                    }
                }
                for (size_t k = 0; k < tids.size(); ++k)
                {
                    const size_t index = AlignedIndex(tids[k]);
                    Assert::IsTrue(candidate[index], L"only walk candidates are visited");
                    if (everVisited[index])
                    {
                        Assert::AreEqual(cpu[index] - cpuAtVisit[index], deltas[k],
                            L"baseline never pruned: a revisit ships all CPU since the previous visit");
                    }
                    else
                    {
                        Assert::AreEqual(int64_t{ -1 }, deltas[k], L"first visit: no baseline");
                    }
                    everVisited[index] = true;
                    cpuAtVisit[index] = cpu[index];
                }
                const size_t expectedVisits = candidates < cap ? candidates : cap;
                Assert::AreEqual(expectedVisits, tids.size(), L"min(candidates, capacity) threads visited");
                Assert::AreEqual(static_cast<int>(n - candidates), static_cast<int>(profiler.LastTickIdleSkippedCountForTesting()),
                    L"every non-candidate is skipped as idle");
                Assert::AreEqual(static_cast<int>(candidates - expectedVisits), static_cast<int>(profiler.LastTickDeferredCountForTesting()));
                return candidates;
            };

            // Warm-up: nothing burns; the uncached threads are walked until every thread has been visited once.
            const std::vector<bool> none(n, false);
            for (int t = 0; t < 3; ++t)
            {
                runTick(none);
            }
            for (size_t i = 0; i < n; ++i)
            {
                Assert::IsTrue(everVisited[i], L"warm-up visits every thread");
            }

            // Deterministic pattern: 101 busy threads per tick -- thread 124, the 47-j threads before it and the
            // 53+j after it. Under a positional rotation (offset 250 + 100j over a 101-entry walk list) the one
            // excluded position is 47-j, exactly thread 124's position, so it would never be visited.
            const size_t starved = 124;
            for (size_t j = 0; j < 20; ++j)
            {
                std::vector<bool> burns(n, false);
                burns[starved] = true;
                for (size_t i = 0; i < 47 - j; ++i)
                {
                    burns[i] = true;
                }
                for (size_t i = 125; i < 178 + j; ++i)
                {
                    burns[i] = true;
                }
                Assert::AreEqual(size_t{ 101 }, runTick(burns), L"pattern: 101 walk candidates");
            }

            // Seeded-random idle sets with a varying busy fraction.
            uint64_t rng = 0x5EED5EEDull;
            for (int t = 0; t < 60; ++t)
            {
                const uint64_t pct = 10 + ContinuousProfiler::NextJitterRandom(rng) % 90;
                std::vector<bool> burns(n, false);
                for (size_t i = 0; i < n; ++i)
                {
                    burns[i] = ContinuousProfiler::NextJitterRandom(rng) % 100 < pct;
                }
                runTick(burns);
            }

            // Drain the deferred threads (nothing burns), then 10 ticks of 80 busy threads: all visited every tick.
            int drainTicks = 0;
            while (runTick(none) != 0)
            {
                ++drainTicks;
                Assert::IsTrue(drainTicks <= static_cast<int>(bound) + 1, L"the deferred threads drain within the bound");
            }
            std::vector<bool> eighty(n, false);
            for (size_t i = 0; i < 80; ++i)
            {
                eighty[i] = true;
            }
            for (int t = 0; t < 10; ++t)
            {
                Assert::AreEqual(size_t{ 80 }, runTick(eighty));
                Assert::AreEqual(size_t{ 80 }, profiler.CapturedCountForTesting(), L"under capacity: every busy thread visited");
            }

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }

        // A walked thread that is never captured -- its DoStackSnapshot always fails, or its GetThreadInfo fails
        // (synthetic tid, never cached) -- is still stamped as visited, so it cannot hold its least-recently-visited
        // priority forever. 100 such threads plus one healthy busy thread last in walk order: 101 candidates over
        // 100 slots, so the healthy thread waits at most ceil((N-1)/cap) == 1 busy tick.
        TEST_METHOD(walk_list_over_capacity_never_captured_threads_do_not_starve_healthy_thread)
        {
            const size_t failing = 100;
            const size_t cap = 100;
            const size_t bound = (failing + 1 - 1 + cap - 1) / cap; // 1
            auto scripts = MakeAlignedThreads(failing + 1);
            for (size_t i = 0; i < failing; ++i)
            {
                if (i % 5 < 3)
                {
                    scripts[i].FailImmediately = true;
                    scripts[i].HrIfNoAbort = E_FAIL;
                }
                else
                {
                    scripts[i].FailGetThreadInfo = true;
                }
            }
            const DWORD healthy = AlignedTid(failing);
            ScriptableSuspendResumeCorProfilerInfo corProfilerInfo; // must outlive the profiler
            corProfilerInfo.SetScripts(scripts);

            ContinuousProfiler profiler;
            profiler.Init(&corProfilerInfo, /*isCoreClr*/ true);
            int64_t healthyCpu = 0;
            profiler.SetCpuSampleReaderForTesting([&](DWORD tid)
            {
                ContinuousProfiler::ThreadCpuSample s;
                if (tid == healthy)
                {
                    s.StartStamp = tid;
                    s.CpuNanos = healthyCpu;
                }
                return s;
            });
            profiler.SetOnCpuCounterForTesting([](DWORD, int) -> int64_t { return -1; });

            size_t streak = 0;
            int visits = 0;
            for (int tick = 1; tick <= 12; ++tick)
            {
                healthyCpu += 1000;
                Tick(profiler);
                const auto tids = profiler.CapturedOsThreadIdsForTesting();
                const bool visited = std::count(tids.begin(), tids.end(), healthy) == 1;
                streak = visited ? 0 : streak + 1;
                visits += visited ? 1 : 0;
                if (streak > bound)
                {
                    wchar_t message[128];
                    swprintf_s(message, L"tick %d: healthy thread unvisited for %u busy ticks (bound %u)",
                        tick, static_cast<unsigned>(streak), static_cast<unsigned>(bound));
                    Assert::Fail(message);
                }
                Assert::AreEqual(1, static_cast<int>(profiler.LastTickDeferredCountForTesting()), L"101 candidates over 100 slots");
            }
            Assert::IsTrue(visits >= 6, L"the healthy thread is visited at least every other tick");

            profiler.SetCpuSampleReaderForTesting(nullptr);
            profiler.SetOnCpuCounterForTesting(nullptr);
            profiler.Shutdown();
        }
    };
}}}
