/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#include "stdafx.h"
#include "CppUnitTest.h"

#include <cstdint>

// The STDLOG/logging globals ContinuousProfiler.h pulls in via Logger.h are defined in exactly ONE TU
// per test binary (ContinuousProfilerLifecycleTest.cpp owns LOGGER_DEFINE_STDLOG). This TU only
// references them, so it must NOT define the macro again.
#include "../ContinuousProfiler/ContinuousProfiler.h"

using namespace Microsoft::VisualStudio::CppUnitTestFramework;

namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    // Tests for the per-sample CPU-time delta (ContinuousProfiler::ComputeCpuDeltaNanos), which compares
    // this tick's cumulative CPU reading for an OS thread id against the previous reading for that tid.
    //
    // The hazard being guarded: the baseline map is keyed by OS thread id, and the OS recycles a tid
    // shortly after its thread exits, so a delta on CPU totals alone silently subtracts two different
    // threads' totals. Each reading therefore carries the thread's creation stamp, and a stamp mismatch
    // means "unknown" (-1) rather than a bogus (possibly huge) delta. Pure arithmetic -- no live CLR.
    TEST_CLASS(CpuDeltaTest)
    {
    private:
        static ContinuousProfiler::ThreadCpuSample Sample(int64_t cpuNanos, uint64_t startStamp)
        {
            ContinuousProfiler::ThreadCpuSample sample;
            sample.CpuNanos = cpuNanos;
            sample.StartStamp = startStamp;
            return sample;
        }

    public:

        // The normal case: same thread, delta is the CPU consumed since the previous reading.
        TEST_METHOD(delta_is_difference_when_same_thread)
        {
            Assert::AreEqual(static_cast<int64_t>(2500000),
                ContinuousProfiler::ComputeCpuDeltaNanos(Sample(1000000, 42), Sample(3500000, 42)));
        }

        // Same thread, no CPU consumed between readings -> 0 (parked/blocked).
        TEST_METHOD(delta_is_zero_when_cpu_unchanged)
        {
            Assert::AreEqual(static_cast<int64_t>(0),
                ContinuousProfiler::ComputeCpuDeltaNanos(Sample(1000000, 42), Sample(1000000, 42)));
        }

        // A NEW thread on a recycled tid must not inherit the dead thread's
        // cumulative CPU as its baseline. A different creation stamp means unknown (-1), never a delta.
        TEST_METHOD(delta_is_minus_one_when_stamp_differs)
        {
            Assert::AreEqual(static_cast<int64_t>(-1),
                ContinuousProfiler::ComputeCpuDeltaNanos(Sample(1000000, 42), Sample(3500000, 43)));

            // New thread's total below the dead thread's -> still unknown, not 0 and not negative.
            Assert::AreEqual(static_cast<int64_t>(-1),
                ContinuousProfiler::ComputeCpuDeltaNanos(Sample(3500000, 42), Sample(1000000, 43)));
        }

        // An unreadable reading (thread gone, or the OS call failed) on either side -> unknown.
        TEST_METHOD(delta_is_minus_one_when_either_unavailable)
        {
            Assert::AreEqual(static_cast<int64_t>(-1),
                ContinuousProfiler::ComputeCpuDeltaNanos(Sample(1000000, 42), Sample(-1, 42)));
            Assert::AreEqual(static_cast<int64_t>(-1),
                ContinuousProfiler::ComputeCpuDeltaNanos(Sample(-1, 42), Sample(3500000, 42)));
            Assert::AreEqual(static_cast<int64_t>(-1),
                ContinuousProfiler::ComputeCpuDeltaNanos(Sample(-1, 42), Sample(-1, 42)));
        }

        // A same-thread counter that reads lower than before (clock-tick rounding on the Linux stat
        // fallback, or an OS accounting quirk) clamps to 0 rather than emitting a negative delta.
        TEST_METHOD(delta_is_zero_when_counter_went_backwards)
        {
            Assert::AreEqual(static_cast<int64_t>(0),
                ContinuousProfiler::ComputeCpuDeltaNanos(Sample(3500000, 42), Sample(1000000, 42)));
        }

        // A default-constructed reading is the "no data" state: unavailable CPU and no stamp.
        TEST_METHOD(default_sample_is_unavailable)
        {
            ContinuousProfiler::ThreadCpuSample sample;
            Assert::AreEqual(static_cast<int64_t>(-1), sample.CpuNanos);
            Assert::AreEqual(static_cast<uint64_t>(0), sample.StartStamp);
        }
    };
}}}
