/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <iterator>
#include <limits>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <thread>
#include <unordered_map>
#include <utility>
#include <vector>

#include <cor.h>
#include <corprof.h>

#ifdef PAL_STDCPP_COMPAT
// Linux: /proc/self/task/<tid>/comm is the OS-tid-keyed source of a thread's name (pthread_getname_np
// needs a pthread_t, which we do not have for an arbitrary sampled OS thread id). Read AFTER resume.
// /proc/self/task/<tid>/schedstat (per-thread CPU time in ns) and /stat (creation stamp, plus the
// utime/stime fallback when schedstat is unreadable) are read via the same <cstdio> API;
// sysconf(_SC_CLK_TCK) converts stat's clock-tick fields to nanoseconds.
#include <cstdio>
#include <unistd.h>
#endif

#include "../Logging/Logger.h"
#include "namecache.h"
#include "ThreadDescriptionResolver.h"
#include "OnCpuCounterReader.h"
#include "ProcCpuSampleParser.h"
#include "../SignatureParser/SignatureParser.h"
#include "../SignatureParser/SignatureFormatting.h"
#include "../Profiler/CorTokenResolver.h"
#include "SampleBufferQueue.h"
#include "SampleBufferWriter.h"
#include "SuspendMutex.h"
#include "TraceContextMap.h"
#include "AgentWorkMap.h"
#include "RetiredSpanRegistry.h"
#include "PendingPushMap.h"

// Always-on counterpart to the collector-driven ThreadProfiler: a long-lived worker thread samples
// every managed thread on a fixed interval, instead of a single on-demand profile. Lifecycle
// (Init/Start/Stop/Shutdown) and capture shape mirror ThreadProfiler (see ThreadProfiler.h).
//
// Suspend rule (referenced throughout this file): while the runtime is suspended, code may take ZERO
// heap allocations, ZERO locks, and must not log -- any of those can deadlock against a frozen app
// thread holding the CRT heap lock, a metadata lock, or StdLog's mutex. Only wait-free/lock-free reads
// and writes into preallocated buffers are safe there; everything else (metadata resolution, name
// formatting, logging, /proc reads) is deferred to run POST-RESUME.
namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    class ContinuousProfiler
    {
    public:
        // Called during Profiler Initialize. Like ThreadProfiler::Init, this does no heavy lifting --
        // it only stores the ICorProfilerInfo4 interface and probes for ICorProfilerInfo10 (needed for
        // SuspendRuntime/ResumeRuntime on CoreCLR). It never starts threads or allocates resources.
        //
        // isCoreClr (from CorProfilerCallbackImpl::SetClrType) is what CaptureAllThreads gates
        // SuspendRuntime on -- NOT PAL_STDCPP_COMPAT/OS. ICorProfilerInfo10::SuspendRuntime is a
        // corprof.h COM API available on Windows CoreCLR exactly as on Linux CoreCLR; .NET Framework
        // has no runtime-wide suspend and relies solely on DoStackSnapshot's own per-thread suspend.
        void Init(ICorProfilerInfo4* corProfilerInfo, bool isCoreClr) noexcept
        {
            LogInfo(L"Initializing ContinuousProfiler");

            if (corProfilerInfo == nullptr)
            {
                LogError(L"CP: Init called with a null ICorProfilerInfo4; Continuous Profiling cannot run.");
                return;
            }

            _corProfilerInfo = corProfilerInfo;
            _isCoreClr = isCoreClr;

            HRESULT corProfilerInfoInitResult = corProfilerInfo->QueryInterface(__uuidof(ICorProfilerInfo10), (void**)&_corProfilerInfo10);
            if (SUCCEEDED(corProfilerInfoInitResult)) {
                LogInfo(L"CP: ICorProfilerInfo10 available");
            }
            else {
                LogInfo(L"CP: ICorProfilerInfo10 not available: ", std::hex, std::showbase, corProfilerInfoInitResult,
                    std::resetiosflags(std::ios_base::basefield | std::ios_base::showbase));
            }
        }

        // Begin (or resume) periodic sampling on the given interval. Lazily creates the worker thread
        // if it is not already running (the thread lives until Shutdown()); records the sampling
        // interval; and clears any prior stop so the worker resumes sampling.
        // Returns S_OK on success (worker running and sampling armed), or an HRESULT failure the managed
        // ContinuousProfilingService treats like a thrown P/Invoke exception (log, unwind, do not arm the
        // drain schedule -- see StartLocked).
        HRESULT Start(uint32_t intervalMs) noexcept
        {
            // Same guard as ThreadProfiler::RequestProfile. The exported entry point only checks that the
            // profiler singleton exists (it is set in the ctor), which leaves a window before Initialize()
            // reaches Init() where a managed Start would arm sampling and spawn a worker that can never
            // sample -- silently collecting nothing for the life of the session. Refuse loudly instead.
            if (_corProfilerInfo == nullptr)
            {
                LogError(L"CP: ", __func__, L" called without proper initialization. (corProfilerInfo)");
                return E_POINTER;
            }

            // Serialize the whole lifecycle with Stop()/Shutdown() (see _mtx_lifecycle). Without it,
            // two concurrent Start()s could both observe _workerThread.joinable()==false and each
            // assign a std::thread over what becomes a joinable thread -> std::terminate() (host
            // crash); and a Start() racing Shutdown()'s join()/flag-reset could spawn a worker that
            // immediately parks on a stale _shuttingDown while _workerThread stays joinable, leaving
            // CP permanently dead with no future Start() able to respawn.
            //
            // Declared BEFORE the try (not inside it) so it is held continuously across BOTH the happy
            // path AND the catch handler's failure cleanup. A lock scoped inside the try would be released
            // by stack unwinding the instant std::thread construction throws -- BEFORE control reaches the
            // catch -- so the catch's _samplingActive reset would then run with NO lifecycle lock held. A
            // concurrent Start() on another thread could acquire the now-free mutex in that gap, spawn a
            // worker, and set _samplingActive=true, only for this thread's late catch to clobber it back to
            // false: the successful start is silently disarmed (worker alive, flag says inactive) -- the
            // exact "armed-but-dead" outage this serialization exists to prevent, reached from the failure
            // path. The general invariant: a lock meant to serialize a lifecycle operation must be held for
            // the ENTIRE operation, its failure-cleanup path included, not just the happy-path portion.
            std::lock_guard<std::mutex> lifecycle(_mtx_lifecycle);

            try
            {
                _intervalMs.store(std::max<uint32_t>(intervalMs, MinIntervalMs));

                // Session-start reference for the first-capture CPU recovery, in the clock domain of each
                // thread's creation stamp. A thread created at/after it is credited its full since-creation CPU
                // on first capture; one older than it keeps -1. Captured only on the inactive -> active
                // transition (and zeroed in ReleaseSamplingResources on Stop/Shutdown), so a stop/start -- which
                // drops the CPU baselines -- does not re-credit a thread that merely lived through the pause,
                // while a Start() on an already-active session (baselines kept) does not move it. _samplingActive
                // only changes under _mtx_lifecycle outside test seams, and that lock is held here, so this read
                // cannot race a transition.
                if (!_samplingActive.load())
                {
                    CaptureSessionStartReference();
                }

                // A fresh start retires the previous session's agent-work depths. SetAgentWork/ResetAgentWork
                // drive a per-thread nesting-DEPTH counter that is never tombstoned, so an increment orphaned
                // by a managed-side lifecycle race would otherwise keep that thread tagged as agent work --
                // and its samples filtered out of the profile -- for the rest of the process. Bumping the
                // generation here, BEFORE sampling is armed, invalidates every prior-session depth at once and
                // bounds any such leak to the session that caused it. See AgentWorkMap::NewGeneration for why
                // this touches no slot and is safe against a concurrent suspended-runtime reader.
                _agentWork.NewGeneration();

                // Allocate the retired-span table on first start. Deliberately lazy: a process that never
                // enables continuous profiling must not pay for it, matching the managed side's lazy drain
                // buffer. Idempotent across restarts, and the contents are deliberately KEPT across a
                // stop/start -- unlike a per-thread slot, a retirement records a fact about a transaction
                // that really ended, which stays true forever, so there is no generation concept here.
                if (!_retiredSpans.EnsureAllocated())
                {
                    LogWarn(L"CP: could not allocate the retired-span registry; samples may be linked to "
                        L"already-ended spans until the next successful start. "
                        L"** THIS MAY RESULT IN INCORRECT TRACE CORRELATION **");
                }

                // Allocate the pending-push cells on the same terms. A failure here is strictly less severe
                // than the registry's: it only widens the residual window compaction cannot see into (see
                // PendingPushMap.h), rather than disabling rejection outright.
                if (!_pendingPushes.EnsureAllocated())
                {
                    LogWarn(L"CP: could not allocate the pending-push cell table; the compaction pass "
                        L"cannot observe in-flight trace-context pushes, so a sample may briefly be linked "
                        L"to an already-ended span. ** THIS MAY RESULT IN INCORRECT TRACE CORRELATION **");
                }

                // A fresh start also retires every trace-context link stored by the previous session. A
                // managed-side reset orphaned by a stop/start race leaves a live thread's slot holding the
                // old session's (traceId, spanId), which the sampler would otherwise ship on new profile
                // data until that thread's next SetTraceContext. Bumping the generation invalidates them
                // all at once; see TraceContextMap::NewGeneration for why no slot is touched.
                _traceContexts.NewGeneration();

                // Publish under _mtx_wake and notify so the flag change is visible to the worker's wait
                // predicate and the notification cannot be lost against a worker between evaluating that
                // predicate and blocking. Since CompactRetiredSpansIfDue the paused wait has a
                // CompactionIntervalMs timeout, so a lost signal here delays the resume by up to that
                // interval rather than stranding it -- but do NOT weaken this to an unlocked store on
                // that basis: a resume silently deferred by seconds is a real gap in collection.
                {
                    std::lock_guard<std::mutex> l(_mtx_wake);
                    _samplingActive.store(true);
                }
                _cv_wake.notify_one();

                if (!_workerThread.joinable())
                {
                    LogTrace(L"CP: starting sampling thread");

                    // Test seam (default-inert): drive Start()'s std::thread-creation failure path
                    // deterministically, without having to actually exhaust OS thread resources. One-shot
                    // -- the exchange clears it as it throws, so only the immediately-following Start()
                    // fails. See SetFailWorkerCreationForTesting.
                    if (_failWorkerCreationForTesting.exchange(false))
                    {
                        throw std::runtime_error("CP: forced worker-thread creation failure (test seam)");
                    }

                    _workerThread = std::thread(&ContinuousProfiler::SamplingThreadStart, this);
                    std::this_thread::yield();
                }

                return S_OK;
            }
            catch (const std::exception& ex)
            {
                // std::thread creation can throw std::system_error (e.g. resource exhaustion). Without
                // this, Start() would leave _samplingActive=true with no worker thread -- armed-but-dead
                // and silent, with CP collecting nothing until some later Start(). Reset the flag so the
                // session is cleanly stopped (a subsequent Start() re-arms and respawns the worker) and
                // log so the outage is operator-visible instead of a silent gap.
                //
                // This cleanup runs while _mtx_lifecycle is STILL held (it was acquired before the try and
                // is not released until this catch returns), so it is serialized against a concurrent
                // Start()/Stop()/Shutdown() exactly like the happy path is. A racing Start() that acquired
                // _mtx_lifecycle first would have fully spawned its worker and released the lock before we
                // even enter here; one that has not yet acquired it cannot until we return -- so this store
                // can never clobber another caller's successful start. Lock order stays _mtx_lifecycle ->
                // _mtx_wake, matching Stop()/Shutdown(); no inversion is introduced.

                // Test seam (default-inert): observe the lock state during this cleanup -- on the failing
                // thread, while _mtx_lifecycle is still held -- BEFORE the flag reset below. See
                // SetOnStartCatchForTesting.
                if (_onStartCatchForTesting)
                {
                    _onStartCatchForTesting();
                }

                {
                    std::lock_guard<std::mutex> l(_mtx_wake);
                    _samplingActive.store(false);
                }
                LogError(L"CP: failed to start sampling thread: ", ex.what());

                // The session was cleanly rolled back above; tell managed code to unwind rather than arm
                // a drain schedule over a sampler that isn't running.
                return E_FAIL;
            }
        }

        // Stop sampling but keep the worker thread alive (idle, waiting for the next Start()). The
        // thread is only torn down by Shutdown(). Also reclaims the session's sampling buffers so a
        // stopped session's peak memory shrinks back between sessions instead of staying resident
        // until Shutdown (see ReleaseSamplingResources) -- important for stop/start retunes, where a
        // server-side config change stops and restarts sampling and the process should not keep
        // holding a prior session's ~1 MB stack-walk buffer, capture slots, and multi-MB batch buffers.
        // Returns S_OK on success, or E_FAIL if freeing the session buffers threw (logged and swallowed
        // as before -- the return simply carries that fact to managed code now that the ABI can).
        HRESULT Stop() noexcept
        {
            // Serialize with Start()/Shutdown() on the lifecycle mutex (see _mtx_lifecycle) so the
            // sampling-active toggle can't interleave with a concurrent thread create/join.
            std::lock_guard<std::mutex> lifecycle(_mtx_lifecycle);
            {
                std::lock_guard<std::mutex> l(_mtx_wake);
                _samplingActive.store(false);
            }
            _cv_wake.notify_one();

            // Free the session's sampling buffers now, not at Shutdown. Correctness against the worker
            // thread (which Stop does NOT join -- it only parks it) rests on three facts:
            //   1. _samplingActive is already false (stored above under _mtx_wake), so the worker will
            //      park at the top of its loop rather than starting a new capture; and
            //   2. acquiring SuspendMutex here waits for any capture the worker is mid-way through to
            //      finish -- CaptureAllThreads holds this same mutex across its ENTIRE body, including
            //      the post-resume EncodeAndPublish, so once we hold it the worker is guaranteed to be
            //      out of CaptureAllThreads and cannot touch any buffer ReleaseSamplingResources frees; and
            //   3. SuspendMutex does NOT by itself stop a NEW capture from starting after this free -- a
            //      worker that already passed its _samplingActive check but had not yet taken SuspendMutex
            //      would acquire it once we release and re-allocate the buffers we just freed. That
            //      check-then-act race is closed on the worker's side: CaptureAllThreads re-reads
            //      _samplingActive after taking SuspendMutex and bails when it is false (which fact 1
            //      guarantees it will observe, since our store happens-before our SuspendMutex release
            //      happens-before the worker's later acquire). Fact 2 alone only prevents a free DURING a
            //      capture; fact 3 is what prevents a capture STARTING after the free.
            // _mtx_lifecycle (held above) blocks a concurrent Start() from re-arming sampling while we
            // free. Lock order is always _mtx_lifecycle -> SuspendMutex and nothing takes them the other
            // way (CaptureAllThreads takes SuspendMutex but never _mtx_lifecycle), so this can't invert.
            try
            {
                std::lock_guard<NewRelic::Profiler::SuspendMutex> suspendLock(NewRelic::Profiler::SuspendMutex::Shared());
                ReleaseSamplingResources();
            }
            catch (const std::exception&)
            {
                return E_FAIL;
            }

            return S_OK;
        }

        // Terminate the worker thread and free resources. Mirrors ThreadProfiler::Shutdown -- signals
        // shutdown, joins the worker, and resets flags so a subsequent Start() can create a fresh thread.
        // Returns S_OK on success, or E_FAIL if teardown threw (logged and swallowed as before). The
        // destructor's safety-net call ignores the result; managed Dispose logs it.
        HRESULT Shutdown() noexcept
        {
            try
            {
                // Serialize with Start()/Stop() (see _mtx_lifecycle). The signal, join, AND flag resets
                // must all happen under this lock: a Start() slipping between join() and the flag resets
                // is exactly failure mode (b) the lifecycle mutex exists to prevent.
                std::lock_guard<std::mutex> lifecycle(_mtx_lifecycle);

                SignalShutdown();

                if (_workerThread.joinable())
                {
                    _workerThread.join();  // joinable is false upon return
                    LogTrace(L"CP: sampling thread shut down");
                }
                else
                {
                    LogTrace(L"CP: ", __func__, L" called while thread is not running");
                }

                _samplingActive.store(false);
                _shuttingDown.store(false);

                // The worker is joined (or was never running), so no capture can be in flight -- free
                // the session buffers here too, matching Stop(), so a Start()->Shutdown() sequence with
                // no explicit Stop() doesn't leave them resident. No SuspendMutex needed here (unlike
                // Stop): the worker thread is gone, so nothing else can touch these buffers.
                ReleaseSamplingResources();
            }
            catch (const std::exception&)
            {
                return E_FAIL;
            }

            return S_OK;
        }

        // Drain the oldest filled sample buffer into the caller's array. This IS the native side of the
        // managed ISampleSource.ReadBatch contract: claim the oldest filled double-buffer slot, memcpy up
        // to `len` bytes into `buf`, free the slot, and return the number of bytes written (0 if no buffer
        // is ready or args are invalid). The managed BufferParser then decodes those bytes. Never throws.
        int32_t ReadThreadSamples(int32_t len, unsigned char* buf) noexcept
        {
            if (buf == nullptr || len <= 0)
            {
                return 0;
            }

            try
            {
                const int32_t bytesRead = _sampleBuffers.Read(len, buf);

                // A batch bigger than the caller's buffer is truncated by Read, which loses whole samples
                // off the tail. Latent today (the managed DrainBufferSize equals MaxBufferBytes), so a
                // report here is the only thing that would surface a divergence between the two sizes
                // instead of silently shipping partial batches. Logged once per truncating drain, not per
                // drain, so a matched pair of sizes costs nothing.
                const uint64_t truncatedBytes = _sampleBuffers.TruncatedByteCount();
                if (truncatedBytes != _reportedTruncatedBytes)
                {
                    LogWarn(L"CP: sample batch truncated to fit the reader's buffer: kept ", bytesRead,
                        L" byte(s), dropped ", truncatedBytes - _reportedTruncatedBytes, L"; ",
                        _sampleBuffers.TruncatedBatchCount(), L" batch(es) truncated so far");
                    _reportedTruncatedBytes = truncatedBytes;
                }

                return bytesRead;
            }
            catch (...)
            {
                LogTrace(L"CP: exception draining sample buffer");
            }

            return 0;
        }

        // Record the calling MANAGED thread's active distributed-tracing context so the next sample of
        // that thread can be correlated to its trace/span. Called from arbitrary app threads. Keyed by
        // the CLR ThreadID (ICorProfilerInfo::GetCurrentThreadID)
        // -- the SAME id space the sampler already holds for each thread from EnumThreads -- and stored
        // in a lock-free, suspend-safe map (see TraceContextMap.h) so it can be read while the runtime is
        // suspended without deadlock.
        // These four seam methods can't meaningfully fail (a lock-free map write), but return HRESULT so
        // the whole CP ABI is uniform rather than a mixed void/HRESULT surface.
        HRESULT SetTraceContext(int64_t traceIdHigh, int64_t traceIdLow, int64_t spanId) noexcept
        {
            const ThreadID tid = CurrentManagedThreadId();
            _traceContexts.Set(tid, traceIdHigh, traceIdLow, spanId);

            // Diagnostic (throttled): prove the setter fires with non-zero ids. Only a real
            // (non-zero) trace context is worth logging; the noisy zero-clears are ignored here.
            if ((traceIdHigh != 0 || traceIdLow != 0 || spanId != 0) && ShouldLogPushDiagnostic())
            {
                LogTrace(L"[ContinuousProfiling] pushed trace context tid=", tid, L" traceHi=", traceIdHigh,
                    L" traceLo=", traceIdLow, L" span=", spanId);
            }

            return S_OK;
        }

        // Clear the calling managed thread's active trace context (its transaction/segment ended).
        // Subsequent samples of the thread carry zeros -> no link -- until the next SetTraceContext.
        HRESULT ResetTraceContext() noexcept
        {
            _traceContexts.Reset(CurrentManagedThreadId());
            return S_OK;
        }

        // Record that every span id in `spanIds` has ENDED, so no later sample can be linked to it.
        // Called once per terminating transaction, with that transaction's already-materialized span ids,
        // from whatever thread terminated it -- the completing app thread, or the GC FINALIZER THREAD for
        // a transaction that was reaped rather than ended cleanly. So: never blocks, never throws, never
        // allocates, and takes no lock any app thread could be holding while suspended.
        //
        // This is the cross-thread half of the fix. ResetTraceContext (above) stays and is still the cheap
        // common case -- a segment ending on the same thread that pushed it clears that thread's own slot
        // directly. RetireSpans covers what ResetTraceContext structurally cannot: the pushing thread
        // never runs any completion code, so its slot is never cleared and keeps linking samples to a
        // finished transaction for as long as the thread stays idle. The two are complementary.
        //
        // Returns S_OK even when an individual insert was dropped: a dropped retirement is warned about
        // and counted here rather than surfaced to managed code, which has no useful recovery. Overflow is
        // never silent.
        HRESULT RetireSpans(const int64_t* spanIds, int32_t count) noexcept
        {
            if (count <= 0)
            {
                return S_OK; // nothing to retire (a transaction with no materialized spans).
            }

            if (spanIds == nullptr)
            {
                return E_INVALIDARG;
            }

            for (int32_t i = 0; i < count; ++i)
            {
                _retiredSpans.TryInsert(spanIds[i]);
            }

            ReportRetiredSpanOverflowIfNeeded();
            return S_OK;
        }

        // Hand the CALLING managed thread the address of its pending-push cell: the one place it can
        // publish "I am about to push span S" before it starts the push, so a compaction pass can see the
        // intent that no TraceContextMap slot yet reflects. See PendingPushMap.h for why this is a separate
        // map keyed by ThreadID rather than a field in a TraceContextMap slot -- a cached pointer into a
        // slot would dangle into a DIFFERENT thread's slot once the original slot is tombstoned and
        // reclaimed, turning every later write into a foreign write.
        //
        // Expected to be called ONCE per managed thread; the returned address stays valid until that thread
        // exits (ThreadDestroyed -> Forget). A failure is benign: the caller pushes without publishing its
        // intent, which is the pre-cell behaviour, so it is reported but not warned about on every thread.
        HRESULT GetPendingPushCell(void** cellOut) noexcept
        {
            if (cellOut == nullptr)
            {
                return E_POINTER;
            }

            *cellOut = nullptr;

            int64_t* cell = _pendingPushes.CellFor(CurrentManagedThreadId());
            if (cell == nullptr)
            {
                return E_FAIL; // table unallocated, probe budget exhausted, or no resolvable ThreadID.
            }

            *cellOut = cell;
            return S_OK;
        }

        // Mark the calling managed thread as one level deeper into agent-owned background dispatch
        // (Scheduler wraps its own timer-callback invocation with this -- see AgentWorkMap.h for why a
        // thread-IDENTITY signal, not frame text, is needed to catch parked agent threads). Nesting-safe.
        HRESULT SetAgentWork() noexcept
        {
            _agentWork.Increment(CurrentManagedThreadId());
            return S_OK;
        }

        // Mark the calling managed thread one level shallower. Must be paired 1:1 with SetAgentWork.
        HRESULT ResetAgentWork() noexcept
        {
            _agentWork.Decrement(CurrentManagedThreadId());
            return S_OK;
        }

        // CLR ThreadIDs are recycled (a ThreadID is really a Thread* value), so a thread that dies
        // without ever calling ResetTraceContext/ResetAgentWork itself (killed mid-transaction, or
        // mid- Scheduler callback) would otherwise leave its slot in _traceContexts / _agentWork live
        // forever. A later, unrelated thread allocated at the same address would then inherit the
        // dead thread's trace-context link (H4a) or its agent-work depth (H4b) -- and with
        // _agentWork never freeing slots at all, unbounded thread churn over a long-running process
        // exhausts its fixed table. Called from CorProfilerCallbackImpl::ThreadDestroyed, on
        // whichever thread the CLR invokes that callback on -- never the dying thread itself, so
        // there is no race with the dying thread's own last Set/Increment.
        //
        // Reset/Forget below are therefore cross-thread calls into maps documented as
        // single-writer-per-slot; they rely on this method running only once the target thread has
        // already exited (see TraceContextMap::Reset / AgentWorkMap::Forget for the CLR guarantee this
        // is based on). If ThreadDestroyed is ever deferred, dispatched off this callback thread, or
        // invoked speculatively before the thread fully exits, that invariant -- and this method's
        // safety -- would need to be re-examined.
        void ThreadDestroyed(ThreadID threadId) noexcept
        {
            _traceContexts.Reset(threadId);
            _agentWork.Forget(threadId);
            // Releases the dead thread's pending-push cell, so a later thread reusing the recycled
            // ThreadID cannot inherit a stale in-flight span id (which would pin that span's registry
            // entry forever) and so the fixed table does not fill over a process's thread-pool churn.
            _pendingPushes.Forget(threadId);
        }

        // A CLR unload (collectible ALC, module, or class) frees the MethodDesc*/Module* allocations
        // _nameCache is keyed by raw address of, and the allocator can reissue those addresses to new code
        // -- a stale cache hit would then report the wrong name forever. Called from arbitrary CLR unload
        // callback threads, so this only flags a pending invalidation rather than touching the not-thread-
        // safe, worker-owned _nameCache directly; the worker clears it at the top of its next capture tick
        // (see CaptureAllThreads). Always a full clear (no cheap way to drop just one module's entries) --
        // the bounded LRU re-populates lazily. Never throws.
        void InvalidateNameCache() noexcept
        {
            // release-paired with the two acquire reads on the worker (the tick-top exchange and the
            // post-resume ResolveCapturedFrames load): once either read observes true, everything this
            // unload callback did is ordered before the worker's decision to clear / emit-unknown.
            _nameCacheInvalidationPending.store(true, std::memory_order_release);
        }

        // Test seam: report whether the sampler worker thread currently exists (is joinable), read
        // under the lifecycle mutex so it observes a consistent state relative to Start()/Shutdown().
        // Exists to let the native lifecycle unit test assert that a post-Shutdown Start() can respawn
        // the worker (the flag-reset-under-lock property) without piercing encapsulation elsewhere.
        bool IsWorkerThreadRunning() noexcept
        {
            std::lock_guard<std::mutex> lifecycle(_mtx_lifecycle);
            return _workerThread.joinable();
        }

        // Test seam: whether sampling is currently armed. Lets a lifecycle test assert the "armed-but-dead"
        // invariant -- a live worker must never coexist with _samplingActive==false.
        bool IsSamplingActiveForTesting() const noexcept
        {
            return _samplingActive.load();
        }

        // Test seam: force the NEXT worker-thread creation inside Start() to throw, so a lifecycle test can
        // drive Start()'s failure/catch path deterministically without actually exhausting OS thread
        // resources. One-shot -- Start() clears it as it throws, so only the immediately-following Start()
        // fails.
        void SetFailWorkerCreationForTesting() noexcept
        {
            _failWorkerCreationForTesting.store(true);
        }

        // Test seam: callback invoked at the very top of Start()'s catch handler -- on the failing thread,
        // while _mtx_lifecycle is still held, and BEFORE the _samplingActive failure reset. Lets a lifecycle
        // test observe, from a PROBE thread, whether that failure cleanup runs under the lifecycle lock
        // (a probe's try_lock should fail while the lock is held across the whole try/catch).
        void SetOnStartCatchForTesting(std::function<void()> hook)
        {
            _onStartCatchForTesting = std::move(hook);
        }

        // Test seam: install a callback fired PARTWAY through the per-session reservation block in
        // CaptureAllThreads -- after the _capture temp is built but before the _resolved temp -- so a test
        // can throw there (modeling a bad_alloc on a memory-capped container) to assert the all-or-nothing
        // invariant: the member vectors are left untouched on a mid-block failure, and a subsequent tick
        // retries and completes the full reservation. Pass nullptr to clear.
        void SetReservationFailpointForTesting(std::function<void()> hook)
        {
            _reservationFailpointForTesting = std::move(hook);
        }

        // Test seam: install a callback fired INSIDE the stop-the-world window in CaptureAllThreads --
        // after SuspendRuntime succeeds, in the try block that wraps ProfileAllThreads -- so a test can
        // throw there (modeling a capture that faults while the runtime is suspended) to assert the
        // suspend/resume invariant under failure: the catch(...) swallows it AND ResumeRuntime still runs,
        // so an exception in the window can never leave the runtime permanently suspended (a full-process
        // hang on the next tick). Only reached on the CoreCLR suspend path. Pass nullptr to clear.
        void SetCaptureWindowFailpointForTesting(std::function<void()> hook)
        {
            _captureWindowFailpointForTesting = std::move(hook);
        }

        // Test seam (on-CPU run state): replace the counter open + read with a scripted one, called as
        // (OS tid, phase) with phase 0 = the pre-enumeration baseline and phase 1 = the read right after
        // SuspendRuntime. While set, no real handle is opened or read. Phase 1 runs INSIDE the suspend window,
        // so the stub must not allocate (read from a preset array). Install before any capture; nullptr restores.
        void SetOnCpuCounterForTesting(std::function<int64_t(DWORD, int)> counter)
        {
            _onCpuCounterForTesting = std::move(counter);
        }

        // Test seam (on-CPU run state): replace only the post-resume counter OPEN (OpenOnCpuCounter) with a
        // scripted one; the returned handle is then owned by the tid cache (closed on remap / prune / stop) and
        // read for real. Lets a test hand the cache a handle to a thread of its choosing for a given OS tid.
        // Ignored while SetOnCpuCounterForTesting is installed (that seam opens nothing). Install before any
        // capture; nullptr restores the real open.
        void SetOnCpuCounterOpenForTesting(std::function<OnCpuCounterHandle(DWORD)> open)
        {
            _onCpuCounterOpenForTesting = std::move(open);
        }

        // Test seam: tid-cache entries currently holding an open on-CPU counter handle.
        size_t OpenOnCpuCounterCountForTesting() const noexcept
        {
            size_t open = 0;
            for (const auto& cached : _tidCache)
            {
                if (cached.second.OnCpu.Valid())
                {
                    ++open;
                }
            }
            return open;
        }

        // Test seam: threads skipped as idle on the most recent tick (the BatchStats idleSkippedThreads).
        uint32_t LastTickIdleSkippedCountForTesting() const noexcept
        {
            return _lastTickIdleSkippedCount;
        }

        // Test seam: how many times the walk-list selection (PrepareWalkList) has run -- it advances the tid-cache
        // generation exactly once per run. Lets a test observe WHEN the selection ran relative to EnumThreads
        // and SuspendRuntime by sampling it from the stub CLR's callbacks. Read-only.
        uint64_t WalkListGenerationForTesting() const noexcept
        {
            return _tidCacheGeneration;
        }

        // Test seams: per-captured-thread values from the most recent tick, in capture order. Test thread
        // only, no worker running. Stamps are post-resume (valid after a full CaptureOnceForTesting).
        std::vector<DWORD> CapturedOsThreadIdsForTesting() const
        {
            std::vector<DWORD> out;
            for (size_t i = 0; i < _capturedCount; ++i)
            {
                out.push_back(_capture[i].OsThreadId);
            }
            return out;
        }

        std::vector<uint8_t> CapturedRunStatesForTesting() const
        {
            std::vector<uint8_t> out;
            for (size_t i = 0; i < _capturedCount; ++i)
            {
                out.push_back(_capture[i].RunState);
            }
            return out;
        }

        std::vector<int64_t> CapturedThreadStampsForTesting() const
        {
            std::vector<int64_t> out;
            for (size_t i = 0; i < _capturedCount && i < _resolved.size(); ++i)
            {
                out.push_back(_resolved[i].ThreadStamp);
            }
            return out;
        }

        std::vector<int64_t> CapturedCpuDeltasForTesting() const
        {
            std::vector<int64_t> out;
            for (size_t i = 0; i < _capturedCount && i < _resolved.size(); ++i)
            {
                out.push_back(_resolved[i].CpuDeltaNanos);
            }
            return out;
        }

        // Test seam: the CPU-baseline prune horizon EnrichCapturedThreads would use for the tick just
        // captured -- the same expression, so a test can assert it tracks the live thread count and the
        // capture capacity.
        uint64_t CpuBaselinePruneHorizonForTesting() const noexcept
        {
            return CurrentCpuBaselinePruneHorizon();
        }

        // Test seam: valid captured threads from the most recent tick, and how many enumerated threads it
        // deferred (the BatchStats `deferred` count). Test thread only, no worker running.
        size_t CapturedCountForTesting() const noexcept
        {
            return _capturedCount;
        }

        uint32_t LastTickDeferredCountForTesting() const noexcept
        {
            return _lastTickDeferredCount;
        }

        // Test seam: current slot counts of the two per-session capture vectors. Lets a test prove a
        // mid-block reservation failure left BOTH untouched (still 0), never a torn
        // _capture==ThreadCountForReservation / _resolved==0 state. Read on the test thread only (no worker
        // running), so the plain reads are race-free.
        size_t CaptureSlotCountForTesting() const noexcept
        {
            return _capture.size();
        }

        size_t ResolvedSlotCountForTesting() const noexcept
        {
            return _resolved.size();
        }

        // Test seam: whether the per-session reservation is fully complete AND internally consistent --
        // both vectors sized to ThreadCountForReservation and every per-slot FunctionIds/Frames buffer
        // reserved to at least MaxStackFramesSupported (so no push_back can reallocate inside the suspend
        // window). Lets a test assert a retry tick after a failed one finishes the whole block.
        bool ReservationIsFullyCompleteForTesting() const noexcept
        {
            if (_capture.size() != ThreadCountForReservation || _resolved.size() != ThreadCountForReservation)
            {
                return false;
            }
            for (const auto& slot : _capture)
            {
                if (slot.FunctionIds.capacity() < MaxStackFramesSupported)
                {
                    return false;
                }
            }
            for (const auto& slot : _resolved)
            {
                if (slot.Frames.capacity() < MaxStackFramesSupported)
                {
                    return false;
                }
            }
            return true;
        }

        // Test seam: try to acquire the lifecycle mutex WITHOUT blocking, releasing it immediately if
        // acquired; returns whether the acquisition succeeded. MUST be called from a thread OTHER than any
        // thread already holding _mtx_lifecycle (std::mutex::try_lock on a mutex the caller already owns is
        // undefined behavior). Used by a probe thread to prove Start()'s failure cleanup holds the lock.
        bool TryLockLifecycleForTesting()
        {
            if (_mtx_lifecycle.try_lock())
            {
                _mtx_lifecycle.unlock();
                return true;
            }
            return false;
        }

        // Test seam: run exactly one capture pass synchronously on the CALLING thread, without a worker
        // thread. Arms _samplingActive first (a real capture only runs while sampling is active -- see the
        // TOCTOU re-check in CaptureAllThreads), so this drives the normal active-capture path. Under the
        // lifecycle stub (no ICorProfilerInfo10, isCoreClr == false) it allocates the per-session buffers
        // (_stackwalk, _capture, _resolved, _threadList) and publishes one (empty) batch into the
        // sample-buffer queue, all without ever suspending a runtime -- letting a lifecycle test
        // deterministically drive the allocate path so it can then assert Stop() frees it.
        void CaptureOnceForTesting()
        {
            {
                std::lock_guard<std::mutex> l(_mtx_wake);
                _samplingActive.store(true);
            }
            CaptureAllThreads();
        }

        // Test seam: reproduce the worker's already-in-flight capture that lost the check-then-act race to
        // Stop(). The real worker tests _samplingActive in SamplingThreadStart, then Stop() flips the flag
        // false and frees the session buffers before the worker's CaptureAllThreads reaches SuspendMutex.
        // This runs one capture pass WITHOUT re-arming sampling, so it stands in for that post-check,
        // post-Stop entry: with the TOCTOU re-check in place CaptureAllThreads observes _samplingActive
        // false under SuspendMutex and bails (no buffer re-allocation, no stale batch published); without
        // the re-check it would re-allocate the just-freed buffers and publish a post-stop batch.
        void CaptureAfterStopRaceForTesting()
        {
            CaptureAllThreads();
        }

        // Test seam: direct access to the name cache so a test can seed entries (as a real capture tick's
        // resolution would) and observe whether an unload signal (InvalidateNameCache) followed by a
        // capture tick actually cleared them. Touched on the test thread only, with no worker running, so
        // the otherwise worker-owned cache is race-free there.
        NameCache& NameCacheForTesting() noexcept
        {
            return _nameCache;
        }

        // Test seam: whether any of the per-session sampling buffers ReleaseSamplingResources frees are
        // currently allocated. Lets a lifecycle test assert Stop()/Shutdown() reclaim them and that a
        // subsequent capture re-allocates cleanly. Read on the test thread only, with no worker running,
        // so the plain (unsynchronized) reads of the worker-owned buffers below are race-free there.
        bool HasSamplingResourcesForTesting() const noexcept
        {
            return _stackwalk != nullptr
                || !_capture.empty()
                || !_resolved.empty()
                || _threadList.capacity() != 0
                || _encodeScratch.capacity() != 0
                || !_prevCpuSamples.empty()
                || _cpuSamplesThisTick.capacity() != 0
                || !_tidCache.empty()
                || _preTids.capacity() != 0
                || _preSkip.capacity() != 0
                || _tidSortScratch.capacity() != 0
                || _walkList.capacity() != 0
                || _walkTids.capacity() != 0
                || _walkRunStates.capacity() != 0
                || _preOnCpu.capacity() != 0
                || _preOnCpuBaselines.capacity() != 0
                || _walkOnCpu.capacity() != 0
                || _walkOnCpuBaselines.capacity() != 0
                || _walkLastVisit.capacity() != 0
                || _walkVisitScratch.capacity() != 0
                || _pendingOnCpuCloses.capacity() != 0
                || _idleSkippedTids.capacity() != 0
                || _sampleBuffers.TotalCapacityForTesting() != 0;
        }

        // Test seam: drive the real static per-frame snapshot callback (StaticStackFrameCallback) directly,
        // with no CLR, to exercise the MaxStackFramesSupported overflow abort and leaf-vs-root retention
        // (keeps the leaf-most frames on a too-deep stack). `deliveredFrames` are handed to the callback
        // leaf->root as the CLR would during DoStackSnapshot; delivery stops the instant the callback
        // returns non-S_OK, mirroring SWA_ABORT. A local heap StackWalk keeps the 128-slot buffer off the
        // test stack.
        struct StackFrameCallbackResultForTesting
        {
            std::vector<FunctionID> RetainedFunctionIds;
            bool Truncated{ false };
            TraceContext StampedContext{};
            size_t MaxFramesSupported{ MaxStackFramesSupported };
        };

        StackFrameCallbackResultForTesting DriveStackFrameCallbackForTesting(ThreadID managedTID, const std::vector<FunctionID>& deliveredFrames)
        {
            auto stackwalk = std::make_unique<StackWalk>();
            TraceContext contextOut{};
            ThreadProfile profile(managedTID, _corProfilerInfo, _nameCache, *stackwalk, _traceContexts, _retiredSpans, contextOut);

            for (const auto functionId : deliveredFrames)
            {
                if (StaticStackFrameCallback(functionId, 0, 0, 0, nullptr, &profile) != S_OK)
                {
                    // The CLR aborts the walk (SWA_ABORT) the moment the callback returns non-S_OK; stop
                    // delivering frames, just as DoStackSnapshot would.
                    break;
                }
            }

            StackFrameCallbackResultForTesting result{};
            for (auto it = std::begin(profile._stackwalk); it != profile._frameNext; ++it)
            {
                result.RetainedFunctionIds.push_back(it->functionId);
            }
            result.Truncated = profile._truncated;
            result.StampedContext = contextOut;
            return result;
        }

        // Test seam: seed a trace context for a managed thread id, so DriveStackFrameCallbackForTesting can
        // verify StaticStackFrameCallback stamps it on the FIRST callback invocation (the one point in the
        // capture that is guaranteed suspended on every platform). Wraps the same TraceContextMap::Set the
        // real accept/finish path drives.
        void SeedTraceContextForTesting(ThreadID managedTID, int64_t traceIdHigh, int64_t traceIdLow, int64_t spanId) noexcept
        {
            _traceContexts.Set(managedTID, traceIdHigh, traceIdLow, spanId);
        }

        // Test seam: retire span ids exactly as the managed transaction-end path does, so a test drives
        // the real RetireSpans -> RetiredSpanRegistry -> StaticStackFrameCallback path rather than a
        // reconstruction of it. Allocates the table because tests construct a bare profiler without
        // calling Start(), which is what allocates it in production.
        void RetireSpansForTesting(const std::vector<int64_t>& spanIds) noexcept
        {
            _retiredSpans.EnsureAllocated();
            RetireSpans(spanIds.empty() ? nullptr : spanIds.data(), static_cast<int32_t>(spanIds.size()));
        }

        // Test seam: run one compaction pass synchronously, without waiting for the sampling cadence.
        // Reclamation takes TWO consecutive clean passes (see RetiredSpanRegistry::CompactAgainst), so a
        // test that wants an entry actually reclaimed must call this twice.
        void CompactRetiredSpansForTesting() noexcept
        {
            _retiredSpans.CompactAgainst(_traceContexts, _pendingPushes);
        }

        // Test seams: OBSERVE the registry's reclamation state. Read-only -- deliberately not a way to
        // drive compaction, because the test these exist for (a_paused_sampling_worker_still_compacts...)
        // has to prove the WORKER performed the passes on its own cadence. Both underlying counters are
        // atomics, so reading them from the test thread while the worker compacts is race-free.
        uint64_t RetiredSpanReclaimedCountForTesting() const noexcept
        {
            return _retiredSpans.ReclaimedCountForTesting();
        }

        size_t RetiredSpanOccupiedCountForTesting() const noexcept
        {
            return _retiredSpans.OccupiedCountForTesting();
        }

        // Test seam: drive the real ProfileAllThreads sweep against a richer stub CLR that returns a live
        // thread list and scripted DoStackSnapshot behavior per thread (the minimal lifecycle stub
        // E_NOTIMPL's the whole capture pipeline and can only drive an empty thread list). Mirrors the
        // pre-suspend setup CaptureAllThreads does, then enumerates and sweeps, returning every counter
        // ProfileAllThreads produces plus the retained per-thread FunctionID sequences.
        struct ProfileAllThreadsResultForTesting
        {
            uint32_t FailedSnapshotCount{ 0 };
            uint32_t OverflowCount{ 0 };
            uint32_t ExceptionCount{ 0 };
            uint32_t TruncatedStackCount{ 0 };
            size_t CapturedCount{ 0 };
            std::vector<std::vector<FunctionID>> RetainedFunctionIds; // one entry per captured (retained) thread
            std::vector<DWORD> CapturedOsThreadIds; // one entry per captured (retained) thread, same order
            size_t MaxFramesSupported{ MaxStackFramesSupported };
        };

        ProfileAllThreadsResultForTesting ProfileAllThreadsForTesting()
        {
            // Mirror the pre-suspend setup CaptureAllThreads does before ProfileAllThreads: allocate the
            // reused walk buffer and size the capture slots. Kept minimal (no _resolved -- ProfileAllThreads
            // never touches it) and deliberately not sharing CaptureAllThreads' all-or-nothing reservation
            // block, so this seam cannot perturb that production path.
            if (!_stackwalk)
            {
                _stackwalk = std::make_unique<StackWalk>();
            }
            if (_capture.size() != ThreadCountForReservation)
            {
                std::vector<CapturedThread> newCapture(ThreadCountForReservation);
                for (auto& slot : newCapture)
                {
                    slot.FunctionIds.reserve(MaxStackFramesSupported);
                }
                _capture.swap(newCapture);
            }

            // Same pre-enumeration OS reads CaptureAllThreads runs (skip-idle CPU reads, on-CPU baselines).
            ReadCachedThreadsBeforeEnumeration();
            EnumerateThreadsInto(_threadList);
            // Same walk-list selection step CaptureAllThreads runs first under suspend (hash lookups only, no OS reads).
            PrepareWalkList();

            ProfileAllThreadsResultForTesting result{};
            ProfileAllThreads(result.FailedSnapshotCount, result.OverflowCount, result.ExceptionCount, result.TruncatedStackCount);
            result.CapturedCount = _capturedCount;
            for (size_t i = 0; i < _capturedCount; ++i)
            {
                result.RetainedFunctionIds.push_back(_capture[i].FunctionIds);
                result.CapturedOsThreadIds.push_back(_capture[i].OsThreadId);
            }
            return result;
        }

        // Test seam: drive the real post-resume ResolveCapturedFrames over a scripted set of per-thread
        // FunctionID sequences and return the resolved frame-name strings, so the M4b stale-FunctionID guard
        // (re-check _nameCacheInvalidationPending before every ResolveIntoCache, clear + stop on the first
        // observation) can be exercised with no live CLR. The caller seeds any pre-resolved names via
        // NameCacheForTesting() and may flip the invalidation flag mid-resolve from a stub metadata call
        // (modelling a ModuleUnloadStarted landing during the loop). Mirrors CaptureAllThreads' _capture /
        // _resolved sizing, then populates FunctionIds directly (no suspend, no walk). Test-thread only.
        std::vector<std::vector<xstring_t>> ResolveCapturedFramesForTesting(const std::vector<std::vector<FunctionID>>& threadFrames)
        {
            if (_capture.size() != ThreadCountForReservation)
            {
                std::vector<CapturedThread> newCapture(ThreadCountForReservation);
                for (auto& slot : newCapture)
                {
                    slot.FunctionIds.reserve(MaxStackFramesSupported);
                }
                _capture.swap(newCapture);
            }
            if (_resolved.size() != ThreadCountForReservation)
            {
                std::vector<ResolvedThread> newResolved(ThreadCountForReservation);
                for (auto& slot : newResolved)
                {
                    slot.Frames.reserve(MaxStackFramesSupported);
                }
                _resolved.swap(newResolved);
            }

            _capturedCount = 0;
            for (const auto& frames : threadFrames)
            {
                auto& slot = _capture[_capturedCount];
                slot.FunctionIds.assign(frames.begin(), frames.end());
                ++_capturedCount;
            }

            ResolveCapturedFrames();

            std::vector<std::vector<xstring_t>> result;
            for (size_t i = 0; i < _capturedCount; ++i)
            {
                result.push_back(_resolved[i].Frames);
            }
            return result;
        }

        // Positional round-robin capture window for a single tick -- see PlanCaptureWindow. Used ONLY by the
        // full-walk fallback (_useWalkList == false); the walk-list path selects by PlanVisits.
        struct CaptureWindow
        {
            size_t start;       // first _threadList index to visit this tick
            size_t visitCount;  // number of threads to visit this tick == min(threadCount, capacity)
            size_t nextOffset;  // rotation offset to carry into the next tick
        };

        // Plan which threads a single capture tick visits, given the live thread count, the fixed
        // capture-slot capacity, and the rotation offset carried across ticks. Pure + allocation-free
        // (scalar math only) so it is safe to call inside the suspend window; public so the native unit
        // test can exercise the rotation arithmetic directly without a live CLR (it drives no state).
        //
        // When threadCount > capacity the naive "walk _threadList from index 0, drop the rest" approach
        // drops the SAME tail of threads on every tick, because EnumThreads returns CLR ThreadStore order,
        // which is stable across ticks -- so a fixed subset (typically the newest threads) becomes a
        // permanent sampling blind spot. Advancing the start offset by visitCount each tick turns that
        // permanent drop into fair round-robin coverage: over ceil(threadCount / capacity) ticks every
        // thread is visited. When threadCount <= capacity the whole set is visited and the offset advances
        // by a full cycle (a no-op mod threadCount next tick), so an under-capacity process sees no churn.
        // Visiting exactly visitCount (<= capacity) threads also means DoStackSnapshot is never paid for a
        // thread that would only be dropped -- the old code walked every enumerated thread and discarded
        // the overflow after paying the walk cost under suspend.
        //
        // The positional guarantee only holds while the list is stable. The skip-idle walk list changes size
        // and order every tick, so a positional offset over it can miss one busy thread for many ticks --
        // which is why only the full-walk fallback (over _threadList, no skips) still uses this planner.
        static CaptureWindow PlanCaptureWindow(size_t threadCount, size_t capacity, size_t rotationOffset) noexcept
        {
            if (threadCount == 0)
            {
                return CaptureWindow{ 0, 0, rotationOffset };
            }
            const size_t start = rotationOffset % threadCount;
            const size_t visitCount = capacity < threadCount ? capacity : threadCount;
            return CaptureWindow{ start, visitCount, rotationOffset + visitCount };
        }

        // Least-recently-visited capture selection for one tick over the skip-idle walk list -- see PlanVisits.
        struct VisitPlan
        {
            uint64_t threshold; // visit every walk entry whose LastVisitTick is below this...
            size_t tieQuota;    // ...plus the first tieQuota entries (walk order) whose LastVisitTick equals it
        };

        // Plan which walk-list entries a tick visits, given each entry's LastVisitTick (index-aligned with the walk
        // list; 0 = never visited, which sorts first) and the capture capacity. Entry i is visited iff
        // lastVisitTicks[i] < threshold, or == threshold while fewer than tieQuota ties have been taken in walk
        // order -- exactly min(size, capacity) entries, the least recently visited ones. size <= capacity visits
        // everything (threshold UINT64_MAX, tieQuota size); capacity 0 visits nothing (threshold 0, tieQuota 0).
        //
        // Why: every visited thread is stamped with the tick, so each tick a busy (walked) thread is passed over,
        // `capacity` threads stamped no later than it are re-stamped after it. With no new threads (they arrive at
        // 0), a busy thread therefore waits at most ceil((N-1)/capacity) busy ticks, N = enumerated threads,
        // however the idle set changes -- within CpuBaselinePruneHorizon, so its CPU baseline survives the wait.
        //
        // Runs under suspend, from PrepareWalkList: `scratch` must already hold capacity for
        // lastVisitTicks.size() (ReserveWalkBuffers / WalkBuffersHold); it is filled by copy and reordered in place
        // by std::nth_element -- no allocation. A scratch that is too small (never in production) is not grown: the
        // plan then degrades to walk order (everything below the threshold) and ProfileAllThreads' visit cap of
        // min(size, capacity) takes the first `capacity` entries. Pure; public for the unit test.
        static VisitPlan PlanVisits(const std::vector<uint64_t>& lastVisitTicks, size_t capacity, std::vector<uint64_t>& scratch) noexcept
        {
            const size_t size = lastVisitTicks.size();
            if (size <= capacity)
            {
                return VisitPlan{ (std::numeric_limits<uint64_t>::max)(), size };
            }
            if (capacity == 0)
            {
                return VisitPlan{ 0, 0 };
            }
            if (scratch.capacity() < size)
            {
                return VisitPlan{ (std::numeric_limits<uint64_t>::max)(), capacity };
            }
            scratch.clear();
            scratch.insert(scratch.end(), lastVisitTicks.begin(), lastVisitTicks.end()); // fits: no reallocation
            const auto nth = scratch.begin() + static_cast<std::ptrdiff_t>(capacity - 1);
            std::nth_element(scratch.begin(), nth, scratch.end());
            const uint64_t threshold = *nth;
            // Everything before nth is <= threshold and everything after is >= it, so the entries strictly below
            // the threshold all sit before nth.
            size_t below = 0;
            for (auto it = scratch.begin(); it != nth; ++it)
            {
                if (*it < threshold)
                {
                    ++below;
                }
            }
            return VisitPlan{ threshold, capacity - below };
        }

        // Whether the walk-list entry with LastVisitTick `lastVisit` is one this tick visits, given the plan's
        // `threshold` and a running `tiesLeft` quota consumed in walk order. The SINGLE selection rule, shared by
        // both walk-order passes so they cannot drift: ProfileAllThreads (the stack-walk pass) and
        // ClassifyWalkOnCpuUnderSuspend (the under-suspend on-CPU counter-read pass) each iterate the walk list in
        // index order with a `tiesLeft` seeded from _visitPlan.tieQuota and call this per entry, so the set
        // ClassifyWalkOnCpuUnderSuspend reads a counter for is byte-identical to the set ProfileAllThreads walks.
        // Entries strictly below the threshold are always taken; entries equal to it are taken in walk order until
        // the tie quota is spent; entries above it are never taken (see PlanVisits for threshold/tieQuota). Pure and
        // allocation-free, so it is safe to call inside the suspend window. public for the unit test.
        static bool SelectsWalkEntry(uint64_t lastVisit, uint64_t threshold, size_t& tiesLeft) noexcept
        {
            if (lastVisit > threshold)
            {
                return false;
            }
            if (lastVisit == threshold)
            {
                if (tiesLeft == 0)
                {
                    return false;
                }
                --tiesLeft;
            }
            return true;
        }

        // The value ProfileAllThreads writes into a visited walk entry's _walkLastVisit slot under suspend, read
        // back by the post-resume stamp. Never a real tick. A function, not an in-class constant, so no use of it
        // can ODR-use a static member (see ClampTickJitterPct).
        static uint64_t VisitedThisTick() noexcept
        {
            return (std::numeric_limits<uint64_t>::max)();
        }

        // Skip-idle decision for one thread (always on): skip its stack walk only when the CPU delta since the
        // thread's last visit is known to be exactly 0. An unknown (-1) delta -- no baseline, a failed read,
        // an exited thread, or a reused tid -- is always walked. Pure.
        static bool ShouldSkipIdle(int64_t cpuDeltaNanos) noexcept
        {
            return cpuDeltaNanos == 0;
        }

        // One tick's CPU reading for an OS thread, plus the stamp identifying WHICH thread that reading
        // belongs to. OS thread ids are recycled, so the CPU total alone is not enough to compare two
        // ticks -- see ComputeCpuDeltaNanos.
        struct ThreadCpuSample
        {
            int64_t CpuNanos{ -1 }; // cumulative user+kernel CPU in nanoseconds; -1 when unavailable
            uint64_t StartStamp{ 0 }; // thread creation stamp (Windows creation FILETIME / Linux starttime); 0 when unavailable
            // Windows: the thread has exited (GetExitCodeThread reports other than STILL_ACTIVE; a non-zero
            // GetThreadTimes exit time is the fallback signal). Its tid still opens while
            // any handle -- e.g. the tid cache's on-CPU handle -- keeps the thread object alive, and it then reads its
            // final, frozen CPU total. CpuNanos stays that final total (a valid last delta). The pre-enumeration
            // probe (ReadCachedThreadsBeforeEnumeration) reads every cached entry with a non-zero tid, baseline or
            // not; an Exited reading defers the handle close and walks the thread with Unknown state. Windows-only:
            // always false on Linux, where an exited tid's /proc entry is gone and the read is already -1.
            bool Exited{ false };
        };

        // Test seam: replace the OS per-thread CPU read (ReadThreadCpuSample) with a scripted one, for both
        // the pre-suspend skip-idle read and the post-resume delta read. Both run outside the suspend window,
        // so invoking a std::function there is fine. Install before any capture runs; nullptr restores the OS read.
        void SetCpuSampleReaderForTesting(std::function<ThreadCpuSample(DWORD)> reader)
        {
            _cpuSampleReaderForTesting = std::move(reader);
        }

        // Test seam: seed the session-start reference directly, so a CaptureOnceForTesting-driven test (which
        // never runs StartLocked) can exercise FirstCaptureDelta. Units match ThreadCpuSample::StartStamp; 0
        // models "no reference captured". A real Stop()/Shutdown() still zeroes it (ReleaseSamplingResources).
        void SetSessionStartReferenceForTesting(uint64_t reference) noexcept
        {
            _sessionStartReference.store(reference, std::memory_order_relaxed);
        }

        uint64_t SessionStartReferenceForTesting() const noexcept
        {
            return _sessionStartReference.load(std::memory_order_relaxed);
        }

        // Test seam: make EncodeAndPublish emit at most `limit` samples per batch, as if the encode buffer filled
        // after them (the same truncation path, counted in truncatedThreadCount). SIZE_MAX restores the
        // production behavior. Test thread only, no worker running.
        void SetEncodeSampleLimitForTesting(size_t limit) noexcept
        {
            _encodeSampleLimitForTesting = limit;
        }

        // Test seam: make EncodeAndPublish's publish fail as if both sample buffers were still full (the same
        // drop path: the batch is discarded and counted as a dropped tick). false restores the real publish.
        // Test thread only, no worker running.
        void SetFailPublishForTesting(bool fail) noexcept
        {
            _failPublishForTesting = fail;
        }

        // Test seam: override "now" (ReadNowReference) so the session-elapsed clamp is deterministic. Units
        // match the reference. Install before the capture; there is no explicit un-set (a fresh profiler is used
        // per test), matching the other scripted seams.
        void SetNowReferenceForTesting(uint64_t now) noexcept
        {
            _nowReferenceForTesting = now;
            _nowReferenceForTestingSet = true;
        }

        // A thread's CPU baseline as carried across ticks, plus the tick it was last refreshed. The tick
        // stamp is what lets the post-publish commit MERGE this tick's readings into the cross-tick map
        // (keeping a baseline alive while its thread is merely deferred past this tick's capture capacity --
        // see PlanVisits) while still evicting genuinely-dead threads. See CommitCpuBaselines.
        struct CpuBaseline
        {
            ThreadCpuSample Sample{};
            uint64_t LastSeenTick{ 0 };

            // Explicit ctors, NOT aggregate init: a struct with default member initializers is not an
            // aggregate under C++11, so `CpuBaseline{ sample, tick }` without this ctor is a hard
            // compile error on the Linux glibc build (C++11) even though MSVC/musl (C++14) accept it.
            CpuBaseline() = default;
            CpuBaseline(const ThreadCpuSample& sample, uint64_t lastSeenTick) noexcept
                : Sample(sample), LastSeenTick(lastSeenTick)
            {
            }
        };

        // CPU time (ns) a thread consumed between `previous` and `current` -- two readings for the SAME
        // OS thread id, taken on the ticks that thread was last and currently captured (so the delta spans
        // every tick the thread spent rotated out of the capture window). Pure; public so the native unit
        // test can exercise it (including the tid-reuse case) without a live CLR.
        //
        // Returns -1 ("unknown") when either reading is unavailable, or when the creation stamps differ.
        // The reuse hazard: `_prevCpuSamples` is keyed by OS thread id, and the OS reissues a tid soon
        // after the thread that held it exits. Without the stamp check, the dead thread's cumulative CPU
        // total becomes the new thread's baseline -- so the new thread's first delta is garbage (a huge
        // value if its own total already exceeds the dead thread's, or a false 0 while it catches up). A
        // differing stamp means "different thread, no baseline". A same-thread counter that reads lower
        // than before (clock-tick rounding on the Linux stat fallback, OS accounting quirks) clamps to 0.
        //
        // Limits of the reuse check. When BOTH stamps are 0 (the creation stamp could not be read on either
        // tick) the stamps compare equal, so the check cannot tell a reused tid from the same thread and the
        // delta is taken as-is. And on Windows the creation FILETIME has the system timer's resolution
        // (~15.6 ms by default), so a tid reused by a thread created in the SAME timer tick as its exited
        // predecessor carries an identical stamp and is undetectable. The error is then at most the
        // predecessor's own CPU total (the baseline subtracted), which is under ~15.6 ms because that thread
        // was created and exited within one timer tick. Both cases are negligible in practice.
        static int64_t ComputeCpuDeltaNanos(const ThreadCpuSample& previous, const ThreadCpuSample& current) noexcept
        {
            if (previous.CpuNanos < 0 || current.CpuNanos < 0)
            {
                return -1;
            }
            if (previous.StartStamp != current.StartStamp)
            {
                return -1;
            }
            return current.CpuNanos > previous.CpuNanos ? current.CpuNanos - previous.CpuNanos : 0;
        }

        // A thread CREATION stamp (ThreadCpuSample::StartStamp) with the Linux stat-fallback SOURCE bit masked
        // off, leaving only the identity/time bits. The Linux /proc stat fallback tags its starttime with
        // StatFallbackStampBit (bit 63) so schedstat and stat readings are never deltaed together; that bit is
        // identity noise for a creation-vs-session comparison and must be cleared first. On Windows the creation
        // FILETIME never reaches bit 63 in any realistic epoch, so this is a no-op there. Pure; public for tests.
        static uint64_t CreationStampIdentity(uint64_t startStamp) noexcept
        {
            return startStamp & ~StatFallbackStampBit;
        }

        // First-capture CPU delta for a thread with no baseline yet: the shared clamp in ProcCpuSampleParser.h
        // (NewRelic::Profiler::ContinuousProfiler::FirstCaptureCpuDeltaNanos), exposed on the class for the unit
        // test. Pure.
        static int64_t FirstCaptureCpuDeltaNanos(int64_t cumulativeCpuNanos, bool createdAfterReference, int64_t sessionElapsedNanos) noexcept
        {
            return ::NewRelic::Profiler::ContinuousProfiler::FirstCaptureCpuDeltaNanos(cumulativeCpuNanos, createdAfterReference, sessionElapsedNanos);
        }

        // How long the worker should wait before its NEXT capture, given the configured sampling interval
        // and the measured wall-clock cost of the capture that just finished. Pure; public so the native
        // unit test can exercise the arithmetic without a live worker thread or CLR.
        //
        // Waiting the full interval after every capture makes the real tick-to-tick period
        // interval + capture cost. At a 1s interval and a ~150ms capture that is ~13% fewer samples per
        // unit time than the configured cadence. Subtracting the previous capture's cost keeps the period at
        // the configured interval instead.
        //
        // The floor deliberately leaves half the interval idle no matter how expensive the capture was. A
        // capture that overruns its own interval cannot be compensated for at all, and driving the wait to
        // zero to chase the cadence would stop the world back-to-back and starve the application being
        // profiled -- in that regime the right thing to give up is the cadence, not the app.
        static uint32_t NextWaitMs(uint32_t intervalMs, int64_t lastCaptureMs) noexcept
        {
            const int64_t compensated = static_cast<int64_t>(intervalMs) - (lastCaptureMs > 0 ? lastCaptureMs : 0);
            const int64_t floorMs = static_cast<int64_t>(intervalMs) / 2;
            return static_cast<uint32_t>(compensated > floorMs ? compensated : floorMs);
        }

        // Largest accepted tick jitter, percent. ClampTickJitterPct clamps to it.
        static constexpr int32_t MaxTickJitterPct = 50;

        // Production tick jitter, percent: fixed, not configurable (validated at 20%: measured p5/p95 of the
        // inter-tick wait -17% / +19%). Passed through ClampTickJitterPct like any other value.
        static constexpr int32_t DefaultTickJitterPct = 20;

        // Clamp a requested tick jitter percentage to 0..MaxTickJitterPct. Pure; public for the unit test.
        // (if/return rather than a ternary over MaxTickJitterPct: a ternary of two lvalues would ODR-use the
        // in-class constant and need an out-of-class definition on the pre-C++17 Linux Clang build.)
        static int32_t ClampTickJitterPct(int32_t pct) noexcept
        {
            if (pct < 0)
            {
                return 0;
            }
            if (pct > MaxTickJitterPct)
            {
                return MaxTickJitterPct;
            }
            return pct;
        }

        // splitmix64: a tiny, allocation-free PRNG step (any state, including 0, is valid). Only the sampler
        // thread advances its own worker-local state, so no synchronisation is needed. Never used under suspend.
        static uint64_t NextJitterRandom(uint64_t& state) noexcept
        {
            state += 0x9E3779B97F4A7C15ull;
            uint64_t z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBull;
            return z ^ (z >> 31);
        }

        // Seed for the tick-jitter PRNG, taken once per sampling session (worker start and every pause ->
        // resume). Mixes the steady clock with this object's address; quality only has to break phase lock.
        uint64_t SeedJitterRng() const noexcept
        {
            uint64_t seed = static_cast<uint64_t>(std::chrono::steady_clock::now().time_since_epoch().count())
                ^ static_cast<uint64_t>(reinterpret_cast<uintptr_t>(this));
            NextJitterRandom(seed);
            return seed;
        }

        // Tick jitter: mean-preserving jitter of an inter-tick wait. A fixed
        // tick period phase-locks with periodic application work (timers, pollers, fixed-rate bursts), which
        // biases every estimator that relies on sample-to-sample correlation. Returns a wait drawn uniformly
        // from [baseWaitMs * (1 - p), baseWaitMs * (1 + p)] with p = jitterPct / 100 (clamped to 0..50), so the
        // expected wait -- and therefore the mean sampling period -- is unchanged.
        // jitterPct <= 0 returns baseWaitMs exactly and does NOT advance the PRNG (exact cadence). Never
        // below 1 ms. Production always passes DefaultTickJitterPct. Pure apart from the caller-owned PRNG
        // state; public for the unit test.
        static uint32_t JitterWaitMs(uint32_t baseWaitMs, int32_t jitterPct, uint64_t& rngState) noexcept
        {
            const int32_t pct = ClampTickJitterPct(jitterPct);
            if (pct == 0 || baseWaitMs == 0)
            {
                return baseWaitMs;
            }
            // 53 random bits -> u in [0, 1); offset uniform in [-span, +span).
            const double u = static_cast<double>(NextJitterRandom(rngState) >> 11) * (1.0 / 9007199254740992.0);
            const double span = static_cast<double>(baseWaitMs) * static_cast<double>(pct) / 100.0;
            const double jittered = static_cast<double>(baseWaitMs) + span * (2.0 * u - 1.0);
            const int64_t rounded = static_cast<int64_t>(jittered + 0.5);
            return static_cast<uint32_t>(rounded < 1 ? 1 : rounded);
        }

        // NextWaitMs with the tick jitter applied to the compensated wait. jitterPct 0 == NextWaitMs.
        static uint32_t NextWaitMs(uint32_t intervalMs, int64_t lastCaptureMs, int32_t jitterPct, uint64_t& rngState) noexcept
        {
            return JitterWaitMs(NextWaitMs(intervalMs, lastCaptureMs), jitterPct, rngState);
        }

        // How many ticks a CPU baseline may go unrefreshed before it is treated as belonging to a dead
        // thread and pruned. A live thread's baseline is refreshed on every tick it is visited or skipped as
        // idle, so it only ages while the thread is busy and not visited. Least-recently-visited selection (see
        // PlanVisits) bounds that wait: with no new threads, a busy thread waits at most ceil((N-1) / capacity)
        // busy ticks, N = enumerated threads (threadCount here: ALL enumerated threads, not just the busy ones).
        // New threads (never visited, so sorted first) can delay it further. The horizon, 2 * ceil(N / capacity)
        // + 1, covers that N-based bound (the full-walk fallback's positional window, PlanCaptureWindow, visits
        // every thread once per ceil(N / capacity) ticks too), and the second cycle plus one is margin for
        // thread-count growth and new-thread delay; a baseline untouched for longer is treated as an exited
        // thread's. Because a recycled OS tid is already rejected by
        // ComputeCpuDeltaNanos's creation-stamp check, an over-long horizon only costs a little memory,
        // never a bogus delta. Pure; public for the unit test. capacity == 0 (no slots) degenerates to 1 so a
        // stale entry is still pruned promptly.
        static uint64_t CpuBaselinePruneHorizon(size_t threadCount, size_t capacity) noexcept
        {
            const size_t cycleTicks = (capacity == 0 || threadCount <= capacity)
                ? 1
                : (threadCount + capacity - 1) / capacity;
            return 2 * static_cast<uint64_t>(cycleTicks) + 1;
        }

        // Fold this tick's per-thread CPU readings into the cross-tick baseline map, then drop baselines
        // whose thread has not been revisited within the prune horizon (i.e. has died). This MERGES rather
        // than replaces: a thread that merely rotated out of this tick's capture window keeps its baseline,
        // so its next visit still gets a delta (covering every tick it missed). The bug this fixes
        // wholesale-replaced the map with only the threads seen this tick, so once the live set exceeded
        // ~2x the capture capacity a thread's baseline was always evicted before its next visit and every
        // delta came out unknown. Pruning keeps memory bounded to roughly the live thread count. Pure +
        // static so the unit test can drive many ticks (including rotate-out / revisit) without a live
        // CLR. currentTick is monotonic and >= every stored LastSeenTick, so the age subtraction never
        // wraps. The same two steps the capture path runs around its publish (ReserveCpuBaselineSlots, then
        // CommitCpuBaselines with every reading emitted). NOT noexcept: the reservation may throw bad_alloc,
        // which must reach the worker loop's catch(...) (a failed tick) rather than std::terminate the host
        // process.
        static void MergeCpuBaselines(std::unordered_map<DWORD, CpuBaseline>& baselines,
            const std::vector<std::pair<DWORD, ThreadCpuSample>>& seenThisTick, uint64_t currentTick,
            uint64_t pruneHorizon)
        {
            ReserveCpuBaselineSlots(baselines, seenThisTick);
            CommitCpuBaselines(baselines, seenThisTick, seenThisTick.size(), currentTick, pruneHorizon);
        }

        // A baseline-map node inserted by ReserveCpuBaselineSlots that no commit has filled yet. Real baselines
        // are only ever stored from a successful reading (CpuNanos >= 0), so a negative reading marks the node.
        // A placeholder never yields a delta (ComputeCpuDeltaNanos returns -1 for it, exactly as for a missing
        // baseline) and is dropped by the next prune. Pure.
        static bool IsCpuBaselinePlaceholder(const CpuBaseline& baseline) noexcept
        {
            return baseline.Sample.CpuNanos < 0;
        }

        // BEFORE the publish: make sure every tid read this tick has a node in the baseline map, inserting an
        // empty placeholder where there is none, so the post-publish commit only assigns into existing nodes
        // and cannot fail. This is the only allocating step of the baseline update. NOT noexcept: an insert may
        // throw bad_alloc, which abandons the tick before anything is published (any placeholders already
        // inserted are harmless -- see IsCpuBaselinePlaceholder). Pure.
        static void ReserveCpuBaselineSlots(std::unordered_map<DWORD, CpuBaseline>& baselines,
            const std::vector<std::pair<DWORD, ThreadCpuSample>>& readingsThisTick)
        {
            for (const auto& reading : readingsThisTick)
            {
                if (baselines.find(reading.first) == baselines.end())
                {
                    baselines.emplace(reading.first, CpuBaseline());
                }
            }
        }

        // AFTER the publish: advance the baselines of the threads whose samples were actually delivered, and
        // only those. readingsThisTick is in capture order, so the delivered samples' readings are its first
        // emittedReadingCount entries (0 when the batch was dropped). Each of those becomes its thread's new
        // baseline. Every later reading belongs to a sample that never shipped (cut by the encode-buffer
        // truncation, or its whole batch dropped): its CPU since the old baseline was never reported, so the
        // old baseline is KEPT unchanged -- only its LastSeenTick moves, keeping it alive -- and the thread's next
        // delta still includes the lost interval. A thread with no real baseline yet keeps none. Then prunes
        // dead and placeholder entries (PruneCpuBaselines). The delivered pass runs first so a tid appearing in
        // both groups ends with the delivered reading. noexcept: assigns into nodes ReserveCpuBaselineSlots
        // already created and only erases otherwise. Pure.
        static void CommitCpuBaselines(std::unordered_map<DWORD, CpuBaseline>& baselines,
            const std::vector<std::pair<DWORD, ThreadCpuSample>>& readingsThisTick, size_t emittedReadingCount,
            uint64_t currentTick, uint64_t pruneHorizon) noexcept
        {
            const size_t emitted = emittedReadingCount < readingsThisTick.size() ? emittedReadingCount : readingsThisTick.size();
            for (size_t i = 0; i < emitted; ++i)
            {
                const auto it = baselines.find(readingsThisTick[i].first);
                if (it != baselines.end())
                {
                    it->second = CpuBaseline(readingsThisTick[i].second, currentTick);
                }
            }
            for (size_t i = emitted; i < readingsThisTick.size(); ++i)
            {
                const auto it = baselines.find(readingsThisTick[i].first);
                if (it != baselines.end() && !IsCpuBaselinePlaceholder(it->second))
                {
                    it->second.LastSeenTick = currentTick;
                }
            }
            PruneCpuBaselines(baselines, currentTick, pruneHorizon);
        }

        // Drop every baseline unrefreshed for pruneHorizon ticks (its thread is treated as dead) and every
        // unfilled placeholder. Erase only. Pure.
        static void PruneCpuBaselines(std::unordered_map<DWORD, CpuBaseline>& baselines, uint64_t currentTick,
            uint64_t pruneHorizon) noexcept
        {
            for (auto it = baselines.begin(); it != baselines.end();)
            {
                if (IsCpuBaselinePlaceholder(it->second) || currentTick - it->second.LastSeenTick >= pruneHorizon)
                {
                    it = baselines.erase(it);
                }
                else
                {
                    ++it;
                }
            }
        }

        // Skip-idle: keep the baselines of threads skipped as idle this tick ALIVE without changing them. A
        // skipped thread was never walked, so CommitCpuBaselines never refreshes it, and without this its
        // baseline would age past the prune horizon -- its next pre-suspend delta would come out unknown, it
        // would be walked just to re-learn a baseline, and an idle thread would oscillate between skipped and
        // walked. Only LastSeenTick moves: the stored CPU reading stays the one from the thread's last VISIT,
        // so the delta on its next visit still covers every tick it spent skipped. Pure + static for the test.
        static void TouchCpuBaselines(std::unordered_map<DWORD, CpuBaseline>& baselines,
            const std::vector<DWORD>& skippedThisTick, uint64_t currentTick) noexcept
        {
            for (const DWORD tid : skippedThisTick)
            {
                const auto it = baselines.find(tid);
                if (it != baselines.end())
                {
                    it->second.LastSeenTick = currentTick;
                }
            }
        }

        // NOTE: intentionally NOT declared `noexcept = default`. clang/libstdc++ computes the implicit
        // default ctor's exception spec from the members (some -- e.g. the reused NameCache / vector
        // buffers -- allocate and are therefore not noexcept), so `noexcept = default` is a hard compile
        // error there ("exception specification ... does not match the calculated one") even though MSVC
        // accepts it. Leaving the spec implicit keeps the profiler buildable on both toolchains; a
        // construction-time allocation failure is fatal regardless. The destructor stays noexcept.
        ContinuousProfiler() = default;

        // Defensive safety net: if managed code never calls Shutdown() explicitly (or the profiler
        // object is torn down some other way) while the worker thread is still running, a bare
        // std::thread destructor would call std::terminate() and crash the host process. Shutdown()
        // is idempotent (guards on joinable(), resets its flags), so it is always safe to call here
        // even if it already ran explicitly.
        ~ContinuousProfiler() noexcept
        {
            Shutdown();
            // Shutdown's ReleaseSamplingResources already closed the on-CPU counter handles; repeated here
            // (idempotent) so a Shutdown that failed before reaching it still cannot leak them.
            CloseAllOnCpuCounters();
            ClosePendingOnCpuCounters();
        }

        ContinuousProfiler(const ContinuousProfiler&) = delete;
        ContinuousProfiler(ContinuousProfiler&&) = delete;
        ContinuousProfiler& operator=(const ContinuousProfiler&) = delete;
        ContinuousProfiler& operator=(ContinuousProfiler&&) = delete;

    private:
        // CP's own bounded name cache -- deliberately NOT shared with
        // NewRelic::Profiler::ThreadProfiler::NameCache; see namecache.h.

        // How many stack frames we support per thread. Walking stops (keeping the leaf-most frames)
        // beyond this; see StaticStackFrameCallback. Deliberately NOT ThreadProfiler's 1337: this cap
        // sizes two permanently-resident scratch allocations (_stackwalk, and each of _capture's
        // ThreadCountForReservation slots), so 1337 costs ~12 MB resident for the process lifetime versus
        // ~1 MB at 128. Observed managed stacks average under 5 frames deep; the deepest depth budgeted
        // for this feature is 60 frames.
        static constexpr size_t MaxStackFramesSupported = 128;

        // A guess at how many threads we will see; used to reserve the per-tick capture vector.
        static constexpr size_t ThreadCountForReservation = 100;

        // Defense-in-depth floor for Start()'s interval -- managed already clamps to [1000, 60000]
        // before calling here, but Start(0) would otherwise put the worker into a tight suspend loop
        // (effectively an app-level DoS) if that clamp were ever bypassed or a caller changed.
        static constexpr uint32_t MinIntervalMs = 100;

        // Upper bound on a captured method-signature blob. Signatures larger than this fall back to a
        // name-only frame (no parameter list) rather than allocating in the snapshot callback.
        static constexpr size_t MaxSigBlobBytes = 256;

        // Defensive bound on the nested-type enclosing-chain walk in QualifyNestedTypeName. Real nesting is
        // shallow (a handful of levels at most); this only stops a pathological or corrupt-metadata loop.
        static constexpr size_t MaxTypeNestingDepth = 16;

        // One preallocated stack frame. All name storage is preallocated so the snapshot callback never
        // allocates. Mirrors ThreadProfiler::StackFrame (ThreadProfiler.h:290-302).
        struct StackFrame
        {
            FunctionID functionId{};
            // Defining module of functionId. Half of the type-name cache key: an mdTypeDef token is only
            // unique within its own module (see namecache.h).
            ModuleID moduleId{};
            mdTypeDef typeDef{};
            PreallocTypeName typeName{};
            PreallocMethodName methodName{};

            // Raw COR method-signature blob captured under suspend (zero-alloc memcpy); parsed + formatted
            // into the method name during the post-walk fold. sigBlobLength == 0 means "no signature".
            std::array<uint8_t, MaxSigBlobBytes> sigBlob{};
            uint32_t sigBlobLength{};

            StackFrame() = default;
            StackFrame(const StackFrame&) = delete;
            StackFrame(StackFrame&&) = delete;
            StackFrame& operator=(const StackFrame&) = delete;
            StackFrame& operator=(StackFrame&&) = delete;
        };

        // Preallocated array of frames -- avoids dynamic allocation during the walk
        // (mirror ThreadProfiler.h:305).
        using StackWalk = std::array<StackFrame, MaxStackFramesSupported>;

        // Unmarshaled per-thread walk state; also the context passed to the snapshot callback. Mirrors
        // ThreadProfiler::ThreadProfile (ThreadProfiler.h:308-325). Holds references to the shared,
        // reused stackwalk buffer and name cache -- constructing one does NOT allocate.
        struct ThreadProfile
        {
            ICorProfilerInfo4* _corProfilerInfo;
            NameCache& _nameCache;
            StackWalk& _stackwalk;
            StackWalk::iterator _frameNext{};
            // Set by StaticStackFrameCallback when the stack is deeper than MaxStackFramesSupported and the
            // walk was aborted on purpose. Lets ProfileAllThreads tell a deliberate abort (frames captured,
            // keep them) apart from a genuine DoStackSnapshot failure (no frames, drop the thread), without
            // depending on which HRESULT the CLR maps the abort to.
            bool _truncated{};
            ThreadID _managedTID;
            // Trace-context read-back, plumbed through so StaticStackFrameCallback can stamp it on the
            // FIRST callback invocation -- i.e. while the CLR is still inside DoStackSnapshot for this
            // thread, which is the only suspension guarantee that holds on EVERY platform (global
            // SuspendRuntime is CoreCLR/Linux-only; see CaptureAllThreads). _contextCaptured ensures
            // the read happens exactly once per walk regardless of frame count.
            TraceContextMap& _traceContexts;
            // Retired-span filter applied to the value _traceContexts hands back -- see
            // StaticStackFrameCallback. const because the suspend-window path only ever reads it.
            const RetiredSpanRegistry& _retiredSpans;
            TraceContext& _contextOut;
            bool _contextCaptured{};
            ThreadProfile(ThreadID managedTID, ICorProfilerInfo4* corProfilerInfo, NameCache& nameCache, StackWalk& stackwalk,
                TraceContextMap& traceContexts, const RetiredSpanRegistry& retiredSpans, TraceContext& contextOut) :
                _corProfilerInfo(corProfilerInfo), _nameCache(nameCache), _stackwalk(stackwalk), _frameNext(std::begin(_stackwalk)),
                _managedTID(managedTID), _traceContexts(traceContexts), _retiredSpans(retiredSpans), _contextOut(contextOut)
            {}
            ~ThreadProfile() = default;
            ThreadProfile(ThreadProfile&&) = default;

            ThreadProfile(const ThreadProfile&) = delete;
            ThreadProfile& operator=(const ThreadProfile&) = delete;
            ThreadProfile& operator=(ThreadProfile&&) = delete;
        };

        // Raw per-thread capture for a single tick -- the ONLY fields ProfileAllThreads may touch while
        // the runtime is suspended. Deliberately POD/allocation-free (see CaptureAllThreads's suspend
        // rule): no strings, no CLR metadata, nothing whose destructor can call operator delete. Mirrors
        // OTel's dotnet native profiler split (their under-suspend buffer is vector<FunctionIdentifier>,
        // itself just mdToken/ModuleID/bool/UINT_PTR) -- resolved, allocation-bearing output lives only in
        // ResolvedThread below, which nothing under suspend ever reaches.
        struct CapturedThread
        {
            ThreadID ManagedThreadId{};
            // OS thread id resolved via GetThreadInfo INSIDE the suspend window (see ProfileAllThreads).
            // A ThreadID is a Thread* that is valid only until ThreadDestroyed fires, so it MUST be mapped
            // to the stable OS id while the runtime is suspended (a suspended thread can't be destroyed) --
            // resolving it post-resume risks dereferencing a freed Thread* if the thread exited in the gap.
            DWORD OsThreadId{};
            TraceContext Context{}; // stamped INSIDE StaticStackFrameCallback, while DoStackSnapshot has this thread suspended.
            // Stamped from AgentWorkMap in ProfileAllThreads. On CoreCLR that read happens while the
            // runtime is globally suspended (SuspendRuntime/ResumeRuntime); .NET Framework has no global
            // suspend, so by this point DoStackSnapshot's own per-thread suspend has already ended --
            // the read there is effectively post-resume. See ProfileAllThreads for the read site.
            bool IsAgentWork{};
            // False when GetThreadInfo failed and OsThreadId is a synthetic id (NextSyntheticThreadId) -- such
            // an id must never enter the ThreadID -> OS tid cache used by the pre-suspend reads.
            bool OsThreadIdResolved{};
            // Wire v8 run state for this thread at the pause (RunStateUnknown / RunStateRunning /
            // RunStateWaiting, see OnCpuCounterReader.h), classified under suspend into the pre-sized
            // _walkRunStates array and copied into the slot from it -- a plain byte copy, no allocation.
            uint8_t RunState{};
            // Function IDs captured leaf->root UNDER SUSPEND (cheap copy from the walk buffer, no metadata).
            std::vector<FunctionID> FunctionIds;
        };

        // Post-resume, name-resolved output for one managed thread from a single tick -- the in-memory
        // hand-off encoded to the OTLP extended-pprof byte buffer. Frames are leaf->root,
        // "Namespace.Type.Method", name-only. Every field here is written ONLY after ResumeRuntime
        // (ResolveCapturedFrames, EnrichCapturedThreads) -- allocation, CLR metadata calls, and syscalls
        // are all fine here precisely because CapturedThread above never shares a field with this struct.
        struct ResolvedThread
        {
            DWORD OsThreadId{};
            xstring_t ThreadName;   // resolved AFTER resume (may allocate); "" when the OS has no name.
            // CPU time (ns) this thread consumed since its previous capture (which may be several ticks back
            // if it was rotated out of the capture window), set post-resume in EnrichCapturedThreads. -1 =
            // unknown: first capture of this thread, CPU read failed, or the tid was reused by a new thread.
            // Shipped per sample as the v7 cpuDeltaNanos wire field. See ComputeCpuDeltaNanos.
            int64_t CpuDeltaNanos{ -1 };
            // Wire v8: the thread's creation stamp from this tick's CPU reading -- the same
            // StartStamp the CPU baseline map compares (Windows creation FILETIME; Linux starttime, top bit set
            // for a stat-fallback reading, so it can be negative as an int64). 0 when the read failed. Lets the
            // managed side key per-thread state by (OS tid, stamp) so a recycled tid never inherits it.
            int64_t ThreadStamp{ 0 };
            // How many entries _cpuSamplesThisTick holds once this slot is enriched (its own reading included
            // when the read succeeded). Set in EnrichCapturedThreads; read by CommitCapturedCpuBaselines.
            size_t CpuReadingEnd{ 0 };
            // Fully-qualified frame names, resolved leaf->root AFTER resume from CapturedThread::FunctionIds
            // (metadata + signature formatting run post-resume so the suspend window holds only the stack walk).
            std::vector<xstring_t> Frames;
        };

        // Resolve the CLR ThreadID of the CALLING (managed app) thread via the stored ICorProfilerInfo.
        // This is the id the TraceContextMap is keyed by; it lives in the SAME id space as the ThreadIDs
        // the sampler enumerates via EnumThreads, so a set here is looked up by the sampler exactly.
        // Returns 0 (the map's empty-slot sentinel -> a silent no-op) if the CLR call fails.
        ThreadID CurrentManagedThreadId() const noexcept
        {
            ThreadID tid = 0;
            if (_corProfilerInfo == nullptr || FAILED(_corProfilerInfo->GetCurrentThreadID(&tid)))
            {
                return 0;
            }
            return tid;
        }

        // Throttle for the push diagnostic: log only the first N non-zero pushes so a busy app does not
        // spam the log. Cheap relaxed atomic; the exact cutoff under races does not matter.
        static constexpr uint32_t MaxPushDiagnostics = 20;
        bool ShouldLogPushDiagnostic() noexcept
        {
            return _pushDiagnosticCount.fetch_add(1, std::memory_order_relaxed) < MaxPushDiagnostics;
        }

        // How often the retired-span registry is compacted, in milliseconds. A FIXED CONSTANT, and
        // deliberately NOT derived from the configured sampling interval or any other tuning knob:
        // coupling correctness to an orthogonal performance dial is exactly what got the previous
        // TTL-based fix rejected. Compaction only ever reclaims entries it has PROVEN no live slot
        // references, so this cadence affects how much registry capacity is in use -- never whether a
        // link is correct. Shortening it lowers steady-state occupancy; lengthening it raises it. Neither
        // can create a wrong link.
        static constexpr int64_t CompactionIntervalMs = 5000;

        // Reclaim due registry entries. Deliberately NOT gated on sampling being active: a pause stops
        // the compactor but not the retirements. StopLocked's pause disarms the managed context (so
        // retirements stop with it), but the SEND-BACKOFF pause (ContinuousProfilingService's
        // TripBackoffAndScheduleProbeLocked) stops native sampling WITHOUT disarming it -- so retirements
        // keep arriving with nothing reclaiming them, filling the table and firing the overflow warning
        // for a window in which no sample is taken and no link can be wrong. Compacting while paused is
        // the same off-suspend, single-threaded pass it always was; only the tick that drives it changes.
        //
        // Why a paused pass is no less safe than an active one. NOT because slots hold still: app threads
        // keep writing TraceContextMap slots during a backoff pause, since SetTraceContext has no
        // _samplingActive gate and that pause does not disarm the managed context. The real reasons are
        // independent of the pause, and either one alone suffices:
        //
        //   1. CompactAgainst proves absence for itself. It snapshots the live slots AND the pending-push
        //      cells, applies the insertion-sequence horizon, and requires TWO consecutive clean passes.
        //      Not one step of that consults _samplingActive or assumes a quiescent map -- it is the same
        //      proof against a map being rewritten as against a parked one.
        //   2. A pass during a pause is *strictly safer* than an active one with respect to the documented
        //      residual race: no sample is taken while paused, and the resume's Start() bumps
        //      NewGeneration(), which invalidates every slot written before the resume -- so even a wrongly
        //      reclaimed entry cannot yield a stale link that survives into the next sampling session.
        //
        // MUST be called with _mtx_wake NOT held.
        void CompactRetiredSpansIfDue(std::chrono::steady_clock::time_point& nextCompaction,
            std::chrono::milliseconds interval) noexcept
        {
            if (std::chrono::steady_clock::now() < nextCompaction)
                return;

            _retiredSpans.CompactAgainst(_traceContexts, _pendingPushes);
            nextCompaction = std::chrono::steady_clock::now() + interval;
        }

        // Surface registry overflow at a production-visible level, edge-triggered: the latch re-arms on the
        // first batch that adds no new drops, so a SUSTAINED episode warns exactly once. A workload
        // hovering right at capacity, alternating dropping and non-dropping batches, can therefore warn
        // more than once per episode -- accepted, and the same shape as the existing truncation latch.
        // What it never does is stay silent for a genuinely new episode.
        //
        // An overflowed insert is a retirement that was DROPPED, which means a stale link can
        // survive -- the one honest asterisk on "provably zero false positives", so it must never be
        // silent. Called from RetireSpans on arbitrary app / finalizer threads; the latch is only written
        // here and a benign race merely repeats or skips one warning.
        void ReportRetiredSpanOverflowIfNeeded() noexcept
        {
            const uint64_t overflows = _retiredSpans.OverflowCount();
            if (overflows == _reportedRetiredSpanOverflowCount.load(std::memory_order_relaxed))
            {
                // No new drops -> re-arm for a fresh episode.
                _loggedRetiredSpanOverflowWarning.store(false, std::memory_order_relaxed);
                return;
            }

            _reportedRetiredSpanOverflowCount.store(overflows, std::memory_order_relaxed);

            if (!_loggedRetiredSpanOverflowWarning.exchange(true, std::memory_order_relaxed))
            {
                LogWarn(L"CP: retired-span registry full; dropped a span retirement. Samples on an idle "
                    L"thread may stay linked to an already-ended span until that thread pushes again. "
                    L"** THIS MAY RESULT IN INCORRECT TRACE CORRELATION ** (total drops so far: ",
                    overflows, L")");
            }
        }

        bool IsShutdownRequested() const noexcept
        {
            const auto shutdownRequested = _shuttingDown.load();
            if (shutdownRequested) {
                LogInfo(L"CP: Shutting down continuous profiler");
            }
            return shutdownRequested;
        }

        void SignalShutdown() noexcept
        {
            // Store under _mtx_wake so the notification cannot be lost against a worker that is between
            // evaluating its wait predicate and blocking. A lost shutdown signal would delay
            // Shutdown()'s join() by up to one wait period -- CompactionIntervalMs when the worker is
            // paused, or the sampling interval when it is active -- rather than hanging it forever.
            //
            // It used to be "hang forever", because the paused wait had no timeout at all. That changed
            // with CompactRetiredSpansIfDue. Anyone considering reinstating the untimed paused wait must
            // reinstate this hazard too: the ONLY thing standing between a lost signal and a permanently
            // unjoinable worker would again be this store being made under _mtx_wake.
            {
                std::lock_guard<std::mutex> l(_mtx_wake);
                _shuttingDown.store(true);
            }
            _cv_wake.notify_one();
        }

        // Worker thread entry point. Initializes the thread for calling the Execution Engine (required
        // before suspending any thread), then loops: while sampling is active, wait up to the sampling
        // interval (or until woken by Stop()/Shutdown()) and capture a sample; while paused, wait up to
        // CompactionIntervalMs (or until woken by Start()/Shutdown()) and run only the retired-span
        // compaction, never a capture. Terminates when _shuttingDown is true. The paused wait is timed
        // rather than indefinite specifically so compaction is not gated on sampling -- see
        // CompactRetiredSpansIfDue.
        void SamplingThreadStart()
        {
            LogTrace(L"CP: sampling thread started");

            // Must be called on any thread before making ICorProfilerInfo* calls and before any thread
            // is suspended by this profiler, to avoid loader/heap-lock deadlocks with a suspended thread.
            // Guarded on a non-null interface: Start() before Init() (misuse, or a unit test exercising
            // lifecycle without a live CLR) leaves _corProfilerInfo null, and CaptureAllThreads below
            // no-ops the same way rather than dereferencing it.
            if (_corProfilerInfo != nullptr)
            {
                HRESULT hr = _corProfilerInfo->InitializeCurrentThread();
                if (FAILED(hr))
                {
                    LogError(L"CP: InitializeCurrentThread failed: ", std::hex, std::showbase, hr,
                        std::resetiosflags(std::ios_base::basefield | std::ios_base::showbase));
                }
            }

            // Wall-clock cost of the capture that just finished, subtracted from the next wait so the
            // tick-to-tick period is the configured interval rather than interval + capture cost. Worker-
            // thread local: nothing else reads it. See NextWaitMs.
            int64_t lastCaptureMs = 0;

            // Tick-jitter PRNG state (see JitterWaitMs). Worker-thread local, seeded once per session: here,
            // and again on every paused wake (the session boundary).
            uint64_t jitterRng = SeedJitterRng();

            // Start of the PREVIOUS capture tick, used to measure the REAL tick-to-tick period shipped in
            // BatchStats.actualSamplePeriodMs. NextWaitMs floors the inter-tick wait at intervalMs/2, so an
            // overrunning capture stretches the real period past the configured interval; reporting it keeps
            // that stretch visible (managed logs it; sample values are CPU deltas, not periods). Reset to "unknown" on the
            // first tick of a session and after any tick that threw or was preceded by a pause, since neither
            // yields a meaningful preceding-tick timestamp.
            std::chrono::steady_clock::time_point lastCaptureStart{};
            bool haveLastCaptureStart = false;

            // Next scheduled retired-span compaction. Tracked on its own wall clock, independent of the
            // sampling cadence, so the compaction interval cannot drift with the configured interval.
            //
            // The interval is copied into a local first: CompactionIntervalMs is an in-class constant with
            // no out-of-line definition, and std::chrono::milliseconds' converting constructor takes its
            // argument by const& -- which would ODR-use it and leave the symbol undefined at link time on
            // the Linux (Clang, pre-C++17) build, exactly the trap MinIntervalMs needed a namespace-scope
            // definition for.
            const int64_t compactionIntervalMs = CompactionIntervalMs;
            const auto compactionInterval = std::chrono::milliseconds(compactionIntervalMs);
            auto nextCompaction = std::chrono::steady_clock::now() + compactionInterval;

            for (;;)
            {
                try
                {
                    {
                        std::unique_lock<std::mutex> l(_mtx_wake);
                        if (_samplingActive.load())
                        {
                            // Active: wake on the remainder of the interval OR an explicit signal (Stop/Shutdown).
                            _cv_wake.wait_for(l, std::chrono::milliseconds(NextWaitMs(_intervalMs.load(), lastCaptureMs,
                                DefaultTickJitterPct, jitterRng)),
                                [&]() noexcept { return _shuttingDown.load() || !_samplingActive.load(); });
                        }
                        else
                        {
                            // Paused: no sample to take until Start() or Shutdown() wakes us, but the
                            // registry still needs compacting (see CompactRetiredSpansIfDue -- the
                            // send-backoff pause keeps retiring), so wake on the compaction interval
                            // rather than waiting indefinitely. This is NOT the pathological re-poll the
                            // pause originally avoided: that was an always-true predicate re-evaluated
                            // every _intervalMs, which returns instantly and pegs a core. One wake per
                            // CompactionIntervalMs to run one off-suspend pass is not that.
                            _cv_wake.wait_for(l, compactionInterval,
                                [&]() noexcept { return _shuttingDown.load() || _samplingActive.load(); });

                            // Both resets below now run on EVERY timed wake, not once per pause as they
                            // did when this wait was untimed. That is harmless and deliberate: they are
                            // idempotent, and while paused there is no preceding capture or preceding tick
                            // for either to describe, so re-zeroing them cannot lose information.
                            //
                            // The next session's first tick has no preceding capture of its own to
                            // compensate for; a cost carried across the pause would shorten its wait.
                            lastCaptureMs = 0;
                            // Each session gets a fresh tick-jitter seed.
                            jitterRng = SeedJitterRng();
                            // Likewise the pause breaks the tick-to-tick period chain: the first post-pause
                            // tick has no meaningful preceding-tick timestamp, so report 0 (unknown) rather
                            // than a period spanning the pause.
                            haveLastCaptureStart = false;
                        }
                    }

                    if (IsShutdownRequested())
                    {
                        break;
                    }

                    if (!_samplingActive.load())
                    {
                        // Still paused (a timed wake, or a Stop() that raced the wait). Compact anyway --
                        // see CompactRetiredSpansIfDue for why this must not be gated on sampling.
                        CompactRetiredSpansIfDue(nextCompaction, compactionInterval);
                        continue;
                    }

                    // Measure the whole capture pass -- suspend window, stack walks, and the post-resume
                    // name resolution alike -- since every part of it delays the next tick.
                    const auto captureStart = std::chrono::steady_clock::now();

                    // Real wall-clock period since the previous tick started == the time this tick's samples
                    // actually represent (see the lastCaptureStart declaration). 0 when there is no preceding
                    // tick to measure against.
                    int64_t actualSamplePeriodMs = 0;
                    if (haveLastCaptureStart)
                    {
                        actualSamplePeriodMs = std::chrono::duration_cast<std::chrono::milliseconds>(
                            captureStart - lastCaptureStart).count();
                    }
                    lastCaptureStart = captureStart;
                    haveLastCaptureStart = true;

                    CaptureAllThreads(actualSamplePeriodMs);
                    lastCaptureMs = std::chrono::duration_cast<std::chrono::milliseconds>(
                        std::chrono::steady_clock::now() - captureStart).count();

                    // Reclaim retired-span entries that no live slot references any more. Runs on this
                    // thread, AFTER the capture has resumed the runtime -- never inside the suspend
                    // window, and never on an app thread.
                    //
                    // NOT cheap: a pass acquire-loads all Capacity (65,536) entry State fields
                    // unconditionally, and linearly scans the live-id snapshot for each ELIGIBLE entry --
                    // O(occupied x live), not O(n). At the throughput the registry's own sizing comment
                    // contemplates (~3,200 ended spans/s, so ~32,000 occupied entries) against a few
                    // hundred concurrently-live contexts that is tens of millions of int64 comparisons:
                    // tens of milliseconds, not sub-millisecond. That cost delays the NEXT tick and
                    // never extends a suspend window, which is why it is acceptable here and only here.
                    // See CompactAgainst for the complexity statement.
                    //
                    // Gated on its own wall-clock deadline rather than a tick count: a tick count would
                    // make the real cadence a multiple of the configured sampling interval, silently
                    // coupling this to a tuning knob.
                    //
                    // At the default 10s sampling interval the loop only wakes every 10s, so a pass lands
                    // on the first tick after each deadline. That is a CAPACITY effect (slightly higher
                    // steady-state occupancy), never a correctness one -- an entry that outlives its
                    // deadline is simply reclaimed one tick later. Do NOT "fix" it by shortening the
                    // sampling wait or deriving that wait from CompactionIntervalMs; that reintroduces
                    // precisely the coupling this constant exists to avoid.
                    CompactRetiredSpansIfDue(nextCompaction, compactionInterval);
                }
                catch (...)
                {
                    // Cost of a capture that threw part-way through says nothing about a full pass; wait
                    // the whole interval rather than compensating for a truncated one.
                    lastCaptureMs = 0;
                    // A truncated tick is not a clean period either; drop the chain so the next successful
                    // tick reports 0 (configured interval) rather than a period spanning the failure.
                    haveLastCaptureStart = false;
                    LogError(L"CP: Exception thrown while sampling.");
                    // an exception here is recoverable, "The thread must go on!"
                }
            }

            LogTrace(L"CP: sampling thread terminating");
        }

        // Take one all-thread sample. Mirrors ThreadProfiler::ProfilerThreadStart's suspend/walk/resume
        // block (ThreadProfiler.h:649-657): hold the shared suspend mutex for the whole cycle so the CP
        // and the on-demand ThreadProfiler never suspend the runtime at the same time, suspend the
        // runtime on CoreCLR, walk every managed thread, then resume. Never throws (SamplingThreadStart
        // also guards) -- a failure here must never crash or hang the host.
        //
        // actualSamplePeriodMs: the real wall-clock period since the previous tick, 0 when unknown. Defaulted
        // so the CaptureOnceForTesting / CaptureAfterStopRaceForTesting seams (which drive a single pass with
        // no preceding tick) call it unchanged and simply report a 0 period.
        void CaptureAllThreads(int64_t actualSamplePeriodMs = 0)
        {
            // Nothing to sample without the CLR interface (e.g. Start() before Init(), or a lifecycle
            // unit test with no live CLR). Bail before touching anything that would dereference it.
            if (_corProfilerInfo == nullptr)
            {
                return;
            }

            // Honor a pending name-cache invalidation from a CLR unload BEFORE resolving this tick's
            // frames (see InvalidateNameCache). Done here, on the worker thread, so the not-thread-safe
            // _nameCache is only ever mutated by its owning thread; clearing first, then re-resolving this
            // tick's frames, repopulates fresh under the reissued addresses. exchange() so a burst of
            // unloads between ticks collapses to a single clear. Outside SuspendMutex on purpose: it is
            // worker-owned cache work unrelated to the suspend-serialization the mutex protects.
            if (_nameCacheInvalidationPending.exchange(false, std::memory_order_acquire))
            {
                _nameCache.clear();
            }

            // Serialize the ENTIRE capture cycle with the ThreadProfiler: only one runtime suspend/
            // stack-walk may be in flight process-wide, and -- widened here -- CP's own pre-suspend setup
            // and post-resume resolution are held under the same lock. Those phases (HasFreeSlot's mutex,
            // the StackWalk allocation, EnumerateThreadsInto's EnumThreads which takes the CLR ThreadStore
            // lock, and ResolveCapturedFrames/AppendSignature's metadata locks + allocations) are exactly
            // what the "suspend window" rule forbids overlapping with the other profiler's stop-the-world.
            //
            // Scope of the hazard this closes: Medium, Linux-only. TP's own SuspendRuntime is inside
            // #ifdef PAL_STDCPP_COMPAT (CoreCLR-on-Linux), so only there can TP freeze the world while
            // holding this mutex; on Windows CoreCLR TP never stops the world. CP's sampler is a raw
            // std::thread (not a managed thread), so a TP suspend can't freeze it -- worst case was a
            // stall for TP's window, not a permanent hang -- but it did widen the pre-existing
            // TP-allocates-under-suspend hazard, so CP's setup/post-resume now sit inside the lock too.
            std::lock_guard<NewRelic::Profiler::SuspendMutex> suspendLock(NewRelic::Profiler::SuspendMutex::Shared());

            // TOCTOU re-check (check-then-act race with Stop()). SamplingThreadStart tests _samplingActive
            // BEFORE calling this function, but that check and the SuspendMutex acquisition above are not
            // atomic: Stop() can win the gap. Stop() stores _samplingActive=false and THEN takes this same
            // SuspendMutex to free the session buffers (_stackwalk/_capture/... via ReleaseSamplingResources).
            // Because Stop() frees under SuspendMutex, a worker that only reaches the mutex AFTER Stop()
            // released it would otherwise re-allocate the just-freed buffers here, suspend the runtime, and
            // publish one stale batch into the queue Stop() just reset -- defeating Stop()'s memory-reclaim
            // guarantee and handing the managed side a post-stop batch. Re-validating the flag now that we
            // hold the mutex Stop() serializes its free on closes that window: if Stop()'s free has completed
            // we are guaranteed to observe _samplingActive==false (its store happens-before its SuspendMutex
            // release, which happens-before our acquire) and bail before touching anything. The only capture
            // that still publishes is one already past this point when Stop() was called -- the accepted,
            // bounded single-in-flight tick, sampled while the session was genuinely active.
            if (!_samplingActive.load())
            {
                LogTrace(L"CP: sampling stopped before this capture acquired the suspend mutex; skipping tick (Stop won the race)");
                return;
            }

            // BACK-PRESSURE FIRST: if the managed reader has not drained, this tick's batch has nowhere
            // to go, so skip the whole cycle instead of suspending the runtime, walking every stack and
            // encoding a batch we would only discard at publish time. Suspending the app to produce
            // output we know we must drop is the most expensive possible no-op. Safe as a gate because
            // this thread is the only producer -- see SampleBufferQueue::HasFreeSlot.
            if (!_sampleBuffers.HasFreeSlot())
            {
                // Same silent-data-loss family as the mid-batch/publish drops in EncodeAndPublish: this
                // tick's stacks are never captured, so count it as a dropped tick (reported by the next
                // batch that publishes) and warn once per episode. Edge-triggered on the shared latch that
                // EncodeAndPublish's successful publish resets, so a slow-reader run warns once, not every
                // sampling interval.
                ++_droppedTicksPendingReport;
                if (!_loggedBackpressureDropWarning)
                {
                    LogWarn(L"CP: skipping this tick without suspending -- both sample buffers full (managed reader "
                        L"has not drained). ** THIS WILL RESULT IN LOSS OF PROFILING DATA ** (see the "
                        L"ContinuousProfiling/DroppedTicks supportability metric for the ongoing count)");
                    _loggedBackpressureDropWarning = true;
                }
                return;
            }

            // Preallocate the per-thread frame buffer ONCE (MaxStackFramesSupported frames), reused every tick. Done
            // here -- outside the suspend window and before taking the shared mutex -- so no allocation
            // ever happens while the runtime is suspended.
            if (!_stackwalk)
            {
                _stackwalk = std::make_unique<StackWalk>();
            }

            // Preallocate this tick's capture storage ONCE (first call only), also outside the suspend
            // window: ThreadCountForReservation persistent slots, each with FunctionIds reserved to
            // MaxStackFramesSupported -- the same bound the walk buffer (and therefore
            // StaticStackFrameCallback on overflow) is capped at -- so a per-thread push_back inside the
            // suspend window can never reallocate. Reused every tick from here on; ProfileAllThreads only
            // clears/overwrites slots in place, never grows this vector. _resolved is sized/indexed in
            // lockstep with _capture but is only ever touched post-resume.
            if (_capture.size() != ThreadCountForReservation)
            {
                // ALL-OR-NOTHING reservation: build into local temporaries and swap() (noexcept, O(1)) into
                // the members only once the whole block succeeds. A bad_alloc partway through is realistic
                // on a memory-capped container and is swallowed by the outer catch(...); mutating members in
                // place could otherwise leave _capture sized but _resolved not, and this guard would then
                // treat that torn state as "done" forever -- risking an out-of-bounds _resolved access or an
                // unreserved FunctionIds vector reallocating (and deadlocking the heap) inside the suspend
                // window. Temporaries keep the members untouched on failure, so the next tick retries clean.
                std::vector<CapturedThread> newCapture(ThreadCountForReservation);
                for (auto& slot : newCapture)
                {
                    slot.FunctionIds.reserve(MaxStackFramesSupported);
                }

                // Test seam: model a bad_alloc landing PARTWAY through the block -- after the capture
                // temp is fully built but before _resolved's -- to prove the swap-publish below is
                // genuinely all-or-nothing. No-op in production (the hook is empty). See
                // SetReservationFailpointForTesting.
                if (_reservationFailpointForTesting)
                {
                    _reservationFailpointForTesting();
                }

                std::vector<ResolvedThread> newResolved(ThreadCountForReservation);
                for (auto& slot : newResolved)
                {
                    slot.Frames.reserve(MaxStackFramesSupported);
                }

                // Reserve the pre-suspend thread-ID list once, matching the capture slots. Into a temp too
                // so the whole block stays atomic -- reserve() straight on the member would be a member
                // mutation that a throw here (or on any allocation above) could leave half-applied.
                std::vector<ThreadID> newThreadList;
                newThreadList.reserve(ThreadCountForReservation);

                // Every allocation above succeeded -- publish atomically. These swaps are noexcept.
                _capture.swap(newCapture);
                _resolved.swap(newResolved);
                _threadList.swap(newThreadList);
            }

            uint32_t failedSnapshotCount = 0;
            uint32_t overflowCount = 0;
            uint32_t exceptionCount = 0;
            uint32_t truncatedStackCount = 0;
            bool captureThrew = false;

            // Wall-clock stamp for the batch, and the suspend-window duration reported in BatchStats.
            const auto batchTimestamp = std::chrono::duration_cast<std::chrono::nanoseconds>(
                std::chrono::system_clock::now().time_since_epoch()).count();
            int64_t microsSuspended = 0;

            // Enumerate managed threads BEFORE suspending the runtime. EnumThreads + building the ID list
            // allocate/iterate, which must never run inside the actual stop-the-world window (heap-lock
            // deadlock hazard) -- though the SuspendMutex is already held at function scope above, that
            // only serializes against the OTHER profiler; it does not suspend THIS runtime. Mirrors OTel's
            // pre-suspend enumerate.
            //
            // Exited-thread window. A thread that dies between this EnumThreads and SuspendRuntime leaves a
            // stale ThreadID (a freed Thread*) in _threadList, handed to DoStackSnapshot below. On Windows the
            // DoStackSnapshotContained __try/__except CONTAINS the resulting fault, turning it into a
            // failed-snapshot HRESULT that is counted and skipped. On Linux/CoreCLR there is no SEH: the same
            // access is a process-level signal that is NOT contained here (see DoStackSnapshotContained). So
            // NOTHING runs between EnumerateThreadsInto and SuspendRuntime: the window is just the return from
            // enumeration plus the call into SuspendRuntime. The walk-list selection (PrepareWalkList) runs
            // after SuspendRuntime succeeds instead, at the cost of a slightly longer pause (microsSuspended
            // includes it).
            //
            // The documented mitigation (block in the ThreadDestroyed callback until an in-flight walk
            // completes, so a ThreadID cannot be freed mid-tick) is DEFERRED: it is only safe if CoreCLR
            // does not invoke ThreadDestroyed while holding the ThreadStore lock. If it does, blocking
            // there would deadlock against this EnumThreads (which takes that same lock) under SuspendMutex.
            // That ordering must be verified against the CoreCLR source before the mitigation lands.
            //
            // Skip-idle and the on-CPU run state: every per-thread OS read they need before the suspend (the CPU
            // read behind the skip decision, the on-CPU counter baseline) runs HERE, before EnumThreads, against
            // the previous tick's cached ThreadID -> OS tid list -- never inside the window above or under
            // suspend. So do the walk-list buffer reservation, the tid-cache prune and every log line (see
            // PrepareWalkList).
            ReadCachedThreadsBeforeEnumeration();
            EnumerateThreadsInto(_threadList);

            {
                // Inner scope = the actual stop-the-world window (SuspendRuntime -> walk -> ResumeRuntime).
                // The SuspendMutex is already held at function scope, so no lock is taken here; this scope
                // now only delimits the region where the runtime is genuinely frozen and the strict
                // "no alloc / no lock / no log" suspend rule applies.

                // Stop-the-world on CoreCLR, on every OS -- gated on _isCoreClr, not PAL_STDCPP_COMPAT/OS
                // (see Init). .NET Framework has no runtime-wide suspend and skips this branch entirely.
                //
                // COVERED (was CP-PR3717-review-round-6.md Cluster 1, also round-4 Cluster J / M1 native):
                // the three failure branches below -- an exception during the suspend window must still
                // ResumeRuntime (the try/catch(...) + resume just below), a failed SuspendRuntime must NOT
                // call ResumeRuntime (early return in the FAILED(suspendHr) block), and a failed ResumeRuntime
                // must take the warning path (FAILED(resumeHr) block) -- previously had zero native unit-test
                // coverage because StubCorProfilerInfo4 / RichStubCorProfilerInfo4 refused ICorProfilerInfo10,
                // so this whole branch never executed under test. Now covered via ScriptableSuspendResumeCor-
                // ProfilerInfo (a scriptable ICorProfilerInfo10 stub with return-code/call-count control) plus
                // the _captureWindowFailpointForTesting seam; see ContinuousProfilerTest/
                // ContinuousProfilerCaptureTest.cpp (TEST_CLASS ContinuousProfilerSuspendResumeTest).
                if (_isCoreClr)
                {
                    if (!_corProfilerInfo10)
                    {
                        // Publish nothing and leave the prior buffer state intact -- an early return here
                        // must not clobber a previously filled slot. This runtime will never support
                        // Continuous Profiling, so warn loudly ONCE (every subsequent tick would otherwise
                        // hit this same branch forever and flood the log at the sampling interval).
                        if (!_loggedUnsupportedRuntimeWarning)
                        {
                            LogWarn(L"Continuous Profiling: this runtime does not support ICorProfilerInfo10 "
                                L"(required for SuspendRuntime/ResumeRuntime); Continuous Profiling cannot run "
                                L"and will not collect samples for the lifetime of this process.");
                            _loggedUnsupportedRuntimeWarning = true;
                        }
                        else
                        {
                            LogDebug(L"Continuous Profiling: CaptureAllThreads called without ICorProfilerInfo10; skipping sample.");
                        }
                        return;
                    }
                    const HRESULT suspendHr = _corProfilerInfo10->SuspendRuntime();
                    if (FAILED(suspendHr))
                    {
                        // A busy suspend (e.g. CORPROF_E_SUSPENSION_IN_PROGRESS -- the CLR's own GC is
                        // already suspending) means the runtime never actually stopped. Walking it now
                        // would read a moving target, and ResumeRuntime would resume a suspend we never
                        // own. Bail out exactly like the missing-ICorProfilerInfo10 case above: publish
                        // nothing and leave the prior buffer state intact.
                        LogDebug(L"CP: SuspendRuntime failed: ", std::hex, std::showbase, suspendHr,
                            std::resetiosflags(std::ios_base::basefield | std::ios_base::showbase),
                            L"; skipping this tick's sample.");
                        return;
                    }
                }
                // else: .NET Framework, no runtime-wide suspend. Trace-context correlation
                // (StaticStackFrameCallback) doesn't depend on which branch ran -- it reads during
                // DoStackSnapshot's own per-thread suspend either way.

                const auto suspendStart = std::chrono::steady_clock::now();
                try
                {
                    // Walk-list selection: the FIRST thing under suspend (on .NET Framework, with no runtime-wide
                    // suspend, simply right before the walk). Skip-idle, the ambiguous-tid check and the capture
                    // plan, from the pre-enumeration reads: hash lookups, an in-place sort, nth_element and
                    // writes into vectors reserved before enumeration -- no allocation, free, lock, log, or OS
                    // call (see PrepareWalkList for why that holds). Running it here rather than before
                    // SuspendRuntime keeps the exited-thread window above empty. A failed or skipped suspend
                    // returns before reaching it, so such a tick leaves the walk state untouched.
                    PrepareWalkList();

                    // On-CPU run state: right after the selection, before any stack walk -- the second counter
                    // read of every walked thread and its classification into _walkRunStates (which
                    // ProfileAllThreads copies per sample). QueryThreadCycleTime / clock_gettime into preallocated
                    // vectors only: no allocation, no stdio, no log, no lock.
                    ClassifyWalkOnCpuUnderSuspend();

                    // Test seam: model a fault INSIDE the suspend window (see SetCaptureWindowFailpointForTesting).
                    // No-op in production (the hook is empty). Placed inside the try, after a successful
                    // SuspendRuntime, so it exercises the catch(...) -> ResumeRuntime pairing below.
                    if (_captureWindowFailpointForTesting)
                    {
                        _captureWindowFailpointForTesting();
                    }
                    ProfileAllThreads(failedSnapshotCount, overflowCount, exceptionCount, truncatedStackCount);
                }
                catch (...)
                {
                    // The show must go on -- a failed sample is never fatal. Flagged rather than logged:
                    // this catch runs inside the suspend window, where taking StdLog's mutex could
                    // deadlock against a frozen app thread. Reported after ResumeRuntime below.
                    captureThrew = true;
                }
                microsSuspended = std::chrono::duration_cast<std::chrono::microseconds>(
                    std::chrono::steady_clock::now() - suspendStart).count();

                if (_isCoreClr)
                {
                    // Safe to log here (unlike the try/catch above): the runtime is resumed the instant
                    // this call returns, so we're past the deadlock-hazard part of the suspend window even
                    // though suspendLock hasn't been released yet.
                    const HRESULT resumeHr = _corProfilerInfo10->ResumeRuntime();
                    if (FAILED(resumeHr))
                    {
                        LogWarn(L"CP: ResumeRuntime failed: ", std::hex, std::showbase, resumeHr,
                            std::resetiosflags(std::ios_base::basefield | std::ios_base::showbase));
                    }
                }
            }

            // AFTER ResumeRuntime, all outside the suspend window:
            // 0. Close the exited-thread on-CPU counter handles queued pre-enumeration (see
            //    DeferOnCpuCounterClose).
            ClosePendingOnCpuCounters();
            // 1. Resolve each captured FunctionID sequence into fully-qualified frame names + signatures
            //    (metadata calls, signature parsing, string building -- the bulk of the old suspend cost).
            ResolveCapturedFrames();
            // 2. Resolve each thread's OS thread name (may allocate / read /proc) and tally how many carry a
            //    trace context. The trace-context READ itself already happened under suspend in
            //    ProfileAllThreads (writers frozen -> stable seqlock read).
            const uint32_t threadsWithContext = EnrichCapturedThreads();
            // 3. Drop the tid-cache entries whose ThreadID this tick did not enumerate (closing their on-CPU
            //    handles), and report what PrepareWalkList could only flag under suspend.
            PruneTidCache();
            ReportWalkListDiagnostics();

            // Diagnostic: trace-context and snapshot-failure counts for this tick. Logged post-resume
            // (see the suspend rule), rather than inside ProfileAllThreads.
            LogTrace(L"[ContinuousProfiling] capture: ", _capturedCount, L" thread(s), ", threadsWithContext,
                L" with trace context, ", failedSnapshotCount, L" snapshot failure(s)");

            if (captureThrew)
            {
                LogTrace(L"CP: exception in CaptureAllThreads");
            }

            if (exceptionCount != 0)
            {
                LogTrace(L"CP: ", exceptionCount, L" exception(s) profiling individual threads this tick");
            }

            _lastTickDeferredCount = overflowCount;
            if (overflowCount != 0)
            {
                // Honest truncation signal: more managed threads were live this tick than the
                // ThreadCountForReservation persistent slots hold, so the extras were deferred to a later
                // tick rather than growing the capture buffer under suspend. Unlike a static from-index-0
                // drop, the least recently visited busy threads go first each tick (see PlanVisits; the
                // full-walk fallback rotates positionally), so these threads ARE sampled on subsequent ticks --
                // not a permanent blind spot. Threads skipped as idle never take a slot, so they are not
                // counted here.
                LogTrace(L"CP: thread capture overflow; deferred ", overflowCount, L" thread(s) beyond the ",
                    static_cast<size_t>(ThreadCountForReservation), L"-slot capture buffer to a later tick (least recently visited first)");
            }

            if (truncatedStackCount != 0)
            {
                // Honest truncation signal for the OTHER truncation axis: these threads' stacks were deeper
                // than the per-thread frame cap, so the walk was aborted and only the leaf-most
                // MaxStackFramesSupported frames were kept. The samples are still published.
                LogTrace(L"CP: stack depth truncated for ", truncatedStackCount, L" thread(s); kept the leaf-most ",
                    static_cast<size_t>(MaxStackFramesSupported), L" frame(s)");
            }

            const size_t deliveredSamples = EncodeAndPublish(failedSnapshotCount, batchTimestamp, microsSuspended, overflowCount, actualSamplePeriodMs);
            // Only now, with the delivery known, advance the CPU baselines -- for the delivered samples only.
            CommitCapturedCpuBaselines(deliveredSamples);
        }

        // PRE-ENUMERATION: every per-thread OS read made before the suspend -- the CPU read behind the skip-idle
        // decision (OpenThread/GetThreadTimes, or the Linux /proc schedstat + stat reads) and the on-CPU counter
        // baseline (QueryThreadCycleTime on the handle cached in the entry / clock_gettime on its tid) -- plus the
        // walk-list bookkeeping that may allocate, free, or log. MUST run BEFORE EnumerateThreadsInto. Why: a thread
        // that dies between EnumThreads and SuspendRuntime leaves a stale ThreadID that DoStackSnapshot then
        // dereferences -- contained by SEH on Windows, an uncontained process signal on Linux. That window must
        // stay as short as possible, so these reads (thousands of file opens at ~1000 threads -- tens of ms) and any
        // heap or log work cannot sit inside it, nor under suspend. They run here instead, against the PREVIOUS
        // tick's cached ThreadID -> OS tid list (_tidCache: after the previous tick's post-resume prune it holds
        // exactly the ThreadIDs that tick enumerated, refreshed from the mappings learned under suspend), and park
        // the results in each cache entry. PrepareWalkList, the first step under suspend, then only does hash
        // lookups and in-memory work into the buffers reserved here.
        //
        // Same decisions as reading after enumeration: the cache and the CPU baselines cannot change between
        // here and PrepareWalkList (both are sampler-thread state written only on this thread), so a ThreadID
        // enumerated this tick sees exactly the tid, baseline, and therefore skip decision it would have seen
        // reading later; a ThreadID not in the cache (first sight, failed GetThreadInfo/snapshot) is walked
        // with unknown state; ambiguity is still resolved against THIS tick's enumeration in PrepareWalkList. The
        // on-CPU baseline is read for every cached, non-skipped thread rather than only the ones this tick will
        // visit (the selection depends on this tick's enumeration); unvisited threads' baselines are never used,
        // so only the read count differs (> 100 threads). A cached entry with OsThreadId 0 (a visited ThreadID
        // that was never captured -- see StampVisitedThreads) is not read at all: it is uncached for every OS-derived purpose (its LastVisitTick still
        // drives capture selection).
        //
        // Exited threads (Windows): the entry's own on-CPU handle keeps an exited thread's object alive, so its tid
        // still opens and reads its final, unchanged CPU total -- a zero delta that would skip-idle the entry's
        // ThreadID forever, even after CoreCLR reuses that Thread* for a new OS thread (the post-resume remap only
        // runs for captured threads). An exited reading is therefore never skipped: the ThreadID is walked with
        // unknown state (the remap learns its new tid), and the dead thread's handle is queued for closing. The
        // exit probe reads EVERY cached entry with a tid, including one with no CPU baseline (its capture-time CPU
        // read failed): otherwise its handle would outlive the thread until the ThreadID is next captured. Only
        // the skip-idle decision requires a baseline.
        //
        // SAFETY -- never dereferences a ThreadID (cache key only); every OS API here is keyed by OS tid (or an
        // owned handle) and fails safely (-1 / unknown) on an exited or recycled tid. Failure is CONTAINED:
        // _preReadsValid stays false and PrepareWalkList falls back to the full walk for this tick (no skips,
        // every state unknown). The second on-CPU read and the classification happen right after SuspendRuntime
        // (ClassifyWalkOnCpuUnderSuspend).
        void ReadCachedThreadsBeforeEnumeration()
        {
            // A tick that never reached its post-resume step (an early return, or an exception thrown after
            // this pre-enumeration step) left its stale tid-cache entries, queued handle closes, and walk-list
            // diagnostics behind: handle them here, pre-enumeration, where frees, syscalls, and logging are
            // allowed.
            PruneTidCache();
            ClosePendingOnCpuCounters();
            ReportWalkListDiagnostics();
            ReserveWalkBuffers();

            _preReadsValid = false;

            try
            {
                for (auto& cached : _tidCache)
                {
                    TidCacheEntry& entry = cached.second;
                    entry.PreSkipIdle = false;
                    entry.OnCpuBaseline = -1;
                    const DWORD tid = entry.OsThreadId;
                    if (tid == 0)
                    {
                        continue;
                    }
                    // Read every cached entry, baseline or not: the exit probe must cover an entry whose CPU read failed
                    // when it was captured (cached, handle open, no baseline). Skip-idle below still needs a baseline.
                    // On Linux Exited is never set, so for a no-baseline entry the read is discarded: one /proc read per
                    // such entry, which is rare (a failed capture-time read, or a pruned baseline).
                    const ThreadCpuSample now = ReadCpuSample(tid);
                    if (now.Exited)
                    {
                        // Not skipped (walked, state unknown); the handle names a dead thread. Queued, closed
                        // post-resume -- never inside the suspend window. May throw bad_alloc: the handle then
                        // stays owned by the entry and the catch below falls back to the full walk.
                        DeferOnCpuCounterClose(entry.OnCpu);
                        continue;
                    }
                    const auto baseline = _prevCpuSamples.find(tid);
                    if (baseline != _prevCpuSamples.end()
                        && ShouldSkipIdle(ComputeCpuDeltaNanos(baseline->second.Sample, now)))
                    {
                        entry.PreSkipIdle = true;
                        continue; // not walked -> its run state is never needed
                    }
                    // The on-CPU state is decided under suspend from this baseline.
                    entry.OnCpuBaseline = _onCpuCounterForTesting ? _onCpuCounterForTesting(tid, 0) : ReadOnCpuCounter(entry.OnCpu);
                }
                _preReadsValid = true;
            }
            catch (...)
            {
                _preReadsValid = false;
                if (!_loggedWalkListFailure)
                {
                    LogDebug(L"CP: could not read cached threads for the walk list (skip-idle / run state); this tick walks every thread");
                    _loggedWalkListFailure = true;
                }
            }
        }

        // UNDER SUSPEND, the first step after SuspendRuntime succeeds (on .NET Framework, right before the walk):
        // decide which enumerated threads this tick walks (skip-idle) and attach the walked threads' on-CPU
        // counter handles and baselines. MUST run after EnumerateThreadsInto and before ClassifyWalkOnCpuUnderSuspend
        // and ProfileAllThreads, which both consume its plan. It is NOT run between EnumThreads and SuspendRuntime:
        // that is the exited-thread window (see CaptureAllThreads), which must stay as short as possible.
        //
        // Suspend-safe because it follows the suspend rule exactly -- NO allocation, free, lock, log, or OS call:
        //   - hash lookups into _tidCache (unordered_map::find on a ThreadID key: no allocation, no lock);
        //   - the in-memory ambiguity check: std::sort (in-place introsort, never allocates -- unlike
        //     std::stable_sort) and std::equal_range over _tidSortScratch;
        //   - PlanVisits: an in-place copy + std::nth_element into _walkVisitScratch;
        //   - clear()/assign()/push_back() on vectors ReserveWalkBuffers reserved before enumeration, guarded by
        //     WalkBuffersHold: a tick whose enumeration outgrew that reservation takes the full-walk fallback
        //     instead of growing a vector (the next tick reserves for the new count), so no reallocation happens.
        // Every container it touches is sampler-thread state, so no frozen thread can hold a lock on it. The
        // pre-enumeration reads (ReadCachedThreadsBeforeEnumeration) supply every OS-derived input; stale cache
        // entries are only marked here (Generation) and erased post-resume (PruneTidCache); anything worth
        // logging is flagged and logged post-resume by ReportWalkListDiagnostics. The catch(...) below is
        // defensive only: with the buffers held, nothing in the try can throw.
        //
        // SAFETY -- never dereferences a ThreadID here. A ThreadID is a Thread* that is valid only until
        // ThreadDestroyed, and one enumerated before the suspend may already be stale (its thread exited in the
        // window), which is why ProfileAllThreads maps ThreadID -> OS tid itself. This function only uses the
        // ThreadID as a key into the mapping resolved under suspend on EARLIER ticks (_tidCache, refreshed
        // post-resume from each tick's captured threads). A ThreadID with no cached tid -- first sight, a failed
        // GetThreadInfo, a failed snapshot, or an ambiguous tid (below) -- is always walked and its run state is
        // unknown.
        //
        // Cache hygiene: every entry whose ThreadID is enumerated this tick is stamped with this tick's
        // generation; PruneTidCache erases the rest (post-resume, or next pre-enumeration after an early return),
        // so a freed-and-reused Thread* cannot inherit its predecessor's tid on a later tick. Within a tick, two
        // ThreadIDs mapping to the same cached tid (a Thread* reused while its predecessor's OS tid was also
        // recycled) are both treated as uncached, so a stale mapping can never ride a live thread's idle
        // baseline into a permanent skip -- walking them re-learns the true mapping.
        //
        // Skip-idle: skipped threads never enter the walk list, so they do not consume capture capacity and are
        // never counted as deferred; ProfileAllThreads selects from the walk list only. Their baselines are left
        // unchanged (see TouchCpuBaselines).
        //
        // Capture selection: each walk entry carries its cache entry's LastVisitTick (_walkLastVisit; 0 when
        // there is none), and PlanVisits -- an in-place copy + std::nth_element into _walkVisitScratch -- plans
        // which entries the tick visits (the least recently visited first; see PlanVisits). Stored in _visitPlan.
        //
        // Failure is CONTAINED: on any exception, or when the enumeration outgrew the reserved buffers, the tick
        // falls back to the full walk (_threadList, no skips, run state unknown). Failed pre-enumeration reads
        // trust no cached result: every thread is walked with unknown state. The enumerated entries are stamped
        // on every path, so a fallback tick never prunes live entries.
        void PrepareWalkList()
        {
            _useWalkList = false;
            _walkRunStates.clear();
            _walkOnCpu.clear();
            _walkOnCpuBaselines.clear();
            _walkLastVisit.clear();
            _idleSkippedTids.clear();
            _lastTickIdleSkippedCount = 0;
            _fallbackVisitStart = 0;
            _fallbackVisitCount = 0;

            const size_t threadCount = _threadList.size();
            ++_tidCacheGeneration;

            if (!WalkBuffersHold(threadCount))
            {
                // Enumeration outgrew the reservation: growing a vector here would allocate inside the window.
                // Stamp the live entries (hash lookups only) and walk everything this tick.
                for (size_t i = 0; i < threadCount; ++i)
                {
                    const auto it = _tidCache.find(_threadList[i]);
                    if (it != _tidCache.end())
                    {
                        it->second.Generation = _tidCacheGeneration;
                    }
                }
                _walkBuffersShortCount = threadCount;
                return;
            }

            try
            {
                // 1. Cached OS tid (plus its pre-enumeration skip / on-CPU results) per enumerated ThreadID; stamp
                //    the live entries with this tick's generation (PruneTidCache erases the rest later).
                _preTids.assign(threadCount, 0);
                _preSkip.assign(threadCount, 0);
                _preOnCpu.assign(threadCount, OnCpuCounterHandle{});
                _preOnCpuBaselines.assign(threadCount, int64_t{ -1 });
                for (size_t i = 0; i < threadCount; ++i)
                {
                    const auto it = _tidCache.find(_threadList[i]);
                    if (it != _tidCache.end())
                    {
                        it->second.Generation = _tidCacheGeneration;
                        if (_preReadsValid)
                        {
                            _preTids[i] = it->second.OsThreadId;
                            _preSkip[i] = it->second.PreSkipIdle ? 1 : 0;
                            // Non-owning copy: the entry (which owns the handle) stays in the cache at least
                            // until this tick's post-resume refresh, so the handle outlives the read.
                            _preOnCpu[i] = it->second.OnCpu;
                            _preOnCpuBaselines[i] = it->second.OnCpuBaseline;
                        }
                    }
                }

                // 2. Ambiguous tids: two enumerated ThreadIDs on one cached tid -> neither is trusted.
                _tidSortScratch.clear();
                for (const DWORD tid : _preTids)
                {
                    if (tid != 0)
                    {
                        _tidSortScratch.push_back(tid);
                    }
                }
                std::sort(_tidSortScratch.begin(), _tidSortScratch.end());
                for (size_t i = 0; i < threadCount; ++i)
                {
                    if (_preTids[i] != 0)
                    {
                        const auto range = std::equal_range(_tidSortScratch.begin(), _tidSortScratch.end(), _preTids[i]);
                        if (std::distance(range.first, range.second) > 1)
                        {
                            _preTids[i] = 0;
                        }
                    }
                }

                // 3. Walk list: every enumerated thread except those skipped as idle (decided pre-enumeration
                //    against the stored baseline; the post-resume delta, not that one, is what ships), each with
                //    its on-CPU handle and baseline and an unknown run state that ClassifyWalkOnCpuUnderSuspend
                //    overwrites. Uncached or ambiguous -> walked, state unknown.
                _walkList.clear();
                _walkTids.clear();
                for (size_t i = 0; i < threadCount; ++i)
                {
                    const DWORD tid = _preTids[i];
                    if (tid != 0 && _preSkip[i] != 0)
                    {
                        _idleSkippedTids.push_back(tid);
                        continue;
                    }
                    _walkList.push_back(_threadList[i]);
                    _walkTids.push_back(tid);
                    _walkRunStates.push_back(uint8_t{ RunStateUnknown });
                    // Uncached or ambiguous (tid 0) -> no handle, baseline -1 -> unknown under suspend.
                    _walkOnCpu.push_back(tid != 0 ? _preOnCpu[i] : OnCpuCounterHandle{});
                    _walkOnCpuBaselines.push_back(tid != 0 ? _preOnCpuBaselines[i] : int64_t{ -1 });
                    // Not OS-derived, so used even when the pre-enumeration reads failed. 0 = never visited.
                    const auto cached = _tidCache.find(_threadList[i]);
                    _walkLastVisit.push_back(cached != _tidCache.end() ? cached->second.LastVisitTick : uint64_t{ 0 });
                }

                // 4. Capture selection: least recently visited first (in-place copy + nth_element, no allocation).
                _visitPlan = PlanVisits(_walkLastVisit, _capture.size(), _walkVisitScratch);

                _lastTickIdleSkippedCount = static_cast<uint32_t>(_idleSkippedTids.size());
                _useWalkList = true;
                if (_preReadsValid)
                {
                    _loggedWalkListFailure = false;
                }
            }
            catch (...)
            {
                // Flagged, not logged: logging takes StdLog's mutex and does file I/O (ReportWalkListDiagnostics).
                _useWalkList = false;
                _walkRunStates.clear();
                _walkOnCpu.clear();
                _walkOnCpuBaselines.clear();
                _walkLastVisit.clear();
                _idleSkippedTids.clear();
                _lastTickIdleSkippedCount = 0;
                _walkListFailed = true;
            }
        }

        // Headroom ReserveWalkBuffers adds over the last enumerated thread count, so ordinary thread-count growth
        // between ticks never pushes PrepareWalkList into its full-walk fallback.
        static constexpr size_t WalkBufferHeadroomThreads = 32;

        // True when every vector PrepareWalkList writes can hold threadCount entries without reallocating.
        bool WalkBuffersHold(size_t threadCount) const noexcept
        {
            return _preTids.capacity() >= threadCount
                && _preSkip.capacity() >= threadCount
                && _preOnCpu.capacity() >= threadCount
                && _preOnCpuBaselines.capacity() >= threadCount
                && _tidSortScratch.capacity() >= threadCount
                && _walkList.capacity() >= threadCount
                && _walkTids.capacity() >= threadCount
                && _walkRunStates.capacity() >= threadCount
                && _walkOnCpu.capacity() >= threadCount
                && _walkOnCpuBaselines.capacity() >= threadCount
                && _walkLastVisit.capacity() >= threadCount
                && _walkVisitScratch.capacity() >= threadCount
                && _idleSkippedTids.capacity() >= threadCount;
        }

        // PRE-ENUMERATION: size PrepareWalkList's vectors for the coming enumeration -- the previous tick's thread
        // count (still in _threadList here; at least the capture-slot count) plus half again and a fixed headroom.
        // A failed reservation is swallowed: PrepareWalkList then sees short buffers and falls back to the full walk.
        void ReserveWalkBuffers() noexcept
        {
            const size_t floorCount = ThreadCountForReservation; // copied: see ClampTickJitterPct on ODR-use
            const size_t lastCount = _threadList.size() > floorCount ? _threadList.size() : floorCount;
            const size_t target = lastCount + lastCount / 2 + WalkBufferHeadroomThreads;
            if (WalkBuffersHold(target))
            {
                return;
            }
            try
            {
                _preTids.reserve(target);
                _preSkip.reserve(target);
                _preOnCpu.reserve(target);
                _preOnCpuBaselines.reserve(target);
                _tidSortScratch.reserve(target);
                _walkList.reserve(target);
                _walkTids.reserve(target);
                _walkRunStates.reserve(target);
                _walkOnCpu.reserve(target);
                _walkOnCpuBaselines.reserve(target);
                _walkLastVisit.reserve(target);
                _walkVisitScratch.reserve(target);
                _idleSkippedTids.reserve(target);
            }
            catch (...)
            {
            }
        }

        // Erase every tid-cache entry whose ThreadID the latest PrepareWalkList did not enumerate (Generation not
        // the current one), closing its on-CPU handle. Post-resume, and pre-enumeration for a tick that returned
        // before its post-resume step; never inside the exited-thread or suspend window (it frees nodes and calls CloseHandle).
        void PruneTidCache() noexcept
        {
            for (auto it = _tidCache.begin(); it != _tidCache.end();)
            {
                if (it->second.Generation != _tidCacheGeneration)
                {
                    CloseOnCpuCounter(it->second.OnCpu);
                    it = _tidCache.erase(it);
                }
                else
                {
                    ++it;
                }
            }
        }

        // Log what PrepareWalkList could only flag under suspend, then clear the flags. Post-resume, and
        // pre-enumeration for a tick that returned before its post-resume step.
        void ReportWalkListDiagnostics() noexcept
        {
            const bool failed = _walkListFailed;
            const size_t shortCount = _walkBuffersShortCount;
            _walkListFailed = false;
            _walkBuffersShortCount = 0;
            try
            {
                if (failed && !_loggedWalkListFailure)
                {
                    LogDebug(L"CP: could not prepare the walk list (skip-idle / run state); this tick walks every thread");
                    _loggedWalkListFailure = true;
                }
                if (shortCount != 0)
                {
                    LogTrace(L"CP: ", shortCount, L" thread(s) enumerated exceeded the reserved walk-list buffers; "
                        L"this tick walked every thread (skip-idle and run state resume next tick)");
                }
            }
            catch (...)
            {
            }
        }

        // On-CPU run state, UNDER SUSPEND (right after PrepareWalkList, the first step after SuspendRuntime
        // returns): the second CPU-counter read of the walk-list entries THIS TICK WILL VISIT, classified
        // against each one's pre-enumeration baseline straight into _walkRunStates. Only QueryThreadCycleTime /
        // clock_gettime (or, under test, the seam reading a preset array) into vectors PrepareWalkList pre-sized:
        // no allocation, no stdio, no log, no lock.
        //
        // Reads only the entries ProfileAllThreads will walk (SelectsWalkEntry, iterated in the IDENTICAL walk
        // order with a tie quota seeded from the same _visitPlan), not every busy walk entry: a process with far
        // more busy threads than capture slots (e.g. 500 busy, capacity 100) would otherwise pay 500 counter
        // reads under suspend for the 100 it can walk. A non-selected entry is never walked, so ProfileAllThreads
        // never reads its _walkRunStates slot -- it stays RunStateUnknown from PrepareWalkList, so skipping the
        // read here changes no shipped state. A selected entry with no baseline (uncached / ambiguous tid, no
        // handle, failed baseline read) is likewise not read and stays unknown. No-op when the walk list was not
        // built (contained PrepareWalkList failure: every state stays unknown). Not noexcept only because the test
        // seam is a std::function; called inside the suspend window's try/catch.
        void ClassifyWalkOnCpuUnderSuspend()
        {
            if (!_useWalkList)
            {
                return;
            }
            size_t count = _walkRunStates.size();
            count = _walkOnCpu.size() < count ? _walkOnCpu.size() : count;
            count = _walkOnCpuBaselines.size() < count ? _walkOnCpuBaselines.size() : count;
            count = _walkTids.size() < count ? _walkTids.size() : count;
            count = _walkLastVisit.size() < count ? _walkLastVisit.size() : count;
            const uint64_t threshold = _visitPlan.threshold;
            size_t tiesLeft = _visitPlan.tieQuota;
            for (size_t i = 0; i < count; ++i)
            {
                if (!SelectsWalkEntry(_walkLastVisit[i], threshold, tiesLeft))
                {
                    continue; // not visited this tick -> never walked -> its run state is never read.
                }
                const int64_t baseline = _walkOnCpuBaselines[i];
                if (baseline < 0)
                {
                    continue; // no baseline -> stays unknown, and no counter read is paid.
                }
                const int64_t now = _onCpuCounterForTesting ? _onCpuCounterForTesting(_walkTids[i], 1) : ReadOnCpuCounter(_walkOnCpu[i]);
                _walkRunStates[i] = ClassifyOnCpu(baseline, now);
            }
        }

        // Hand a tid-cache entry's on-CPU handle to the post-resume close list and leave the entry without one.
        // Used pre-enumeration for an exited thread's handle (ReadCachedThreadsBeforeEnumeration): the entry's
        // non-owning copies are taken after it, and the close then happens post-resume with the other closes.
        // May throw bad_alloc; on a throw the handle is still owned by the entry (nothing was moved).
        void DeferOnCpuCounterClose(OnCpuCounterHandle& handle)
        {
            if (handle.Valid())
            {
                _pendingOnCpuCloses.push_back(handle);
                handle = OnCpuCounterHandle{};
            }
        }

        // Close every handle queued by DeferOnCpuCounterClose. Post-resume / pre-enumeration only (CloseHandle).
        void ClosePendingOnCpuCounters() noexcept
        {
            for (auto& handle : _pendingOnCpuCloses)
            {
                CloseOnCpuCounter(handle);
            }
            _pendingOnCpuCloses.clear();
        }

        // Close every on-CPU handle the tid cache owns (session stop / destructor, before the cache is dropped).
        void CloseAllOnCpuCounters() noexcept
        {
            for (auto& cached : _tidCache)
            {
                CloseOnCpuCounter(cached.second.OnCpu);
            }
        }

        // The CPU reading used for both the pre-suspend skip-idle decision and the post-resume delta: the OS
        // read, or the test seam's scripted one. Outside the suspend window only.
        ThreadCpuSample ReadCpuSample(DWORD osThreadId) const
        {
            if (_cpuSampleReaderForTesting)
            {
                return _cpuSampleReaderForTesting(osThreadId);
            }
            return ReadThreadCpuSample(osThreadId);
        }

        // "Now" in the SAME clock domain as a thread's creation stamp (ThreadCpuSample::StartStamp), used for the
        // session-start reference. Windows: GetSystemTimeAsFileTime -> FILETIME 100-ns ticks, matching
        // GetThreadTimes' creation FILETIME (both wall-clock, so a wall-clock step moves them together; see
        // FirstCaptureDelta for the backward-step bound). Linux: clock_gettime(CLOCK_BOOTTIME) -> ns since
        // boot, the base /proc stat starttime is accounted against on current kernels (the clamp in
        // FirstCaptureCpuDeltaNanos bounds any residual drift if an older kernel used a monotonic base). 0 on a
        // failed read. Outside the suspend window only (it is only ever read pre-start and post-resume).
        uint64_t ReadNowReference() const noexcept
        {
            if (_nowReferenceForTestingSet)
            {
                return _nowReferenceForTesting;
            }
#ifdef PAL_STDCPP_COMPAT
            struct timespec ts;
            if (::clock_gettime(CLOCK_BOOTTIME, &ts) != 0)
            {
                return 0;
            }
            return static_cast<uint64_t>(ts.tv_sec) * 1000000000ULL + static_cast<uint64_t>(ts.tv_nsec);
#else
            FILETIME ft{};
            ::GetSystemTimeAsFileTime(&ft);
            return (static_cast<uint64_t>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
#endif
        }

        // Capture the session-start reference stamp. Called by Start() only when sampling goes from inactive to
        // active; the thread whose creation stamp is at/after it is credited its full since-creation CPU on first
        // capture. A Start() on an already-active session leaves it alone: the CPU baselines are kept across that
        // call, so moving the reference would re-classify threads already accounted against the old one.
        // ReleaseSamplingResources clears it back to 0 ("not captured"), so after a Stop/Shutdown that drops the
        // CPU baselines, the next start re-captures it -- a thread that existed through the pause reads as
        // "created before (the new) session" and keeps today's -1, so its pause-time CPU is never credited.
        void CaptureSessionStartReference() noexcept
        {
            _sessionStartReference.store(ReadNowReference(), std::memory_order_relaxed);
        }

        // First-capture CPU delta for a thread with no baseline. Decides by the thread's creation stamp
        // (ThreadCpuSample::StartStamp) against the session-start reference, both in the platform's creation-stamp
        // units, then defers to FirstCaptureCpuDeltaNanos for the clamp. A reused tid with a new stamp is already
        // a "first capture" here (ComputeCpuDeltaNanos rejected the stale baseline, or the entry was pruned), so
        // the same rule applies to it. Returns -1 when the reference was never captured, the reading failed, the
        // stamp is unknown (0), or the thread predates the session. Outside the suspend window only.
        int64_t FirstCaptureDelta(const ThreadCpuSample& cur) const noexcept
        {
            const uint64_t reference = _sessionStartReference.load(std::memory_order_relaxed);
            if (reference == 0 || cur.CpuNanos < 0)
            {
                return -1;
            }
            const uint64_t identity = CreationStampIdentity(cur.StartStamp);
            if (identity == 0)
            {
                return -1; // failed stamp read -> today's safe -1.
            }

#ifdef PAL_STDCPP_COMPAT
            // Linux: the stamp is starttime in clock ticks since boot; the reference and "now" are ns since boot
            // (CLOCK_BOOTTIME). The pure helper converts the stamp to ns and compares in one domain (a failed
            // conversion -- non-positive HZ, an out-of-range stamp -- falls back to -1).
            return BootTimeFirstCaptureCpuDeltaNanos(identity, ::sysconf(_SC_CLK_TCK), reference, ReadNowReference(), cur.CpuNanos);
#else
            // Windows: the stamp and the reference are both creation-FILETIME ticks (100 ns). Compare in ticks --
            // converting an absolute present-day FILETIME to ns would overflow int64 -- and convert only the
            // (small) elapsed tick delta to ns for the clamp.
            //
            // Both sides are WALL clock (GetThreadTimes' creation FILETIME, GetSystemTimeAsFileTime for the
            // reference and "now"), so a backward wall-clock step after the session started (NTP correction, a
            // manual change) can stamp a thread that predates the session later than the reference and credit
            // it as new. The over-credit is bounded: the first delta is clamped to the elapsed time since the
            // reference, and a backward step only shrinks that elapsed value (to 0 when "now" falls behind the
            // reference), so a misclassified thread ships at most the session's wall-clock age.
            const uint64_t nowTicks = ReadNowReference();
            const bool createdAfter = identity >= reference;
            const int64_t elapsedNanos = nowTicks > reference ? static_cast<int64_t>((nowTicks - reference) * 100ULL) : 0;
            return FirstCaptureCpuDeltaNanos(cur.CpuNanos, createdAfter, elapsedNanos);
#endif
        }

        // Whether `managedThreadId` was already captured -- and shipped CPU -- earlier THIS session and is still
        // the same live thread, so a MISSING CPU baseline means its baseline was pruned by visit age while it
        // stayed alive (the sustained >100-new-threads-per-tick case), NOT that it is new. Without this guard,
        // FirstCaptureDelta would re-ship such a thread's whole since-creation CPU, double-counting CPU already
        // reported. The tid cache is the liveness record: keyed by ThreadID, it carries the creation identity of
        // the thread whose baseline was last COMMITTED (CommittedIdentity: set only once one of its samples was
        // actually published, see CommitCapturedCpuBaselines) and is pruned by ENUMERATION (PruneTidCache), not
        // by visit age, so a live-but-deferred thread keeps its entry long after PruneCpuBaselines drops its CPU
        // baseline. A match (same ThreadID, same OS tid, same creation identity with the source-tag masked) means
        // "do not recover -- keep -1". Returns false for a brand-new thread (no entry yet -- the entry is created
        // later this tick), for a genuinely reused tid (the stored identity differs), and for a thread none of
        // whose samples has been published yet (its first-capture CPU was never reported, so it is still owed).
        // Post-resume only (reads _tidCache).
        bool SeenThisSessionButBaselinePruned(ThreadID managedThreadId, DWORD osThreadId, uint64_t creationIdentity) const noexcept
        {
            if (osThreadId == 0 || creationIdentity == 0)
            {
                return false;
            }
            const auto it = _tidCache.find(managedThreadId);
            return it != _tidCache.end()
                && it->second.OsThreadId == osThreadId
                && it->second.CommittedIdentity == creationIdentity;
        }

        // The CPU-baseline prune horizon for the tick just captured: this tick's live thread count and the
        // capture capacity ProfileAllThreads planned its window with (_capture.size(), the fixed
        // ThreadCountForReservation slots). Post-resume only.
        uint64_t CurrentCpuBaselinePruneHorizon() const noexcept
        {
            return CpuBaselinePruneHorizon(_threadList.size(), _capture.size());
        }

        // Encode this tick's captured stacks into the byte-opcode format BufferParser decodes and hand
        // the result to a free double-buffer slot (post-resume, so allocation is fine here). Back-pressure:
        // if both buffers are still full, the batch is DROPPED and logged instead of blocking or growing
        // memory -- CaptureAllThreads gates on the same condition before suspending, so this is the
        // residual-race path only.
        // deferredThreadCount: threads live this sweep but deferred to a later round-robin tick because they
        // exceeded the capture-slot capacity (== overflowCount from ProfileAllThreads); shipped as a
        // diagnostic (a deferred thread's next CPU delta already covers the ticks it missed, so nothing scales by it).
        // actualSamplePeriodMs: the real tick-to-tick period this batch represents.
        // Returns how many captured samples were DELIVERED: the samples emitted before any encode-buffer
        // truncation when the batch was published, 0 when it was dropped or encoding threw. Those are the only
        // samples whose CPU deltas reached the reader, so only their baselines advance (see
        // CommitCapturedCpuBaselines).
        size_t EncodeAndPublish(uint32_t failedSnapshotCount, int64_t batchTimestamp, int64_t microsSuspended,
            uint32_t deferredThreadCount, int64_t actualSamplePeriodMs)
        {
            size_t delivered = 0;
            try
            {
                SampleBufferWriter writer(_encodeScratch, MaxBufferBytes);
                writer.BeginBatch();
                writer.WriteStartBatch(batchTimestamp);

                int32_t totalFrames = 0;
                int32_t emittedCount = 0;
                for (size_t i = 0; i < _capturedCount; ++i)
                {
                    const auto& raw = _capture[i];
                    const auto& resolved = _resolved[i];

                    // Estimate this sample's size and skip it if it would overflow the fixed buffer,
                    // rather than growing without bound. A truncated batch is still valid to the parser.
                    // Reserve TrailerBytes so the WriteBatchStats/WriteEndBatch call below always has
                    // room, even when this sample is the last one that fits. (The test-only sample limit takes
                    // the same truncation path; it is unlimited in production.)
                    if (i >= _encodeSampleLimitForTesting || !writer.WillFit(EstimateSampleBytes(resolved, writer) + TrailerBytes))
                    {
                        // Silent data loss: the remaining captured threads are dropped for this tick. Surface
                        // it at a production-visible level AND count it (truncatedThreadCount in BatchStats
                        // below -> managed supportability metric), matching the OTLP egress side's
                        // drop+Warn+metric discipline. Edge-triggered so a sustained overflow episode warns
                        // once rather than every sampling interval; the per-tick count still flows out in the
                        // stats so the true volume is never lost. _loggedMidBatchTruncationWarning is reset
                        // whenever a tick encodes with nothing truncated (see below), so a new episode re-warns.
                        if (!_loggedMidBatchTruncationWarning)
                        {
                            LogWarn(L"CP: encode buffer full mid-batch; truncating the remaining thread(s) this tick. "
                                L"** THIS WILL RESULT IN LOSS OF PROFILING DATA ** (see the ContinuousProfiling/TruncatedThreads "
                                L"supportability metric for the ongoing count)");
                            _loggedMidBatchTruncationWarning = true;
                        }
                        break;
                    }

                    writer.WriteStartSample();
                    writer.WriteThreadName(resolved.ThreadName);
                    writer.WriteInt64Field(static_cast<int64_t>(resolved.OsThreadId));
                    writer.WriteInt64Field(raw.Context.TraceIdHigh);
                    writer.WriteInt64Field(raw.Context.TraceIdLow);
                    writer.WriteInt64Field(raw.Context.SpanId);
                    writer.WriteBoolField(raw.IsAgentWork); // v3 per-sample agent-work flag
                    writer.WriteInt64Field(resolved.CpuDeltaNanos); // v7 per-sample CPU-time delta (ns); -1 = unknown
                    writer.WriteByteField(raw.RunState); // v8 OS run state: 0 unknown, 1 running, 2 waiting
                    writer.WriteInt64Field(resolved.ThreadStamp); // v8 CPU-baseline creation stamp (0 = unknown)
                    for (const auto& frame : resolved.Frames)
                    {
                        writer.WriteCodedFrameString(frame);
                        ++totalFrames;
                    }
                    writer.WriteFrameListTerminator();
                    ++emittedCount;
                }

                // threadCount reports samples actually emitted, not _capturedCount, so a mid-batch
                // truncation above doesn't overcount. deferredThreadCount + actualSamplePeriodMs are the v4
                // additions; actualSamplePeriodMs is clamped into int32 range (period in ms never approaches
                // that ceiling in practice, but a defensive cast keeps the wire field well-defined).
                const int32_t actualSamplePeriodMsField = actualSamplePeriodMs > static_cast<int64_t>((std::numeric_limits<int32_t>::max)())
                    ? (std::numeric_limits<int32_t>::max)()
                    : (actualSamplePeriodMs < 0 ? 0 : static_cast<int32_t>(actualSamplePeriodMs));

                // v5 additions. truncatedThreadCount = threads captured this tick but dropped because the
                // encode buffer filled mid-batch (the loop broke above). droppedTickCount = whole ticks
                // discarded under back-pressure since the last successfully published batch (the two
                // HasFreeSlot/TryPublish drop paths); shipped here so a slow-reader episode still surfaces
                // as a managed supportability metric even though those ticks produced no batch of their own.
                const int32_t truncatedThreadCount = static_cast<int32_t>(_capturedCount - emittedCount);
                const int32_t droppedTickCount = static_cast<int32_t>(_droppedTicksPendingReport);
                // v8 addition: idleSkippedThreads -- threads the pre-suspend skip-idle check did not walk this
                // tick (zero CPU since their last visit). Separate from deferredThreadCount, which counts only
                // walk candidates cut by the 100-slot capture capacity.
                writer.WriteBatchStats(microsSuspended, emittedCount, totalFrames,
                    static_cast<int32_t>(failedSnapshotCount),
                    static_cast<int32_t>(deferredThreadCount), actualSamplePeriodMsField,
                    truncatedThreadCount, droppedTickCount, static_cast<int32_t>(_lastTickIdleSkippedCount));
                writer.WriteEndBatch();

                // A tick that truncated nothing clears the edge-trigger latch, so the next overflow episode
                // warns afresh rather than staying silent for the life of the process.
                if (truncatedThreadCount == 0)
                {
                    _loggedMidBatchTruncationWarning = false;
                }

                // Hand the encoded bytes to a free slot; drop (back-pressure) if both are full. The
                // CaptureAllThreads gate normally catches saturation before we pay the suspend cost, so
                // reaching this drop means the queue filled during this tick -- still never blocks. (The
                // test-only publish failpoint takes the same drop path; it is never set in production.)
                if (!_failPublishForTesting && _sampleBuffers.TryPublish(_encodeScratch))
                {
                    // Published: the droppedTickCount just shipped is now delivered, so clear the pending
                    // tally and reset the back-pressure warn latch (the reader has caught up).
                    _droppedTicksPendingReport = 0;
                    _loggedBackpressureDropWarning = false;
                    delivered = static_cast<size_t>(emittedCount);
                }
                else
                {
                    // This whole batch is lost -- count it as a dropped tick (reported by the next batch that
                    // does publish) and warn once per episode, matching the mid-batch-truncation path.
                    ++_droppedTicksPendingReport;
                    if (!_loggedBackpressureDropWarning)
                    {
                        LogWarn(L"CP: encoded batch dropped -- both sample buffers full (managed reader has not drained). "
                            L"** THIS WILL RESULT IN LOSS OF PROFILING DATA ** (see the ContinuousProfiling/DroppedTicks "
                            L"supportability metric for the ongoing count)");
                        _loggedBackpressureDropWarning = true;
                    }
                }
                _encodeScratch.clear();
            }
            catch (...)
            {
                // `delivered` is only set once TryPublish has succeeded, so a throw before that leaves it 0.
                LogTrace(L"CP: exception encoding sample buffer");
            }
            return delivered;
        }

        // Upper-bound byte estimate for one sample, used by the overflow guard. Frame cost is charged
        // against the writer's CURRENT interning table (via EstimateFrameBytes): a frame already seen this
        // batch costs only its 2-byte back-reference, so shared framework frames -- the common case across
        // 100+ threads -- are not each charged as a fresh full definition. Charging them fresh made the
        // mid-batch truncation fire far earlier than the real 4MB budget required. Still a strict upper
        // bound (see EstimateFrameBytes), so WillFit can never admit a sample that then overflows.
        static size_t EstimateSampleBytes(const ResolvedThread& thread, const SampleBufferWriter& writer) noexcept
        {
            // 1 opcode + name len prefix(2) + 4 int64 fields(32) + isAgentWork byte(1) + cpuDeltaNanos
            // int64(8, v7) + runState byte(1, v8) + threadStamp int64(8, v8) + frame terminator(2).
            size_t bytes = 1 + 2 + 32 + 1 + 8 + 1 + 8 + 2;

            // Thread name: capped at MaxStringChars, 2 bytes per UTF-16 code unit. Now that names are
            // populated this must be counted so WillFit cannot admit a sample that overflows the buffer.
            const size_t nameChars = thread.ThreadName.size() < SampleBufferWriter::MaxStringChars
                ? thread.ThreadName.size() : SampleBufferWriter::MaxStringChars;
            bytes += nameChars * 2;

            for (const auto& frame : thread.Frames)
            {
                bytes += writer.EstimateFrameBytes(frame);
            }
            return bytes;
        }

        // Post-resume: resolve each captured thread's OS name and CPU-time delta, and tally trace-context
        // carriers (the context read itself already happened under suspend, in StaticStackFrameCallback).
        // Name / CPU-time resolution allocates / reads /proc, so this must never run inside the suspend
        // window. Returns the number of threads carrying a context (diagnostic).
        uint32_t EnrichCapturedThreads()
        {
            uint32_t withContext = 0;

            // This tick's per-thread CPU readings, in capture order. Folded into _prevCpuSamples (MERGE, not
            // replace) only AFTER the publish, and only for the samples actually delivered -- see
            // CommitCapturedCpuBaselines. Reused across ticks; clear() keeps capacity.
            _cpuSamplesThisTick.clear();

            for (size_t i = 0; i < _capturedCount; ++i)
            {
                const auto& raw = _capture[i];
                auto& resolved = _resolved[i];
                // Context was already stamped under suspend in ProfileAllThreads (writers frozen ->
                // stable read). Here we only tally how many threads carry a link (diagnostic) and resolve
                // OS thread names (post-resume: may allocate / do syscalls).
                if (raw.Context.TraceIdHigh != 0 || raw.Context.TraceIdLow != 0 || raw.Context.SpanId != 0)
                {
                    ++withContext;
                }

                // OS thread id was resolved UNDER SUSPEND in ProfileAllThreads (a ThreadID is a Thread*
                // that becomes invalid once ThreadDestroyed fires, so it must be mapped while the runtime
                // is suspended -- calling GetThreadInfo here, post-resume, could dereference a freed
                // Thread* for a thread that exited in the gap). On resolve failure OsThreadId stayed 0, and
                // the name/CPU lookups below already treat 0 / an unreadable id as "no name, delta unknown".
                resolved.OsThreadId = raw.OsThreadId;

                resolved.ThreadName = ResolveThreadName(resolved.OsThreadId);

                // CPU-time delta: cumulative CPU now minus this thread's stored baseline (its reading from the
                // last tick it was captured). See ComputeCpuDeltaNanos. The first-capture recovery (FirstCaptureDelta)
                // runs ONLY for a thread that has not already shipped CPU this session, so it
                // can never re-ship CPU already reported:
                //   - a baseline with the SAME creation identity (tag ignored) -> normal delta; a -1 from it (a
                //     failed read, or a schedstat<->stat source switch that only flipped the tag) STAYS -1;
                //   - else, a live thread already captured this session whose baseline was pruned by visit age
                //     (SeenThisSessionButBaselinePruned) -> -1, never its whole lifetime again;
                //   - else (genuine first capture, or a reused tid now carrying a different thread) -> recover the
                //     CPU burned before first capture when it was created after the session reference, clamped.
                const ThreadCpuSample cur = ReadCpuSample(resolved.OsThreadId);
                const uint64_t curIdentity = CreationStampIdentity(cur.StartStamp);
                const auto prev = _prevCpuSamples.find(resolved.OsThreadId);
                int64_t cpuDelta;
                if (prev != _prevCpuSamples.end()
                    && CreationStampIdentity(prev->second.Sample.StartStamp) == curIdentity)
                {
                    cpuDelta = ComputeCpuDeltaNanos(prev->second.Sample, cur);
                }
                else if (SeenThisSessionButBaselinePruned(raw.ManagedThreadId, raw.OsThreadId, curIdentity))
                {
                    cpuDelta = -1;
                }
                else
                {
                    cpuDelta = FirstCaptureDelta(cur);
                }
                resolved.CpuDeltaNanos = cpuDelta;
                // Wire v8: the creation stamp of this reading (0 when the read failed) -- the same identity
                // the baseline map keys deltas on, so managed state keyed by (tid, stamp) follows the thread.
                resolved.ThreadStamp = static_cast<int64_t>(cur.StartStamp);
                if (cur.CpuNanos >= 0)
                {
                    _cpuSamplesThisTick.emplace_back(resolved.OsThreadId, cur);
                }
                // Readings recorded through this slot: lets the post-publish commit map "first N samples
                // delivered" onto "first M readings delivered" (readings are in capture order).
                resolved.CpuReadingEnd = _cpuSamplesThisTick.size();

                // Refresh the ThreadID -> OS tid cache from the mapping resolved UNDER SUSPEND this tick (the
                // only time the ThreadID was safe to dereference). The next tick reads it before enumeration
                // (ReadCachedThreadsBeforeEnumeration) and under suspend (PrepareWalkList). Synthetic ids (failed
                // GetThreadInfo) never enter the cache (StampVisitedThreads may still give the ThreadID an entry
                // with OsThreadId 0, which every reader treats as uncached).
                if (raw.OsThreadIdResolved && raw.OsThreadId != 0)
                {
                    auto& entry = _tidCache[raw.ManagedThreadId];
                    if (entry.OsThreadId != raw.OsThreadId)
                    {
                        // The ThreadID now maps to a different OS thread: its handle belongs to the old one.
                        CloseOnCpuCounter(entry.OnCpu);
                        entry.OnCpuBaseline = -1;
                        entry.Stamp = 0;
                        entry.CommittedIdentity = 0; // nothing has been delivered for the new OS thread yet.
                    }
                    else if (cur.CpuNanos >= 0 && entry.Stamp != 0 && cur.StartStamp != entry.Stamp)
                    {
                        // Same ThreadID AND same OS tid, but a different thread: the Thread* was reused by a new
                        // thread that the OS also gave the old (recycled) tid. The cached handle still names the
                        // EXITED thread (Windows: the handle kept its object alive), whose counter is frozen, so
                        // without this the new thread would read waiting on every tick. The creation stamp of
                        // this tick's CPU read tells the two apart; close (post-resume, syscalls allowed) and
                        // reopen below.
                        CloseOnCpuCounter(entry.OnCpu);
                        entry.OnCpuBaseline = -1;
                    }
                    if (cur.CpuNanos >= 0)
                    {
                        entry.Stamp = cur.StartStamp;
                    }
                    entry.OsThreadId = raw.OsThreadId;
                    entry.Generation = _tidCacheGeneration;
                    // On-CPU run state: open the counter for an entry that has none (post-resume only --
                    // OpenThread on Windows; on Linux the tid itself). A failed open leaves it invalid -> this
                    // thread reads unknown and the open is retried the next tick it is captured. The counter
                    // test seam replaces the real open and read entirely; the open seam replaces the open only.
                    if (!_onCpuCounterForTesting && !entry.OnCpu.Valid())
                    {
                        entry.OnCpu = _onCpuCounterOpenForTesting ? _onCpuCounterOpenForTesting(raw.OsThreadId)
                                                                  : OpenOnCpuCounter(raw.OsThreadId);
                    }
                }
            }

            const uint64_t tick = ++_captureTick;
            // Least-recently-visited selection: stamp every thread this tick visited with the same tick.
            // The order is deliberate: stamping and the baseline-slot reservation (both may throw bad_alloc)
            // run BEFORE the publish and the baseline commit. A throw here abandons the tick with no baseline
            // advanced, so the next tick's delta still covers this tick's CPU.
            StampVisitedThreads(tick);
            ReserveCpuBaselineSlots(_prevCpuSamples, _cpuSamplesThisTick);
            return withContext;
        }

        // POST-PUBLISH: advance the CPU baselines for this tick's DELIVERED samples only (deliveredSamples, from
        // EncodeAndPublish: the samples emitted before any encode-buffer truncation, or 0 when the batch was
        // dropped). Merge, don't replace: threads not visited this tick keep their baseline, so their next delta
        // spans every tick they spent deferred, and only genuinely-dead threads (unrefreshed past the prune
        // horizon) are pruned. A captured thread whose sample was NOT delivered keeps its old baseline too (kept
        // alive, never advanced), so its next delta includes the CPU the lost sample carried; one with no
        // baseline yet keeps none, and its first-capture credit stays owed because its tid-cache entry's
        // CommittedIdentity is only set here, for delivered samples (see SeenThisSessionButBaselinePruned).
        // Threads skipped as idle keep their baselines alive and unchanged. _threadList still holds this tick's
        // full live set (before the next tick re-enumerates), so it is the right count for the prune horizon;
        // the capacity is the one this tick's selection actually used (see CurrentCpuBaselinePruneHorizon).
        // noexcept: every baseline node it assigns was created by ReserveCpuBaselineSlots before the publish,
        // so no CPU that was shipped can fail to advance its baseline (which would ship it twice).
        void CommitCapturedCpuBaselines(size_t deliveredSamples) noexcept
        {
            const uint64_t tick = _captureTick;
            const size_t delivered = deliveredSamples < _capturedCount ? deliveredSamples : _capturedCount;
            size_t readingsBefore = 0;
            for (size_t i = 0; i < delivered && i < _resolved.size(); ++i)
            {
                const auto& resolved = _resolved[i];
                const bool hasReading = resolved.CpuReadingEnd > readingsBefore;
                readingsBefore = resolved.CpuReadingEnd;
                const auto& raw = _capture[i];
                if (!hasReading || !raw.OsThreadIdResolved || raw.OsThreadId == 0)
                {
                    continue;
                }
                const auto it = _tidCache.find(raw.ManagedThreadId);
                if (it != _tidCache.end() && it->second.OsThreadId == raw.OsThreadId)
                {
                    it->second.CommittedIdentity = CreationStampIdentity(static_cast<uint64_t>(resolved.ThreadStamp));
                }
            }
            TouchCpuBaselines(_prevCpuSamples, _idleSkippedTids, tick);
            CommitCpuBaselines(_prevCpuSamples, _cpuSamplesThisTick, readingsBefore, tick, CurrentCpuBaselinePruneHorizon());
        }

        // POST-RESUME: set LastVisitTick = tick on the tid-cache entry of every thread ProfileAllThreads visited this
        // tick -- the walk entries it marked (VisitedThisTick) or, on the full-walk fallback, the positional window
        // it walked. Stamped on VISIT, not capture: a thread whose snapshot or GetThreadInfo fails is never
        // captured (never cached), and with no stamp it would keep its never-visited priority and take a slot on
        // every tick, starving healthy threads once enough of them pile up. A visited ThreadID with no entry gets
        // one with OsThreadId 0 -- the same "uncached" state every reader already handles (walked, run state
        // unknown, never skipped, excluded from the ambiguity check, remapped like a new entry when it is later
        // captured) -- stamped with this tick's generation so PruneTidCache keeps it exactly while the ThreadID is
        // enumerated. NOT noexcept: operator[] may throw bad_alloc, which reaches the worker loop's catch(...) like
        // the cache refresh above.
        void StampVisitedThreads(uint64_t tick)
        {
            if (_useWalkList)
            {
                const size_t count = _walkList.size() < _walkLastVisit.size() ? _walkList.size() : _walkLastVisit.size();
                for (size_t i = 0; i < count; ++i)
                {
                    if (_walkLastVisit[i] == VisitedThisTick())
                    {
                        auto& entry = _tidCache[_walkList[i]];
                        entry.LastVisitTick = tick;
                        entry.Generation = _tidCacheGeneration;
                    }
                }
                return;
            }
            const size_t threadCount = _threadList.size();
            for (size_t v = 0; v < _fallbackVisitCount && threadCount != 0; ++v)
            {
                auto& entry = _tidCache[_threadList[(_fallbackVisitStart + v) % threadCount]];
                entry.LastVisitTick = tick;
                entry.Generation = _tidCacheGeneration;
            }
        }

        // Resolve an OS thread's name (empty string when it has none). Windows: GetThreadDescription on a
        // handle opened for the OS thread id. Linux: read /proc/self/task/<tid>/comm (comm caps names at
        // ~15 chars). Both paths run AFTER ResumeRuntime (they allocate / do syscalls) and never throw.
        static xstring_t ResolveThreadName(DWORD osThreadId) noexcept
        {
            try
            {
#ifdef PAL_STDCPP_COMPAT
                // Linux: pthread_getname_np needs a pthread_t we do not have for an arbitrary sampled OS
                // thread id, so read the kernel-exposed comm file keyed directly by tid.
                char path[64] = { 0 };
                std::snprintf(path, sizeof(path), "/proc/self/task/%u/comm", static_cast<unsigned>(osThreadId));

                std::FILE* f = std::fopen(path, "r");
                if (f == nullptr)
                {
                    return xstring_t(); // thread gone or comm unreadable -> "".
                }

                char name[64] = { 0 };
                const size_t read = std::fread(name, 1, sizeof(name) - 1, f);
                std::fclose(f);

                size_t len = read;
                while (len > 0 && (name[len - 1] == '\n' || name[len - 1] == '\r'))
                {
                    --len;
                }
                name[len] = '\0';

                return ToWideString(name);
#else
                // Windows: GetThreadDescription (Win 10+), resolved lazily -- see ThreadDescriptionResolver.h
                // for why this must never be a static import.
                return GetThreadDescriptionResolver::ResolveThreadName(osThreadId, GetThreadDescriptionResolver::Resolve());
#endif
            }
            catch (...)
            {
                return xstring_t();
            }
        }

        // Cumulative CPU time (user+kernel) for an OS thread, in nanoseconds, paired with that thread's
        // creation stamp; CpuNanos is -1 if unavailable (thread gone, or the read failed). Runs outside the
        // suspend window only -- pre-enumeration (skip-idle read) and post-resume (delta read), same as
        // ResolveThreadName -- since it does syscalls and is therefore not suspend-safe. Never throws.
        static ThreadCpuSample ReadThreadCpuSample(DWORD osThreadId) noexcept
        {
            ThreadCpuSample sample;
            try
            {
#ifdef PAL_STDCPP_COMPAT
                // Linux, CPU time: the first field of /proc/self/task/<tid>/schedstat is the thread's
                // on-CPU time in nanoseconds (scheduler-accounted, not clock-tick quantized). Fallback when
                // schedstat is unreadable (kernel built without CONFIG_SCHED_INFO): utime + stime from
                // /proc/self/task/<tid>/stat, converted from clock ticks. Identity stamp: stat field 22
                // (starttime, creation time in ticks since boot), read either way.
                // Text parsing is lifted into ProcCpuSampleParser.h (pure, no I/O, unit tested on Windows);
                // this function keeps only the /proc reads and the sysconf/source-tag policy. Behavior is
                // byte-for-byte identical to the former inline walk.
                int64_t schedstatNanos = -1;
                char path[64] = { 0 };
                std::snprintf(path, sizeof(path), "/proc/self/task/%u/schedstat", static_cast<unsigned>(osThreadId));
                std::FILE* sf = std::fopen(path, "r");
                if (sf != nullptr)
                {
                    char sline[128] = { 0 };
                    const size_t sread = std::fread(sline, 1, sizeof(sline) - 1, sf);
                    std::fclose(sf);
                    sline[sread] = '\0';
                    schedstatNanos = ParseSchedstatCpuNanos(sline, sread);
                }

                // Whenever the stat parse below stops early, publish what is known: a schedstat reading
                // (if any) with StartStamp 0, which only costs the tid-reuse check.
                if (schedstatNanos >= 0)
                {
                    sample.CpuNanos = schedstatNanos;
                }

                // /proc/self/task/<tid>/stat field 14 (utime), 15 (stime) -- both in clock ticks -- and
                // field 22 (starttime). The 2nd field (comm) is parenthesized and may itself contain
                // spaces/parens, so ParseProcStatCpuFields counts fields from the LAST ')' on the line.
                std::snprintf(path, sizeof(path), "/proc/self/task/%u/stat", static_cast<unsigned>(osThreadId));

                std::FILE* f = std::fopen(path, "r");
                if (f == nullptr)
                {
                    return sample; // thread gone or stat unreadable.
                }

                char line[512] = { 0 };
                const size_t read = std::fread(line, 1, sizeof(line) - 1, f);
                std::fclose(f);
                line[read] = '\0';

                const StatCpuFields stat = ParseProcStatCpuFields(line);
                if (!stat.HaveCpuTicks)
                {
                    // No ')', or truncated before field 15: no stat CPU time and no starttime -- same early
                    // return as the former inline walk (StartStamp stays 0).
                    return sample;
                }
                const uint64_t startTime = stat.HaveStartTime ? stat.StartTime : 0;

                if (schedstatNanos >= 0)
                {
                    sample.StartStamp = startTime;
                    return sample;
                }

                const long clockTicksPerSec = ::sysconf(_SC_CLK_TCK);
                if (clockTicksPerSec <= 0)
                {
                    return sample;
                }

                sample.CpuNanos = CpuTicksToNanos(stat.Utime + stat.Stime, clockTicksPerSec);

                // Tag the stamp with the reading's SOURCE (top bit; starttime in ticks since boot never
                // reaches it) so a delta is never computed between a schedstat reading and a stat-fallback
                // reading of the same thread -- the two clocks differ in resolution, and
                // ComputeCpuDeltaNanos treats a stamp mismatch as unknown.
                sample.StartStamp = TagStatFallbackStamp(startTime);
                return sample;
#else
                // Windows: GetThreadTimes on a query-limited handle; sum kernel+user, 100ns units -> ns.
                // Its creation FILETIME doubles as the thread's identity stamp for the tid-reuse check.
                // GetThreadTimes is charged at clock-interrupt granularity (~15.6 ms by default), so per-tick deltas are
                // multiples of it: a thread that ran less than one tick can read delta 0 and be idle-skipped. That CPU
                // was never charged by the OS, so totals stay unbiased in aggregate.
                HANDLE hThread = ::OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, osThreadId);
                if (hThread == nullptr)
                {
                    return sample;
                }

                FILETIME creation{}, exitTime{}, kernel{}, user{};
                if (::GetThreadTimes(hThread, &creation, &exitTime, &kernel, &user))
                {
                    auto toTicks = [](const FILETIME& ft) -> uint64_t
                    {
                        return (static_cast<uint64_t>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
                    };
                    sample.CpuNanos = static_cast<int64_t>((toTicks(kernel) + toTicks(user)) * 100ULL); // 100ns units -> ns
                    sample.StartStamp = toTicks(creation);
                    // Exited: the thread is gone and only a handle held elsewhere (the tid cache's on-CPU handle)
                    // let OpenThread resolve its tid. See Exited. A live thread always reports STILL_ACTIVE
                    // (documented); the exit time covers a thread that exited WITH code STILL_ACTIVE (259), and a
                    // failed GetExitCodeThread. (GetThreadTimes leaves a live thread's exit time formally
                    // undefined; it is zero in practice, and misreading it would only cost a walk, never a skip.)
                    DWORD exitCode = 0;
                    const bool exitCodeKnown = ::GetExitCodeThread(hThread, &exitCode) != FALSE;
                    sample.Exited = (exitCodeKnown && exitCode != STILL_ACTIVE) || toTicks(exitTime) != 0;
                }
                ::CloseHandle(hThread);
                return sample;
#endif
            }
            catch (...)
            {
                return ThreadCpuSample();
            }
        }

        // POST-RESUME: resolve one FunctionID's type + method name (+ signature) into the name cache, if not
        // already cached. Mirrors what the snapshot callback used to do under suspend, moved here so all
        // metadata calls + allocation happen after ResumeRuntime. functionId==0 and unresolvable functions
        // are left uncached (AssembleFrameName then emits "Native.Function Call" / "UnknownMethod(<id>)").
        // Never throws.
        void ResolveIntoCache(FunctionID functionId) noexcept
        {
            if (functionId == 0 || _nameCache.has_fid(functionId))
                return;

            try
            {
                CComPtr<IMetaDataImport2> metaData;
                mdToken methodToken{};
                if (FAILED(_corProfilerInfo->GetTokenAndMetaDataFromFunction(functionId, IID_IMetaDataImport2, (IUnknown**)&metaData, &methodToken)) || metaData == nullptr)
                    return;

                auto& scratch = _resolveScratch;
                scratch.functionId = functionId;
                scratch.moduleId = 0;
                scratch.typeDef = 0;
                scratch.sigBlobLength = 0;

                auto& methodName = scratch.methodName;
                PCCOR_SIGNATURE pSigBlob = nullptr;
                ULONG sigBlobLength = 0;
                if (FAILED(metaData->GetMethodProps(methodToken, &scratch.typeDef,
                    &methodName.first.front(), (ULONG)methodName.first.size(), &methodName.second,
                    nullptr, &pSigBlob, &sigBlobLength, nullptr, nullptr)))
                    return;

                if (scratch.typeDef == 0)
                    return; // no owning type -> leave uncached (AssembleFrameName emits UnknownMethod(<id>))

                // The defining module completes the type-name cache key -- an mdTypeDef token alone is only
                // unique within its own module. One extra call per cache-missing function, not per frame.
                ClassID classId = 0;
                mdToken functionToken = 0;
                if (FAILED(_corProfilerInfo->GetFunctionInfo(functionId, &classId, &scratch.moduleId, &functionToken)) || scratch.moduleId == 0)
                    return;

                if (pSigBlob != nullptr && sigBlobLength > 0 && sigBlobLength <= MaxSigBlobBytes)
                {
                    std::memcpy(scratch.sigBlob.data(), pSigBlob, sigBlobLength);
                    scratch.sigBlobLength = sigBlobLength;
                }

                auto& typeName = scratch.typeName;
                const auto cachedTypeName = _nameCache.typename_for(scratch.moduleId, scratch.typeDef);
                if (cachedTypeName == TypeAndMethodNames::GetUnknownTypeName())
                {
                    DWORD typeFlags = 0;
                    // Bail on failure rather than caching: typeName still holds the PREVIOUS resolve's name
                    // (only functionId/moduleId/typeDef/sigBlobLength are reset per call), which would
                    // otherwise be cached under this type's key. Uncached -> UnknownMethod(<id>).
                    if (FAILED(metaData->GetTypeDefProps(scratch.typeDef, &typeName.first.front(), static_cast<ULONG>(typeName.first.size()), &typeName.second, &typeFlags, nullptr)))
                        return;

                    // GetTypeDefProps returns only the innermost name for a NESTED type (e.g. the compiler
                    // closure "<>c"), dropping the declaring type -- unusable on its own since every type's
                    // closures share that name. Walk the enclosing chain and rebuild "Outer+...+Inner" so the
                    // frame is attributable. Cached per typeDef (below), so this runs once per type.
                    if (IsTdNested(typeFlags))
                    {
                        QualifyNestedTypeName(metaData, scratch.typeDef, typeFlags, typeName);
                    }
                }
                else
                {
                    // Keep .second (the length INCLUDING the null terminator -- NameCache's convention) in
                    // step with .first on this path too, and clamp to the buffer. NameCache::insert only
                    // reads .second when the type key is absent, which this cache hit rules out today, but
                    // a length left over from the previous resolve would otherwise pair this type's name
                    // with another type's length the moment that stops being true.
                    const size_t maxChars = typeName.first.size() - 1;
                    const size_t copied = std::min<size_t>(cachedTypeName->size(), maxChars);
                    std::copy_n(cachedTypeName->c_str(), copied, typeName.first.data());
                    typeName.first[copied] = 0;
                    typeName.second = static_cast<ULONG>(copied + 1);
                }

                AppendSignature(scratch); // fold the parameter list into the method name
                _nameCache.insert(scratch.moduleId, scratch.functionId, scratch.typeDef, scratch.typeName, scratch.methodName);
            }
            catch (...)
            {
            }
        }

        // POST-RESUME: rewrite a nested type's prealloc name from the bare innermost name GetTypeDefProps
        // returns (e.g. the compiler closure "<>c") to the fully-qualified "Outer+...+Inner", walking the
        // enclosing chain via GetNestedClassProps and prepending each encloser with '+' (the CLR nested-type
        // separator, matching Function.h). Uses IsTdNested -- ALL nested visibilities -- so tdNestedPrivate/
        // tdNestedAssembly compiler closures are qualified too (a tdNestedPublic|tdNestedFamily mask misses
        // them). Bounded and never throws; on any failure the bare innermost name is left as-is.
        void QualifyNestedTypeName(IMetaDataImport2* metaData, mdTypeDef typeDef, DWORD typeFlags, PreallocTypeName& out) noexcept
        {
            try
            {
                xstring_t qualified(out.first.data()); // innermost name GetTypeDefProps just wrote
                mdTypeDef current = typeDef;
                DWORD flags = typeFlags;

                for (size_t depth = 0; IsTdNested(flags) && depth < MaxTypeNestingDepth; ++depth)
                {
                    mdTypeDef enclosing = 0;
                    if (FAILED(metaData->GetNestedClassProps(current, &enclosing)) || enclosing == 0)
                        break;

                    ULONG nameLen = 0;
                    metaData->GetTypeDefProps(enclosing, nullptr, 0, &nameLen, nullptr, nullptr);
                    if (nameLen == 0)
                        break;

                    std::vector<xchar_t> buffer(nameLen);
                    DWORD enclosingFlags = 0;
                    if (FAILED(metaData->GetTypeDefProps(enclosing, buffer.data(), nameLen, &nameLen, &enclosingFlags, nullptr)))
                        break;

                    qualified = xstring_t(buffer.data()) + _X("+") + qualified;
                    current = enclosing;
                    flags = enclosingFlags;
                }

                // Copy back into the prealloc buffer, truncating to capacity. PreallocTypeName.second is the
                // length INCLUDING the null terminator (NameCache::insert stores .second - 1 chars).
                const size_t maxChars = out.first.size() - 1;
                const size_t n = qualified.size() < maxChars ? qualified.size() : maxChars;
                std::copy_n(qualified.c_str(), n, out.first.data());
                out.first[n] = 0;
                out.second = static_cast<ULONG>(n + 1);
            }
            catch (...)
            {
            }
        }

        // POST-RESUME: assemble one frame's fully-qualified name from the (now-populated) cache, mirroring
        // the thread profiler's three-case handling: functionId==0 -> "Native.Function Call"; resolved ->
        // "Type.Method(params)"; real-but-unresolvable -> "UnknownClass.UnknownMethod(<id>)".
        xstring_t AssembleFrameName(FunctionID functionId)
        {
            if (functionId == 0)
            {
                // NOTE: the managed PprofProfileBuilder.NativeFrameName constant MUST match this exact
                // string -- it keys profile.frame.type = "native" off it. Change both together.
                return _X("Native.Function Call");
            }
            if (!_nameCache.has_fid(functionId))
            {
                xstring_t frameName(_X("UnknownClass.UnknownMethod("));
                frameName.append(to_xstring((unsigned long)functionId));
                frameName.append(_X(")"));
                return frameName;
            }
            const auto& names = _nameCache[functionId];
            xstring_t frameName(names.TypeName());
            frameName.append(_X("."));
            frameName.append(names.MethodName());
            return frameName;
        }

        // POST-RESUME: resolve every captured thread's FunctionID sequence into fully-qualified frame
        // names (metadata + signature + string work, out of the suspend window).
        //
        // M4b -- stale-FunctionID guard. This tick's FunctionIDs were captured under suspend, but the
        // metadata resolution below runs AFTER ResumeRuntime. A collectible-ALC / module / class unload
        // that lands in that gap frees the MethodDesc*/Module* those FunctionIDs (and the surviving
        // _nameCache entries) are raw addresses of, and the allocator may reissue them to unrelated code.
        // Calling the metadata APIs (ResolveIntoCache -> GetTokenAndMetaDataFromFunction / GetFunctionInfo
        // / GetMethodProps) on such a stale FunctionID could dereference freed memory, and a stale cache
        // hit would report the wrong name. InvalidateNameCache (raised from those unload callbacks) sets
        // _nameCacheInvalidationPending; the tick top cleared+consumed any invalidation pending when THIS
        // tick began, so observing it true again here means an unload was signalled during this tick's
        // setup/suspend/capture/resume -- exactly the hazard window. Conversely, false here proves no
        // unload occurred across [tick-top clear, this load], so both the cache and this tick's captured
        // FunctionIDs are coherent and normal resolution is safe.
        //
        // On detection: touch NO metadata for this tick. Clear the (possibly-stale) cache so every frame
        // falls through AssembleFrameName's unknown-frame path (UnknownClass.UnknownMethod(<id>)) -- the
        // same path already taken for any uncached/unresolvable function, which the managed
        // OtlpProfileBuilder handles as an ordinary unresolved .NET frame. The batch is still published,
        // so this tick's thread count and trace-context correlation are preserved; only the frame NAMES
        // are dropped to unknown for this one tick. Chosen over dropping the whole batch because it reuses
        // an already-handled downstream shape and loses strictly less data.
        //
        // Detection is a plain acquire LOAD, never an exchange: the tick top is the SOLE reset point.
        // Consuming the flag here would steal the signal the next tick's top clear relies on and leave the
        // cache stale on the following tick. Leaving it set means the next tick's top re-clears (cheap --
        // the cache is already empty from below) and re-resolves fresh under the reissued addresses.
        //
        // The hazard is NOT merely a one-tick-stale name. Once ModuleUnloadStarted has fired, CoreCLR will
        // free the MethodDesc*/Module* loader-heap memory the surviving FunctionIDs point at; calling the
        // metadata APIs (ResolveIntoCache -> GetTokenAndMetaDataFromFunction / GetFunctionInfo /
        // GetMethodProps) on such a FunctionID dereferences freed memory -- an access violation on Windows
        // (SEH, NOT caught by the post-resume catch(...) under /EHsc) and a SIGSEGV on Linux (also
        // uncatchable). The capture itself is safe (taken under SuspendRuntime, where the CLR cannot run the
        // GC that drives a collectible unload); the window opens only here, after ResumeRuntime.
        //
        // So the flag is re-checked (acquire) before EVERY ResolveIntoCache below, not just once at the top:
        // the first observation clears the cache once and resolves nothing further this tick. This leans on a
        // CoreCLR ordering invariant -- InvalidateNameCache is raised from ModuleUnloadStarted, which fires at
        // the very START of the collectible-LoaderAllocator teardown (vm/loaderallocator.cpp GCLoaderAllocators),
        // whereas the actual loader-heap free (LoaderAllocator::Terminate, reached via the deletion queue)
        // trails it by a full SuspendEE/RestartEE cycle plus a deferred Terminate. The free therefore cannot
        // lap the flag inside the sub-call gap between one per-frame acquire-load and the GetFunctionInfo it
        // guards.
        //
        // Remaining theoretical gap, stated honestly: this is NOT a mutual-exclusion proof. The one frame
        // whose own ResolveIntoCache races the store (flag set DURING its metadata call, after that frame's
        // re-check already passed) still makes that single call. Closing that fully would require serializing
        // resolution against the unload callback (a lock ModuleUnloadStarted takes), which would block the
        // GC/finalizer thread for the whole resolve and tax even CP-disabled processes -- rejected as far
        // heavier than the residual warrants. The per-frame re-check reduces the exposure from the entire
        // resolution loop to that one in-flight call racing a free that is a stop-the-world away.
        void ResolveCapturedFrames()
        {
            // An unload signalled between the tick-top clear (CaptureAllThreads) and here means the surviving
            // cache entries AND this tick's captured FunctionIDs may already name freed metadata: clear and
            // resolve nothing. See the header comment for why this is a load, not an exchange.
            bool unloadSignalled = _nameCacheInvalidationPending.load(std::memory_order_acquire);
            if (unloadSignalled)
            {
                _nameCache.clear();
            }

            for (size_t i = 0; i < _capturedCount; ++i)
            {
                const auto& raw = _capture[i];
                auto& resolved = _resolved[i];
                // Clear here, post-resume: Frames holds last tick's resolved xstring_t names, so freeing
                // them must never happen under suspend (see ResolvedThread's header comment / review C4).
                // Reserved to MaxStackFramesSupported, so the emplace_backs below cannot reallocate.
                resolved.Frames.clear();
                for (const auto functionId : raw.FunctionIds)
                {
                    // Re-check before EACH resolve (see header comment): a ModuleUnloadStarted landing
                    // mid-loop must stop metadata resolution before it dereferences freed loader-heap memory.
                    // The first observation clears the (possibly-stale) cache once; the flag is left set for
                    // the next tick's top to absorb.
                    if (!unloadSignalled && _nameCacheInvalidationPending.load(std::memory_order_acquire))
                    {
                        unloadSignalled = true;
                        _nameCache.clear();
                    }

                    // Skip metadata resolution entirely once an unload was signalled this tick (see above);
                    // AssembleFrameName then emits the frame as unknown from the just-cleared cache.
                    if (!unloadSignalled)
                    {
                        ResolveIntoCache(functionId);
                    }
                    resolved.Frames.emplace_back(AssembleFrameName(functionId));
                }
            }
        }

        // Format the frame's captured method signature and append its parameter list to the method name,
        // turning "Type.Method" into "Type.Method(System.Object, System.Int32)" -- OTel-shaped, so a
        // customer migrating OTel->NR sees identical frames and overloads are distinguishable. Runs during
        // post-resume resolution (ResolveIntoCache), once per newly-resolved functionId. Any failure (parse
        // error, unresolvable token, would-overflow the name buffer) leaves the name-only method name --
        // never throws, never crashes the sampler.
        void AppendSignature(StackFrame& frame) noexcept
        {
            if (frame.sigBlobLength == 0)
                return;

            try
            {
                // Re-fetch the defining module's metadata reader so signature type tokens resolve in the
                // correct scope. Cheap: this runs only for frames being inserted fresh into the cache.
                CComPtr<IMetaDataImport2> metaData;
                mdToken methodToken{};
                if (FAILED(_corProfilerInfo->GetTokenAndMetaDataFromFunction(frame.functionId, IID_IMetaDataImport2, (IUnknown**)&metaData, &methodToken)) || metaData == nullptr)
                    return;

                ByteVector bytes(frame.sigBlob.begin(), frame.sigBlob.begin() + frame.sigBlobLength);
                auto iterator = bytes.cbegin();
                auto methodSignature = SignatureParser::SignatureParser::ParseMethodSignature(iterator, bytes.cend());
                auto resolver = std::make_shared<CorTokenResolver>(metaData);
                const auto params = SignatureParser::FormatParameterList(methodSignature, resolver); // "(...)"

                // methodName.second is the current length INCLUDING the null terminator (NameCache convention).
                auto& buffer = frame.methodName.first;
                const size_t nameLength = frame.methodName.second == 0 ? 0 : frame.methodName.second - 1;
                if (nameLength + params.size() + 1 <= buffer.size())
                {
                    std::copy(params.begin(), params.end(), buffer.begin() + nameLength);
                    buffer[nameLength + params.size()] = _X('\0');
                    frame.methodName.second = static_cast<ULONG>(nameLength + params.size() + 1);
                }
            }
            catch (...)
            {
            }
        }

        // Contain a structured (SEH) fault raised INSIDE DoStackSnapshot while the runtime is suspended.
        //
        // DoStackSnapshot walks a target thread's native+managed stack; a corrupt frame, a torn stack, or
        // a race the CLR's own guards miss can raise an access violation (or another structured exception)
        // from inside the walk. On Windows the profiler is built with /EHsc, under which catch(...) does
        // NOT catch structured exceptions -- so such a fault would blow straight past the C++ catch in
        // ProfileAllThreads, terminate the process, AND (worse than a plain crash) leave the runtime
        // permanently suspended, because ResumeRuntime in CaptureAllThreads is never reached: every other
        // thread stays frozen while the process tears down. Wrapping just this one call in __try/__except
        // turns a fault into an ordinary failed-snapshot HRESULT, so the thread is skipped, the capture
        // loop continues, and ResumeRuntime still runs.
        //
        // Isolated in its own function with no C++ objects that require unwinding, because MSVC forbids
        // __try/__except in a frame that also needs C++ exception unwinding (C2712) -- ProfileAllThreads'
        // loop constructs ThreadProfile/TraceContext locals and so cannot host the __try itself. Logging
        // is deliberately absent (this runs inside the suspend window, where taking StdLog's mutex or
        // allocating could deadlock against a frozen app thread); a contained fault is surfaced by the
        // failedSnapshotCount tally that ProfileAllThreads reports post-resume.
        //
        // Linux/CoreCLR has no SEH -- an access violation there is a process-level signal, outside the
        // scope of this containment -- so the call is issued directly. This does not regain the Linux
        // libstdc++ concern (a C++ throw allocating via __cxa_allocate_exception under suspend): the whole
        // suspend window is allocation-free and throw-free by construction (preallocated capture buffers,
        // wait-free noexcept map reads, an HRESULT-returning DoStackSnapshot), so no C++ exception arises
        // here to allocate in the first place.
        HRESULT DoStackSnapshotContained(ThreadID threadId, ThreadProfile& threadProfile) noexcept
        {
#ifdef PAL_STDCPP_COMPAT
            return _corProfilerInfo->DoStackSnapshot(threadId, StaticStackFrameCallback,
                COR_PRF_SNAPSHOT_INFO::COR_PRF_SNAPSHOT_DEFAULT, &threadProfile, nullptr, 0);
#else
            __try
            {
                return _corProfilerInfo->DoStackSnapshot(threadId, StaticStackFrameCallback,
                    COR_PRF_SNAPSHOT_INFO::COR_PRF_SNAPSHOT_DEFAULT, &threadProfile, nullptr, 0);
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                // Treat a fault during the walk as a failed snapshot: ProfileAllThreads drops the thread
                // like any other DoStackSnapshot failure and counts it, and the runtime is still resumed.
                return E_FAIL;
            }
#endif
        }

        // Visit the tick's selected threads and DoStackSnapshot each one into a preallocated frame buffer,
        // resolving names into the reused NameCache (mirrors ThreadProfiler::ProfileAllThreads). Runs
        // under the suspend rule -- see the class header.
        //
        // Writes into the persistent _capture buffer (preallocated to ThreadCountForReservation slots,
        // before suspend): _capturedCount successfully-walked threads land in _capture[0.._capturedCount),
        // each slot updated in place so nothing here can allocate. A tick with more walk candidates than slots
        // visits min(candidates, slots) of them -- the least recently visited (see PlanVisits), or on the
        // full-walk fallback a rotating positional window (see PlanCaptureWindow); the rest (overflowCount) are
        // deferred to later ticks rather than growing the buffer under suspend or dropping a fixed subset.
        void ProfileAllThreads(uint32_t& failedSnapshotCount, uint32_t& overflowCount, uint32_t& exceptionCount,
            uint32_t& truncatedStackCount)
        {
            _capturedCount = 0;
            failedSnapshotCount = 0;
            overflowCount = 0;
            exceptionCount = 0;
            truncatedStackCount = 0;
            _fallbackVisitStart = 0;
            _fallbackVisitCount = 0;

            // _threadList was populated by EnumerateThreadsInto() BEFORE the suspend window opened -- no
            // enumeration or allocation happens here, under suspend.
            //
            // Skip-idle: PrepareWalkList (first step under suspend) built _walkList -- the enumerated threads minus those
            // skipped as idle -- and the selection and deferred count below apply to THAT list, so a skipped
            // thread never consumes capacity or counts as deferred. Binding a reference to one of two pre-built
            // member vectors allocates nothing.
            //
            // Least recently visited first: walk _walkList in order and visit the entries PrepareWalkList's
            // PlanVisits selected -- LastVisitTick below the plan's threshold, or equal to it while tie quota
            // remains. The walk list changes size and order every tick (the idle set changes), so a positional
            // offset over it could pass one busy thread over for many ticks until its CPU baseline was pruned;
            // selecting by last visit bounds the wait instead (ceil((N-1) / capacity) busy ticks with no new
            // threads, N = enumerated threads -- see PlanVisits). Each visited entry is marked in _walkLastVisit
            // (a write into the pre-sized vector) for the post-resume stamp, whether or not its snapshot succeeds.
            //
            // Full-walk fallback (a contained PrepareWalkList failure or an enumeration that outgrew the walk
            // buffers: _useWalkList false): walk _threadList with the positional round-robin window instead (see
            // PlanCaptureWindow) -- that list has no skips, so it is stable across ticks. The window actually
            // walked is recorded for the post-resume stamp.
            //
            // Visiting exactly min(candidates, capacity) threads also avoids paying DoStackSnapshot's cost under
            // suspend for threads that would only be dropped.
            const bool selectByLastVisit = _useWalkList;
            const std::vector<ThreadID>& walkList = selectByLastVisit ? _walkList : _threadList;
            const size_t threadCount = walkList.size();
            const size_t capacity = _capture.size();
            const size_t visitTarget = capacity < threadCount ? capacity : threadCount;
            size_t start = 0;
            if (!selectByLastVisit)
            {
                const CaptureWindow window = PlanCaptureWindow(threadCount, capacity, _rotationOffset);
                _rotationOffset = window.nextOffset;
                start = window.start;
                _fallbackVisitStart = start;
            }
            // Threads deferred to a later tick (not permanently dropped). 0 when every candidate fit this tick.
            overflowCount = static_cast<uint32_t>(threadCount - visitTarget);

            const uint64_t threshold = _visitPlan.threshold;
            size_t tiesLeft = _visitPlan.tieQuota;
            size_t visitedCount = 0;
            for (size_t step = 0; step < threadCount && visitedCount < visitTarget; ++step)
            {
                size_t walkIndex = step;
                if (selectByLastVisit)
                {
                    // Shared selection rule, so this stack-walk pass and ClassifyWalkOnCpuUnderSuspend's
                    // counter-read pass visit the byte-identical set (see SelectsWalkEntry).
                    const uint64_t lastVisit = walkIndex < _walkLastVisit.size() ? _walkLastVisit[walkIndex] : uint64_t{ 0 };
                    if (!SelectsWalkEntry(lastVisit, threshold, tiesLeft))
                    {
                        continue;
                    }
                }
                else
                {
                    walkIndex = (start + step) % threadCount;
                }

                // Read the flag directly rather than via IsShutdownRequested(): that helper logs, and
                // LogStuff takes StdLog's shared mutex and allocates. A frozen app thread holding that
                // mutex (or the CRT heap lock) would block the sampler here forever, ResumeRuntime would
                // never be reached, and the whole process would hang. Shutdown is already logged by the
                // IsShutdownRequested() call in SamplingThreadStart, outside the suspend window.
                if (_shuttingDown.load())
                {
                    break;
                }

                // Mark the visit (post-resume stamp), before the walk so a failed snapshot still counts.
                ++visitedCount;
                if (selectByLastVisit)
                {
                    if (walkIndex < _walkLastVisit.size())
                    {
                        _walkLastVisit[walkIndex] = VisitedThisTick();
                    }
                }
                else
                {
                    _fallbackVisitCount = visitedCount;
                }
                const auto threadId = walkList[walkIndex];

                try
                {
                    // Scratch slot for this thread's trace context, stamped by StaticStackFrameCallback on
                    // its first invocation -- i.e. while DoStackSnapshot itself has this thread suspended.
                    // That is the only suspension guarantee available on EVERY platform: global
                    // SuspendRuntime is called unconditionally in the code, gated at RUNTIME by _isCoreClr
                    // (NOT compile-time PAL_STDCPP_COMPAT -- see CaptureAllThreads and Init), so it runs on
                    // CoreCLR on every OS including Windows. On .NET Framework (_isCoreClr false) it is
                    // skipped and DoStackSnapshot's own per-target-thread suspend is the sole freeze, ending
                    // the instant DoStackSnapshot returns below. Either way the trace-context stamp here
                    // relies only on DoStackSnapshot's per-thread suspend, which holds on every platform.
                    // Declared local
                    // (not written to _capture directly) so an overflow/failure drop below simply discards
                    // it along with everything else this walk produced.
                    TraceContext threadContext{};

                    ThreadProfile threadProfile(threadId, _corProfilerInfo, _nameCache, *_stackwalk, _traceContexts, _retiredSpans, threadContext);

                    // If context is NULL, the walk begins at the last available managed frame for the
                    // target thread (mirror ThreadProfiler.h:585). Routed through DoStackSnapshotContained
                    // so a structured (SEH) fault inside the walk on Windows/EHsc is contained and the
                    // runtime is still resumed, rather than crashing with the runtime left suspended.
                    const auto result = DoStackSnapshotContained(threadId, threadProfile);

                    // A managed thread with no managed frames, or one that died between Enum and snapshot,
                    // fails here -- record it and skip, never fatal. A stack deeper than
                    // MaxStackFramesSupported also reports failure (CORPROF_E_STACKSNAPSHOT_ABORTED)
                    // because our callback deliberately aborted the walk; those frames are still good, so
                    // count the truncation instead of dropping the sample.
                    if (threadProfile._truncated)
                    {
                        ++truncatedStackCount;
                    }
                    else if (FAILED(result))
                    {
                        ++failedSnapshotCount;
                        continue;
                    }

                    // Reuse the next free slot in place; stale data from an earlier occupant is fully
                    // overwritten below. No per-thread overflow guard is needed: visitTarget is
                    // capped at _capture.size() and failed snapshots only lower _capturedCount, so this
                    // index can never reach the slot count.
                    auto& captured = _capture[_capturedCount];
                    captured.ManagedThreadId = threadId;

                    // Resolve the OS thread id from the ThreadID HERE, under suspend, NOT post-resume. A
                    // ThreadID is a Thread* that is valid only until ThreadDestroyed fires; on CoreCLR the
                    // runtime is globally suspended for this whole loop, so the thread cannot be destroyed
                    // and the mapping is safe. (On .NET Framework there is no global suspend, but this call
                    // sits in the same tight loop as the walk instead of after resume + all name/metadata
                    // resolution, shrinking the death window to negligible.) GetThreadInfo is a cheap
                    // Thread* getter -- no allocation, no metadata -- so it is safe under suspend. The
                    // HRESULT IS checked: defaulting a failure to 0 would let two different unresolved
                    // threads collide on the same _prevCpuSamples[0] key and cross-contaminate each other's
                    // CPU-time baseline. NextSyntheticThreadId() mints a fresh, never-repeating id from the
                    // top of the DWORD range instead, so a failure is always its own key -- the post-resume
                    // name/CPU lookups still treat it as "no name, delta unknown" since no real baseline will
                    // ever match it.
                    captured.OsThreadId = 0;
                    captured.OsThreadIdResolved = true;
                    if (FAILED(_corProfilerInfo->GetThreadInfo(threadId, &captured.OsThreadId)))
                    {
                        captured.OsThreadId = NextSyntheticThreadId();
                        captured.OsThreadIdResolved = false;
                    }

                    // On-CPU run state, classified under suspend into _walkRunStates (sized to the walk list;
                    // empty only after a contained PrepareWalkList failure). Indexed read of a pre-sized vector --
                    // no allocation.
                    captured.RunState = walkIndex < _walkRunStates.size() ? _walkRunStates[walkIndex] : uint8_t{ RunStateUnknown };

                    // threadContext was stamped by StaticStackFrameCallback DURING DoStackSnapshot, while
                    // this specific thread was suspended -- true on every platform, unlike a read gated on
                    // global SuspendRuntime (CoreCLR/Linux only). If the walk failed before the
                    // callback ever ran (rare: e.g. zero managed frames), threadContext stays the zero
                    // value it was initialized to, same as a genuine TryGet miss. Plain copy here, not a
                    // fresh TryGet -- re-reading now would be the exact post-resume race this replaces.
                    captured.Context = threadContext;

                    // IsAgentWork is a wait-free atomic load (allocation-free, no CLR calls), so it is safe
                    // under suspend. It is the thread-IDENTITY signal that catches agent threads parked in
                    // System.Threading.Monitor.Wait, which no frame-text predicate can see.
                    captured.IsAgentWork = _agentWork.IsAgentWork(threadId);

                    // Copy the FunctionID sequence out of the reused walk buffer now, since it is
                    // overwritten by the next thread; metadata/signature resolution is deferred to
                    // post-resume. clear() retains capacity (reserved to MaxStackFramesSupported), so these
                    // push_backs cannot reallocate.
                    captured.FunctionIds.clear();
                    for (auto it = std::begin(threadProfile._stackwalk); it != threadProfile._frameNext; ++it)
                    {
                        captured.FunctionIds.push_back(it->functionId);
                    }

                    ++_capturedCount;
                }
                catch (...)
                {
                    // Counted rather than logged: logging here would take StdLog's mutex and allocate
                    // inside the suspend window.
                    ++exceptionCount;
                }
            }
        }

        // Enumerate all active managed threads via ICorProfilerInfo::EnumThreads in batches
        // (mirror ThreadProfiler::GetThreads, ThreadProfiler.h:450-488).
        // Fill `out` with the current managed thread IDs. MUST be called OUTSIDE the suspend window (see the
        // _threadList member comment): EnumThreads and this vector's own storage would risk a heap-lock
        // deadlock if run while an app thread is suspended holding the CRT heap lock. `out` is cleared first
        // but keeps its capacity, so steady-state ticks reuse the buffer without allocating.
        void EnumerateThreadsInto(std::vector<ThreadID>& out) const
        {
            out.clear();
            CComPtr<ICorProfilerThreadEnum> threadEnum;
            if (SUCCEEDED(_corProfilerInfo->EnumThreads(&threadEnum)))
            {
                const int ThreadEnumBatchSize = 40;
                std::array<ThreadID, ThreadEnumBatchSize> threadIDBatch;
                const auto batchBegin = threadIDBatch.data();
                ULONG celtFetched{};
                HRESULT hr{};
                if (SUCCEEDED(threadEnum->GetCount(&celtFetched)))
                {
                    out.reserve(celtFetched);
                }
                celtFetched = 0;
                while (SUCCEEDED(hr = threadEnum->Next(ThreadEnumBatchSize, batchBegin, &celtFetched)))
                {
                    for (ULONG idx = 0; idx != celtFetched; ++idx)
                    {
                        out.push_back(batchBegin[idx]);
                    }

                    if (S_FALSE == hr)
                    {
                        break;
                    }
                }
                if (FAILED(hr))
                {
                    LogError(L"CP: ", __func__, L": thread enum Next() failed");
                }
            }
            else
            {
                LogError(L"CP: ", __func__, L": Could not get thread enumerator");
            }
        }

        // Per-frame snapshot callback. Records ONLY the FunctionID into the preallocated StackWalk array;
        // name/type/signature resolution is deferred to the post-resume ResolveCapturedFrames pass. Runs
        // under the suspend rule (see the class header) -- no allocation, metadata calls, locks, or logging.
        //
        // Returning anything other than S_OK makes the CLR abort the walk (SWA_ABORT ->
        // CORPROF_E_STACKSNAPSHOT_ABORTED), which is how the overflow path below stops a too-deep walk.
        // Frames already written to the buffer survive the abort.
        static HRESULT __stdcall StaticStackFrameCallback(uintptr_t functionId, uintptr_t /* instructionPointer */, uintptr_t /* frameInfo */, uint32_t /* contextSize */, uint8_t[] /* context */, void* clientData)
        {
            try
            {
                const HRESULT StackTooDeep = S_FALSE;

                ThreadProfile& threadProfile = *static_cast<ThreadProfile*>(clientData);

                // Stamp the trace context on the FIRST callback invocation for this thread, before any
                // frame/overflow handling below (including the early truncation return) -- this is the
                // one point in the whole capture that is guaranteed suspended on every platform: the CLR
                // is calling back synchronously from inside DoStackSnapshot, which suspends exactly this
                // target thread for the duration of the call, independent of whether global SuspendRuntime
                // ran (CoreCLR/PAL_STDCPP_COMPAT only -- see CaptureAllThreads). TryGet is wait-free,
                // lock-free, allocation-free and makes no CLR calls, so it is safe here. Guarded by
                // _contextCaptured so a deep, multi-frame walk only pays for one read.
                if (!threadProfile._contextCaptured)
                {
                    // Resolve this thread's context, then reject it if its span's transaction has already
                    // ended. The second check is what closes the cross-thread gap: this thread's slot may
                    // still hold a context whose transaction ended on a different thread, and nothing can
                    // clear this slot except this thread itself.
                    //
                    // Still wait-free, lock-free, allocation-free, and clock-free: Contains is a bounded
                    // probe of at most MaxProbes acquire-loads, the same computational shape as the slot
                    // probe TryGet just performed. Nothing here can block a suspended thread.
                    if (threadProfile._traceContexts.TryGet(threadProfile._managedTID, threadProfile._contextOut)
                        && threadProfile._retiredSpans.Contains(threadProfile._contextOut.SpanId))
                    {
                        // Same outcome as a genuine no-context slot: the sample is kept, only the link is
                        // dropped (the managed OtlpProfileBuilder encodes zeros as link index 0).
                        threadProfile._contextOut = TraceContext{};
                    }
                    threadProfile._contextCaptured = true;
                }

                // The CLR walks leaf (last-pushed) frame first, root/Main last, so the frames already in the
                // buffer when we hit the cap are the leaf-most MaxStackFramesSupported of the stack -- exactly
                // the end worth keeping, since that is where the CPU time being sampled actually is. Abort the
                // walk rather than paying the rest of the suspend window for frames we would discard.
                //
                // The previous behavior (inherited from ThreadProfiler.h) wrapped _frameNext back to begin() to
                // keep the root instead. That silently lost frames: ProfileAllThreads reads
                // [begin, _frameNext), so after a wrap only the ((depth - 1) mod cap) + 1 most recently
                // written frames were read back -- as few as ONE frame out of an arbitrarily deep stack --
                // and the sample was still reported as a normal, successful capture with no counter or log.
                if (threadProfile._frameNext == std::end(threadProfile._stackwalk))
                {
                    threadProfile._truncated = true;
                    return StackTooDeep;
                }

                // Record ONLY the FunctionID here. All name/type/signature resolution is deferred to the
                // post-resume ResolveCapturedFrames pass -- keeping metadata calls and allocation out of the
                // callback shrinks the suspend window and avoids taking metadata locks while an app thread is
                // suspended (a deadlock-risk class). The callback is now genuinely zero-alloc, no-metadata.
                threadProfile._frameNext->functionId = functionId;
                ++threadProfile._frameNext;
            }
            catch (...)
            {
            }
            return S_OK;
        }

        // Free the per-session sampling buffers back to the allocator so a stopped session's peak memory
        // shrinks back instead of staying resident until the profiler object is destroyed. Callers MUST
        // guarantee the sampler worker thread is not inside CaptureAllThreads: Stop() enforces this by
        // holding SuspendMutex (the whole capture cycle runs under it) with _samplingActive already
        // false; Shutdown() enforces it by having joined the worker. Nothing here touches CLR state or
        // takes a lock that could be held under suspend, and every operation is on a worker-owned buffer,
        // so it is a plain, allocation-freeing reset.
        //
        // swap-with-a-fresh-empty is used instead of clear() because clear()/shrink_to_fit() does not
        // *guarantee* the capacity is returned (shrink_to_fit is a non-binding request); swapping in an
        // empty container is the guaranteed release idiom. The next Start() re-allocates lazily on the
        // worker's first tick via the size guards in CaptureAllThreads, so this only trades a small
        // restart cost for the retained memory between sessions.
        //
        // Deliberately does NOT clear _nameCache: it is a BoundedLruCache (fixed cap, cannot grow
        // without bound), and clearing it would force every frame to re-resolve its type/method metadata
        // on the next session. That is memory we keep on purpose to make restarts cheap -- a genuine
        // memory/restart-latency tradeoff, resolved in favor of keeping the bounded cache. _resolveScratch
        // (one fixed ~4 KB frame) is likewise left alone -- not worth churning.
        void ReleaseSamplingResources() noexcept
        {
            _stackwalk.reset();

            std::vector<CapturedThread>().swap(_capture);
            std::vector<ResolvedThread>().swap(_resolved);
            std::vector<ThreadID>().swap(_threadList);
            std::vector<uint8_t>().swap(_encodeScratch);
            // Constructing the empty replacement map can allocate (MSVC's unordered_map allocates its
            // sentinel node in the default ctor), and this function is noexcept: a bad_alloc here would
            // call std::terminate and take the host process down during Stop/Shutdown. Fall back to
            // clear(), which never allocates; it frees the nodes and keeps only the bucket array.
            try
            {
                std::unordered_map<DWORD, CpuBaseline>().swap(_prevCpuSamples);
            }
            catch (...)
            {
                _prevCpuSamples.clear();
            }
            std::vector<std::pair<DWORD, ThreadCpuSample>>().swap(_cpuSamplesThisTick);

            // Drop the first-capture session-start reference. The next Start() re-captures it, so a thread
            // that existed through the stop/start reads as created before the new session -> first delta -1.
            _sessionStartReference.store(0, std::memory_order_relaxed);

            // Walk-list state. The tid cache is session state too: a ThreadID -> tid mapping
            // must never survive into the next session (the Thread* may be freed and reused by then). Its
            // on-CPU handles (and any still queued for closing) are closed first -- dropping the entries would
            // otherwise leak them.
            CloseAllOnCpuCounters();
            ClosePendingOnCpuCounters();
            try
            {
                std::unordered_map<ThreadID, TidCacheEntry>().swap(_tidCache);
            }
            catch (...)
            {
                _tidCache.clear();
            }
            std::vector<DWORD>().swap(_preTids);
            std::vector<uint8_t>().swap(_preSkip);
            _preReadsValid = false;
            std::vector<DWORD>().swap(_tidSortScratch);
            std::vector<ThreadID>().swap(_walkList);
            std::vector<DWORD>().swap(_walkTids);
            std::vector<uint8_t>().swap(_walkRunStates);
            std::vector<OnCpuCounterHandle>().swap(_preOnCpu);
            std::vector<int64_t>().swap(_preOnCpuBaselines);
            std::vector<OnCpuCounterHandle>().swap(_walkOnCpu);
            std::vector<int64_t>().swap(_walkOnCpuBaselines);
            std::vector<uint64_t>().swap(_walkLastVisit);
            std::vector<uint64_t>().swap(_walkVisitScratch);
            _visitPlan = VisitPlan{ 0, 0 };
            _fallbackVisitStart = 0;
            _fallbackVisitCount = 0;
            std::vector<OnCpuCounterHandle>().swap(_pendingOnCpuCloses);
            std::vector<DWORD>().swap(_idleSkippedTids);
            _useWalkList = false;
            _lastTickIdleSkippedCount = 0;
            _loggedWalkListFailure = false;
            _walkListFailed = false;
            _walkBuffersShortCount = 0;

            _capturedCount = 0;
            _rotationOffset = 0;
            _captureTick = 0;
            _lastTickDeferredCount = 0;

            _sampleBuffers.Reset();
        }

        //
        // Shutdown -- set during shutdown; the worker checks this to terminate.
        //
        std::atomic<bool> _shuttingDown{ false };

        // Whether the worker should actively sample (toggled by Start()/Stop()); the worker thread
        // itself lives until Shutdown().
        std::atomic<bool> _samplingActive{ false };

        // Sampling interval in milliseconds, set by Start().
        std::atomic<uint32_t> _intervalMs{ 0 };

        // Set by InvalidateNameCache() (raised from the CLR's Assembly/Module/Class unload callbacks, on
        // an arbitrary CLR thread) and read by the sampler worker at TWO points per tick:
        //   1. the tick top (CaptureAllThreads), which exchange()s it false and clears _nameCache before
        //      any frame is resolved -- the SOLE reset point; and
        //   2. post-resume (ResolveCapturedFrames), a plain LOAD that, if true, means an unload was
        //      signalled DURING this tick (after the tick-top reset), so this tick's captured FunctionIDs
        //      may be stale -- resolution is skipped and frames are emitted unknown (M4b).
        // Deferred rather than cleared inline because _nameCache is single-threaded, worker-owned, and not
        // safe to mutate from the callback thread while the worker may be mid-resolution.
        //
        // Ordering: InvalidateNameCache stores with release; both worker reads acquire. The flag itself
        // carries no data payload (the freed MethodDesc*/Module* are CLR-owned), so relaxed would suffice
        // for the flag's own visibility, but the release/acquire pairing gives a clean, future-proof
        // happens-before between the unload callback and the worker's clear/emit-unknown decision.
        std::atomic<bool> _nameCacheInvalidationPending{ false };

        //
        // Wake -- lets Stop()/Shutdown() interrupt the worker's interval sleep promptly.
        //
        mutable std::mutex _mtx_wake;
        std::condition_variable _cv_wake;

        // Lifecycle mutex -- serializes Start()/Stop()/Shutdown() so the joinable() check, thread
        // create, join(), and _shuttingDown/_samplingActive resets never interleave across concurrent
        // callers. DISTINCT from _mtx_wake (which only guards the sampler wake condition): the worker
        // thread takes _mtx_wake but never _mtx_lifecycle, so holding _mtx_lifecycle across join()
        // cannot deadlock the worker. Lock ordering is always _mtx_lifecycle then _mtx_wake; no path
        // takes them in the opposite order.
        std::mutex _mtx_lifecycle;

        // Worker thread that periodically samples all managed threads.
        std::thread _workerThread;

        // Test-only lifecycle hooks (default-inert; only ever set by ContinuousProfilerLifecycleTest).
        // _failWorkerCreationForTesting forces one Start()'s std::thread creation to throw so the failure/
        // catch path can be driven deterministically; _onStartCatchForTesting runs at the top of that catch
        // handler so a probe thread can observe whether the lifecycle lock is still held. See
        // SetFailWorkerCreationForTesting / SetOnStartCatchForTesting.
        std::atomic<bool> _failWorkerCreationForTesting{ false };
        std::function<void()> _onStartCatchForTesting;

        // _reservationFailpointForTesting fires partway through CaptureAllThreads' per-session reservation
        // block (after the _capture temp, before the _resolved temp), so a test can throw there to prove
        // the reservation is all-or-nothing. Empty in production -- one null-function check on the rare
        // first-tick/retune reservation path only. See SetReservationFailpointForTesting.
        std::function<void()> _reservationFailpointForTesting;

        // _captureWindowFailpointForTesting fires INSIDE the stop-the-world window in CaptureAllThreads --
        // after a successful SuspendRuntime, in the same try block as ProfileAllThreads -- so a test can
        // throw there to model a capture that faults while the runtime is suspended, and assert the
        // catch(...) still lets ResumeRuntime run (never leaving the runtime permanently suspended). Empty
        // in production -- one null-function check per tick. See SetCaptureWindowFailpointForTesting.
        std::function<void()> _captureWindowFailpointForTesting;

        // Interface to the CLR execution engine and metadata services. Provided during profiler Initialize.
        CComPtr<ICorProfilerInfo4> _corProfilerInfo;
        CComPtr<ICorProfilerInfo10> _corProfilerInfo10;

        // Decides whether CaptureAllThreads suspends the runtime wide (CoreCLR) or relies solely on
        // DoStackSnapshot's per-thread suspend (.NET Framework) -- see Init.
        bool _isCoreClr = false;

        // Set once the first missing-ICorProfilerInfo10 tick has logged a Warn (see CaptureAllThreads).
        // The condition is permanent for the process (this runtime will never support Continuous
        // Profiling), so every subsequent tick logs at Debug instead of re-warning every sample interval.
        bool _loggedUnsupportedRuntimeWarning = false;

        // Preallocated stack-frame buffer, reused across ticks. Allocated lazily on the first capture
        // (outside the suspend window). NEVER allocated while the runtime is suspended.
        std::unique_ptr<StackWalk> _stackwalk;

        // Persistent per-tick capture buffer. Resized ONCE, to ThreadCountForReservation slots, on the
        // first CaptureAllThreads call -- outside the suspend window -- with each slot's FunctionIds
        // vector reserved to MaxStackFramesSupported. Every tick thereafter, ProfileAllThreads reuses
        // slots [0, _capturedCount) in place (clear() + push_back, never resize/emplace_back), so no
        // allocation is possible while the runtime is suspended. Slots at or beyond _capturedCount hold
        // stale data from an earlier tick and must not be read until claimed and overwritten again.
        std::vector<CapturedThread> _capture;

        // Resolved output, indexed in lockstep with _capture (same size, same [0, _capturedCount) bound).
        // ONLY ever written by ResolveCapturedFrames/EnrichCapturedThreads and read by EncodeAndPublish --
        // all post-resume. Nothing in ProfileAllThreads (the suspend-window code) may touch this.
        std::vector<ResolvedThread> _resolved;

        // Number of valid, freshly-written entries in _capture/_resolved for the current/most recent tick.
        // Set by ProfileAllThreads (under suspend); read by ResolveCapturedFrames, EnrichCapturedThreads,
        // and EncodeAndPublish (all post-resume) to bound their iteration.
        size_t _capturedCount{ 0 };

        // Round-robin start offset for the FULL-WALK FALLBACK only (_useWalkList false; the walk-list path selects
        // by last visit -- see PlanVisits), carried across ticks and advanced by each fallback tick's visitCount
        // (see PlanCaptureWindow / ProfileAllThreads). Only ever touched by the sampler thread. When live threads
        // exceed the capture slots this rotates which threads are sampled each fallback tick so no fixed subset is
        // permanently dropped; when they fit it is a no-op. Unbounded growth is harmless -- it is always read
        // modulo the current thread count.
        size_t _rotationOffset{ 0 };

        // Threads enumerated but not visited on the most recent tick (the BatchStats `deferred` count).
        // Sampler thread only; kept for the post-resume overflow log and the unit-test seam.
        uint32_t _lastTickDeferredCount{ 0 };

        // Managed-thread ID list for the current tick. Filled by EnumerateThreadsInto() BEFORE the runtime is
        // suspended -- EnumThreads plus building this ID vector must NOT happen inside the suspend window: an
        // app thread suspended while holding the CRT heap lock would deadlock any allocation here (the same
        // hazard the _capture/_stackwalk preallocation avoids). OTel enumerates pre-suspend for this reason.
        // Reserved ONCE to ThreadCountForReservation (outside the window) and reused every tick; clear()
        // retains capacity so steady-state ticks do not allocate. A tick that sees more managed threads than
        // the reserve grows it -- but only ever while the runtime is running, never suspended.
        std::vector<ThreadID> _threadList;

        // Type/method name cache, reused across ticks. Populated post-resume in ResolveCapturedFrames
        // (never touched inside the snapshot callback, which now only records FunctionIDs).
        NameCache _nameCache;

        // Reusable scratch frame for post-resume name/signature resolution (prealloc name + sig buffers),
        // so ResolveIntoCache does not allocate ~4 KB per resolved function. Touched only by the sampling
        // thread, after resume.
        StackFrame _resolveScratch;

        // Per-thread active trace context, written by app threads via Set/ResetTraceContext and read by
        // the sampler (by CLR ManagedThreadId) while the runtime is suspended. Lock-free + wait-free
        // reads so it is safe to touch inside the suspend window without deadlock (see TraceContextMap.h).
        TraceContextMap _traceContexts;

        // Per-thread agent-owned-dispatch depth counter, written by Scheduler's timer callbacks via
        // Set/ResetAgentWork and read by the sampler (by CLR ThreadID) while the runtime is suspended.
        // Lock-free + wait-free reads, same suspend-window-safety requirement as _traceContexts (see
        // AgentWorkMap.h).
        AgentWorkMap _agentWork;

        // Span ids whose transaction has ENDED, so the sampler can refuse to link a sample to a dead
        // span. Separate from _traceContexts on purpose: transaction end runs on whatever thread
        // completes (or finalizes) the transaction, which is routinely NOT the thread that pushed the
        // context, and clearing that thread's slot from here would break the single-writer-per-slot
        // invariant _traceContexts depends on. Invalidating the VALUE instead of the SLOT keeps that
        // invariant intact by construction. Read inside the suspend window (wait-free), written from
        // arbitrary app threads and from the GC finalizer thread, compacted on the sampling thread.
        RetiredSpanRegistry _retiredSpans;

        // Per-thread cell in which an app thread publishes the span id it is ABOUT to push, so a
        // compaction pass can count an in-flight push as live. Narrows -- does not close -- the window in
        // which a snapshot cannot see a push that has been decided but not yet published; see
        // PendingPushMap.h and RetiredSpanRegistry::CompactAgainst for exactly what it does and does not
        // prove. Keyed by ThreadID and never tombstoned by a transaction event, which is why it cannot be
        // a field in a _traceContexts slot.
        PendingPushMap _pendingPushes;

        // Edge-triggered latch for the registry-overflow warning, so a sustained overflow episode warns
        // once rather than on every terminating transaction. Mirrors _loggedMidBatchTruncationWarning --
        // but ATOMIC, because unlike that sampling-thread-only latch this one is touched from arbitrary app
        // threads and from the GC finalizer thread (see RetireSpans). Relaxed throughout: the two fields
        // are not updated as a pair, so a race can still repeat or skip one warning, which is accepted and
        // is the only thing at stake. What the atomics buy is that it is a defined outcome rather than a
        // data race.
        std::atomic<bool> _loggedRetiredSpanOverflowWarning{ false };

        // Overflow total already reported, so the warning re-arms for a genuinely new episode.
        std::atomic<uint64_t> _reportedRetiredSpanOverflowCount{ 0 };

        // Throttle counter for the SetTraceContext push diagnostic (see ShouldLogPushDiagnostic).
        std::atomic<uint32_t> _pushDiagnosticCount{ 0 };

        // Cross-tick per-OS-thread CPU baseline, keyed by OS thread id. Read/written only on the sampler
        // thread, only post-resume (allocation is fine here). Slots reserved in EnrichCapturedThreads and
        // MERGED after each publish in CommitCapturedCpuBaselines (see CommitCpuBaselines), for the delivered
        // samples only, so a thread deferred past this tick's capture capacity keeps its baseline;
        // entries are pruned only once a thread has gone unrefreshed past the prune horizon (dead). The
        // stored creation stamp is what keeps a recycled tid from inheriting the previous holder's baseline
        // (see ComputeCpuDeltaNanos).
        std::unordered_map<DWORD, CpuBaseline> _prevCpuSamples;

        // This tick's CPU readings in capture order, collected during EnrichCapturedThreads' loop and merged
        // into _prevCpuSamples after the publish (CommitCapturedCpuBaselines). Reused across ticks (clear() keeps
        // capacity) so steady-state ticks do not reallocate; only touched by the sampler thread, post-resume.
        std::vector<std::pair<DWORD, ThreadCpuSample>> _cpuSamplesThisTick;

        // Monotonic tick counter, incremented once per capture in EnrichCapturedThreads. Stamps each CPU
        // baseline's LastSeenTick so PruneCpuBaselines can age out dead threads. Reset with the rest of the
        // per-session state in ReleaseSamplingResources.
        uint64_t _captureTick{ 0 };

        // Session-start reference for the first-capture CPU recovery, in the platform's creation-stamp
        // units (Windows: FILETIME 100-ns ticks; Linux: ns since boot). 0 = not captured, which forces the safe
        // -1 first delta. Set by CaptureSessionStartReference when Start() takes sampling from inactive to active,
        // zeroed in ReleaseSamplingResources. Written by Start() (under _mtx_lifecycle) and Stop/Shutdown, read
        // by the sampler post-resume: atomic so those accesses never form a data race. Relaxed is enough -- the
        // value is a standalone stamp that orders nothing else, and Start() stores it before the seq_cst
        // _samplingActive store the worker synchronizes on.
        std::atomic<uint64_t> _sessionStartReference{ 0 };

        // ---- Pre-enumeration / under-suspend skip-idle and on-CPU run state (see ReadCachedThreadsBeforeEnumeration,
        // PrepareWalkList). Sampler thread only. ----

        // One ThreadID -> OS tid mapping learned UNDER SUSPEND (ProfileAllThreads -> EnrichCapturedThreads),
        // stamped with the PrepareWalkList generation in which its ThreadID was last enumerated.
        struct TidCacheEntry
        {
            DWORD OsThreadId{ 0 };
            uint64_t Generation{ 0 };
            // Result of this tick's pre-enumeration skip-idle read (ReadCachedThreadsBeforeEnumeration),
            // consumed by PrepareWalkList.
            bool PreSkipIdle{ false };
            // On-CPU run state: the counter source for OsThreadId (Windows thread handle, OWNED by this
            // entry -- closed, or queued for closing, whenever the entry is erased or remapped, and at session
            // stop; Linux: the tid), opened post-resume. And this tick's pre-enumeration baseline read (-1 =
            // none / failed), consumed by PrepareWalkList.
            OnCpuCounterHandle OnCpu{};
            int64_t OnCpuBaseline{ -1 };
            // Creation stamp (ThreadCpuSample::StartStamp) of OsThreadId's last successful post-resume CPU read;
            // 0 = none yet. A change with the same OsThreadId means the tid was recycled onto a new thread, so
            // OnCpu (which names the old thread) is closed and reopened. See EnrichCapturedThreads.
            uint64_t Stamp{ 0 };
            // Creation identity (CreationStampIdentity, source tag masked) of the thread whose CPU baseline was
            // last COMMITTED for this entry -- i.e. a sample of it was delivered in a published batch; 0 = none.
            // Set only by CommitCapturedCpuBaselines, reset when the ThreadID remaps to another OS tid. This,
            // not Stamp, is what SeenThisSessionButBaselinePruned checks, so a thread whose samples were all
            // dropped still gets its first-capture credit later.
            uint64_t CommittedIdentity{ 0 };
            // Capture selection: the _captureTick of the tick that last VISITED this ThreadID (walked, whether
            // or not its snapshot succeeded); 0 = never visited, which PlanVisits sorts first. Set post-resume by
            // StampVisitedThreads, which also creates the entry (OsThreadId 0, i.e. uncached) for a visited
            // ThreadID that has none -- a thread whose snapshot or GetThreadInfo fails is never cached, and
            // without its own stamp it would keep its never-visited priority and take a slot every tick.
            uint64_t LastVisitTick{ 0 };
        };

        // ThreadID -> OS tid from earlier ticks. Read pre-enumeration and under suspend only by key lookup (never
        // dereferencing the ThreadID); written post-resume, apart from PrepareWalkList's in-place Generation stamp
        // under suspend; pruned each tick to the enumerated set (PruneTidCache, post-resume or pre-enumeration,
        // never under suspend); released at session stop.
        std::unordered_map<ThreadID, TidCacheEntry> _tidCache;
        uint64_t _tidCacheGeneration{ 0 };

        // Per-tick scratch, reused across ticks (clear()/assign() keep capacity): the cached tid per
        // enumerated thread (0 = none / ambiguous), and a sorted copy for the ambiguous-tid check.
        std::vector<DWORD> _preTids;
        std::vector<DWORD> _tidSortScratch;
        // Per enumerated thread, copied from its cache entry: pre-enumeration skip decision (0/1).
        std::vector<uint8_t> _preSkip;
        // True when this tick's ReadCachedThreadsBeforeEnumeration completed; false = trust no cached result.
        bool _preReadsValid{ false };

        // This tick's walk list (enumerated minus idle-skipped) with its cached tids and its run states
        // (same indexing; unknown until ClassifyWalkOnCpuUnderSuspend fills them). ProfileAllThreads reads them
        // under suspend -- by index into pre-built vectors only. _useWalkList false = walk _threadList (only
        // after a contained PrepareWalkList failure).
        std::vector<ThreadID> _walkList;
        std::vector<DWORD> _walkTids;
        std::vector<uint8_t> _walkRunStates;
        bool _useWalkList{ false };

        // Capture selection. Parallel to _walkList: each entry's LastVisitTick (0 = never visited), copied
        // from the tid cache by PrepareWalkList; under suspend ProfileAllThreads overwrites a visited entry's value
        // with VisitedThisTick(), which the post-resume stamp (StampVisitedThreads) reads back. _walkVisitScratch
        // is PlanVisits' nth_element buffer and _visitPlan its result. Reserved in ReserveWalkBuffers, checked in
        // WalkBuffersHold, released at Stop.
        std::vector<uint64_t> _walkLastVisit;
        std::vector<uint64_t> _walkVisitScratch;
        VisitPlan _visitPlan{ 0, 0 };
        // The full-walk fallback's positional window as actually walked (start index into _threadList and the
        // number of threads visited), so the post-resume stamp covers fallback ticks too.
        size_t _fallbackVisitStart{ 0 };
        size_t _fallbackVisitCount{ 0 };

        // OS tids skipped as idle this tick (their baselines are touched post-resume) and their count, shipped
        // as BatchStats idleSkippedThreads.
        std::vector<DWORD> _idleSkippedTids;
        uint32_t _lastTickIdleSkippedCount{ 0 };

        // Once-per-episode latch for a contained PrepareWalkList failure.
        bool _loggedWalkListFailure{ false };

        // Set under suspend by PrepareWalkList (which must not log) and logged + cleared outside it by
        // ReportWalkListDiagnostics: a contained exception, and the thread count of a tick whose enumeration
        // outgrew the reserved walk-list buffers (0 = none).
        bool _walkListFailed{ false };
        size_t _walkBuffersShortCount{ 0 };

        // ---- On-CPU run state (see OnCpuCounterReader.h). Sampler thread only. ----
        // Per enumerated thread (PrepareWalkList step 1): a non-owning copy of its cache entry's counter handle
        // and its baseline. Then, parallel to _walkList: the handles and baselines read under suspend by index.
        std::vector<OnCpuCounterHandle> _preOnCpu;
        std::vector<int64_t> _preOnCpuBaselines;
        std::vector<OnCpuCounterHandle> _walkOnCpu;
        std::vector<int64_t> _walkOnCpuBaselines;
        // Handles of exited threads detected pre-enumeration, closed post-resume (see DeferOnCpuCounterClose).
        std::vector<OnCpuCounterHandle> _pendingOnCpuCloses;

        // Test seams (empty in production); see SetCpuSampleReaderForTesting / SetOnCpuCounterForTesting.
        std::function<ThreadCpuSample(DWORD)> _cpuSampleReaderForTesting;
        std::function<int64_t(DWORD, int)> _onCpuCounterForTesting;
        std::function<OnCpuCounterHandle(DWORD)> _onCpuCounterOpenForTesting;

        // Test seams for the delivery path: cap how many samples EncodeAndPublish emits (the rest take the
        // encode-buffer truncation path) and force its publish to fail (the both-buffers-full drop path).
        // Unlimited / false in production. See SetEncodeSampleLimitForTesting / SetFailPublishForTesting.
        size_t _encodeSampleLimitForTesting{ (std::numeric_limits<size_t>::max)() };
        bool _failPublishForTesting{ false };

        // Test seams for the first-capture reference: override "now" (ReadNowReference) so FirstCaptureDelta
        // is deterministic without a real clock, and (via SetSessionStartReferenceForTesting) seed the reference
        // directly for the CaptureOnceForTesting path, which does not run StartLocked. Both in the platform's
        // creation-stamp units. See SetNowReferenceForTesting / SetSessionStartReferenceForTesting.
        bool _nowReferenceForTestingSet{ false };
        uint64_t _nowReferenceForTesting{ 0 };

        // Source of synthetic OS thread ids handed out by NextSyntheticThreadId() when GetThreadInfo fails
        // (see ProfileAllThreads). Starts at the top of the DWORD range and counts down: real OS thread ids
        // (Windows tids, Linux pids/tids) stay far below this range in practice, and each call returns a
        // fresh value, so two failures -- in the same tick or different ones -- never collide with each
        // other or with a real id. Touched only by the sampler thread, under suspend.
        DWORD _nextSyntheticThreadId{ 0xFFFFFFFFu };

        // See _nextSyntheticThreadId. Never returns 0 (reserved for "not yet resolved" / unused slots)
        // or wraps back into real-id territory within any realistic process lifetime.
        DWORD NextSyntheticThreadId() noexcept
        {
            return _nextSyntheticThreadId--;
        }

        // Scratch buffer the encoder writes into each tick before the bytes are swapped into a filled
        // double-buffer slot. Reused across ticks; only touched by the sampling thread (after resume),
        // so it needs no lock of its own.
        std::vector<uint8_t> _encodeScratch;

        // Hard ceiling on a single encoded batch (fixed max buffer size). A batch that would exceed this
        // is truncated + stat-counted rather than growing without bound.
        static constexpr size_t MaxBufferBytes = 4 * 1024 * 1024;

        // Fixed size of the trailer EncodeAndPublish always writes after the per-sample loop: one
        // BatchStats opcode (1 + int64 + int32 x8 = 41 bytes, the eight int32s being threadCount, frameCount,
        // skipped, the v4 deferredThreadCount + actualSamplePeriodMs, the v5 truncatedThreadCount +
        // droppedTickCount, and the v8 idleSkippedThreads) + one EndBatch opcode (1 byte). Reserved in the
        // per-sample WillFit check so a maxed-out batch can't overshoot MaxBufferBytes.
        static constexpr size_t TrailerBytes = 42;

        // Two-slot FIFO double-buffer (mirror OTel cpu_buffer_a/b): after resume the producer publishes
        // this tick's batch into a free slot; the managed reader drains the OLDEST filled slot. When both
        // slots are filled the producer applies back-pressure by SKIPPING the tick before it suspends
        // anything (never blocks the app). Owns its own lock -- see SampleBufferQueue.h.
        SampleBufferQueue _sampleBuffers;

        // Truncated-byte total already reported by ReadThreadSamples, so each truncating drain logs once.
        // Only ever touched on the managed reader's thread, inside ReadThreadSamples.
        uint64_t _reportedTruncatedBytes{ 0 };

        // Whole ticks discarded under back-pressure (HasFreeSlot gate in CaptureAllThreads, or a failed
        // TryPublish in EncodeAndPublish) since the last successfully published batch. Shipped in that
        // next batch's v5 BatchStats (droppedTickCount) and then reset, so the managed side surfaces the
        // loss as a supportability metric even though these ticks produce no batch of their own. Only ever
        // touched on the sampling thread (both drop sites and EncodeAndPublish run there), so no atomic.
        uint32_t _droppedTicksPendingReport{ 0 };

        // Edge-trigger latch: set when the mid-batch encode-buffer overflow first warns, cleared when a tick
        // encodes with nothing truncated, so a sustained overflow episode warns once (not every interval)
        // while the per-tick truncatedThreadCount still flows out in BatchStats. Sampling-thread only.
        bool _loggedMidBatchTruncationWarning{ false };

        // Edge-trigger latch for the back-pressure drop paths (HasFreeSlot gate + failed TryPublish): set on
        // the first drop of an episode, cleared when a batch publishes successfully. Sampling-thread only.
        bool _loggedBackpressureDropWarning{ false };
    };

    // Pre-C++17, a static constexpr member that is ODR-used (bound to a reference, as it is at
    // MinIntervalMs's only use site: std::max<uint32_t>(intervalMs, MinIntervalMs) takes its arguments by
    // const&) needs a namespace-scope definition in addition to the in-class declaration, or the symbol is
    // left undefined at link time. MSVC does not enforce this and links fine without it; the Linux build
    // (Clang, -std=c++11/14) does not, and fails to link/load.
    constexpr uint32_t ContinuousProfiler::MinIntervalMs;
}}}
