/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#pragma once

#include <cstdint>
#include <limits>

#ifdef PAL_STDCPP_COMPAT
#include <cor.h>
#include <time.h>
#else
#include <Windows.h>
#endif

// Continuous Profiling per-sample run state (wire v8 runState byte), the only run-state source: a thread is
// running at the pause when its own CPU counter advanced between a baseline read taken before EnumThreads and
// a second read taken right after SuspendRuntime returns; waiting when it did not; unknown when either read
// failed. There is no machine-wide scheduler query.
//
//   Windows: QueryThreadCycleTime on a thread handle opened (OpenThread(THREAD_QUERY_LIMITED_INFORMATION))
//            post-resume and kept in the CP tid cache across ticks. The value is CPU CYCLES and is never
//            converted to time: only "advanced or not" is used, so core frequency does not matter.
//   Linux:   clock_gettime on the thread's scheduler CPU clock (the clock id is built from the tid, exactly as
//            glibc's pthread_getcpuclockid does). The value is nanoseconds. Nothing to open or close.
//
// SUSPEND SAFETY: ReadOnCpuCounter is the ONLY function here that may run inside the suspend window. It is
// one syscall (NtQueryInformationThread behind QueryThreadCycleTime, or clock_gettime) into a stack
// variable: no heap allocation, no stdio, no logging, no user-mode lock. OpenOnCpuCounter / CloseOnCpuCounter
// are post-resume only.
//
// Dead threads: on Windows the open handle keeps the thread object alive, so a thread that
// exited after the baseline still reads (its final, unchanged count -> waiting). On Linux a thread that no
// longer exists, or a tid outside this thread group, makes clock_gettime fail (EINVAL / ESRCH) -> -1 ->
// unknown. Neither path can fault.
namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    // Wire-v8 runState byte values (managed BufferParser: 1 = running, 2 = waiting, anything else = unknown).
    // Namespace-scope constexpr (internal linkage), so a use that binds a reference needs no out-of-line
    // definition on the pre-C++17 Linux Clang build.
    constexpr uint8_t RunStateUnknown = 0;
    constexpr uint8_t RunStateRunning = 1;
    constexpr uint8_t RunStateWaiting = 2;

    // A per-thread CPU-counter source. Windows: the thread HANDLE (nullptr = none). Linux: the OS tid
    // (0 = none -- clock id 0 would name the CALLING thread's clock, so 0 must never be read).
    struct OnCpuCounterHandle
    {
#ifdef PAL_STDCPP_COMPAT
        DWORD Tid{ 0 };

        OnCpuCounterHandle() = default;
        explicit OnCpuCounterHandle(DWORD tid) noexcept
            : Tid(tid)
        {
        }

        bool Valid() const noexcept
        {
            return Tid != 0;
        }
#else
        HANDLE Handle{ nullptr };

        OnCpuCounterHandle() = default;
        explicit OnCpuCounterHandle(HANDLE handle) noexcept
            : Handle(handle)
        {
        }

        bool Valid() const noexcept
        {
            return Handle != nullptr;
        }
#endif
    };

    // The Linux thread CPU-clock id for `tid`: ((~(clockid_t)tid) << 3) | 6 -- CPUCLOCK_PERTHREAD_MASK (4) |
    // CPUCLOCK_SCHED (2), glibc's MAKE_THREAD_CPUCLOCK(tid, CPUCLOCK_SCHED). Computed in unsigned 32-bit
    // arithmetic (bit-identical to the signed expression on every two's-complement target) because
    // left-shifting the negative ~tid is undefined behaviour before C++20. Platform-neutral and pure so the
    // encoding is unit tested on Windows too.
    inline int32_t ThreadCpuClockIdBits(uint32_t tid) noexcept
    {
        const uint32_t bits = (~tid << 3) | 6u;
        return static_cast<int32_t>(bits);
    }

    // Wire run state from two counter reads of the same thread: 0 (unknown) if either read failed (< 0),
    // 1 (running) if the counter advanced, 2 (waiting) otherwise. Pure.
    inline uint8_t ClassifyOnCpu(int64_t baseline, int64_t now) noexcept
    {
        if (baseline < 0 || now < 0)
        {
            return RunStateUnknown;
        }
        if (now > baseline)
        {
            return RunStateRunning;
        }
        return RunStateWaiting;
    }

    // Open the counter source for an OS thread of this process. POST-RESUME ONLY (OpenThread is a handle-table
    // allocation). A failed open (thread gone, tid 0) returns an invalid handle -> the thread reads unknown.
    inline OnCpuCounterHandle OpenOnCpuCounter(DWORD osThreadId) noexcept
    {
        if (osThreadId == 0)
        {
            return OnCpuCounterHandle{};
        }
#ifdef PAL_STDCPP_COMPAT
        return OnCpuCounterHandle(osThreadId);
#else
        return OnCpuCounterHandle(::OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, osThreadId));
#endif
    }

    // Release the counter source and reset it to invalid. Idempotent. POST-RESUME ONLY.
    inline void CloseOnCpuCounter(OnCpuCounterHandle& handle) noexcept
    {
#ifndef PAL_STDCPP_COMPAT
        if (handle.Handle != nullptr)
        {
            ::CloseHandle(handle.Handle);
        }
#endif
        handle = OnCpuCounterHandle{};
    }

    // Read the thread's CPU counter: Windows cycles, Linux nanoseconds (never converted). -1 on any failure or
    // an invalid handle. SUSPEND-SAFE (see the file comment).
    inline int64_t ReadOnCpuCounter(const OnCpuCounterHandle& handle) noexcept
    {
        if (!handle.Valid())
        {
            return -1;
        }
#ifdef PAL_STDCPP_COMPAT
        struct timespec ts;
        if (::clock_gettime(static_cast<clockid_t>(ThreadCpuClockIdBits(static_cast<uint32_t>(handle.Tid))), &ts) != 0)
        {
            return -1;
        }
        return static_cast<int64_t>(ts.tv_sec) * 1000000000LL + static_cast<int64_t>(ts.tv_nsec);
#else
        ULONG64 cycles = 0;
        if (!::QueryThreadCycleTime(handle.Handle, &cycles))
        {
            return -1;
        }
        if (cycles > static_cast<ULONG64>((std::numeric_limits<int64_t>::max)()))
        {
            return -1;
        }
        return static_cast<int64_t>(cycles);
#endif
    }
}}}
