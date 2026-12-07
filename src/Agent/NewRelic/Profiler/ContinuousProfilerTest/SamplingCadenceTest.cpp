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
    // Tests for the sampler's inter-tick wait arithmetic (ContinuousProfiler::NextWaitMs), which subtracts
    // the previous capture's wall-clock cost from the configured interval.
    //
    // What this protects: the managed side attributes exactly `period` nanoseconds of time to every sample,
    // with period = the configured interval, so the real tick-to-tick period has to BE that interval.
    // Waiting the full interval after each capture instead makes it interval + capture cost and silently
    // under-reports every profile's totals. Pure arithmetic -- no worker thread or live CLR needed.
    TEST_CLASS(SamplingCadenceTest)
    {
    public:

        // No preceding capture (first tick of a session, or one that threw): wait the whole interval.
        TEST_METHOD(no_previous_capture_waits_the_full_interval)
        {
            Assert::AreEqual(1000u, ContinuousProfiler::NextWaitMs(1000, 0));
        }

        // The case this exists for: a 150ms capture on a 1s interval waits 850ms, so capture start to
        // capture start stays at the configured 1000ms.
        TEST_METHOD(capture_cost_is_subtracted_from_the_interval)
        {
            Assert::AreEqual(850u, ContinuousProfiler::NextWaitMs(1000, 150));
        }

        // Half the interval is the most that can be compensated away -- see NextWaitMs's floor.
        TEST_METHOD(compensation_stops_at_half_the_interval)
        {
            Assert::AreEqual(500u, ContinuousProfiler::NextWaitMs(1000, 500));
            Assert::AreEqual(500u, ContinuousProfiler::NextWaitMs(1000, 900));
        }

        // A capture that overran its interval (or grossly overran it) still leaves the app half the
        // interval of idle time rather than being suspended back-to-back.
        TEST_METHOD(overrunning_capture_never_drives_the_wait_to_zero)
        {
            Assert::AreEqual(500u, ContinuousProfiler::NextWaitMs(1000, 1000));
            Assert::AreEqual(500u, ContinuousProfiler::NextWaitMs(1000, 60000));
            Assert::AreEqual(30000u, ContinuousProfiler::NextWaitMs(60000, 90000));
        }

        // Defensive: a nonsensical negative cost is treated as "no measurement", not as extra wait time.
        TEST_METHOD(negative_capture_cost_is_ignored)
        {
            Assert::AreEqual(1000u, ContinuousProfiler::NextWaitMs(1000, -250));
        }

        // Interval floors (MinIntervalMs, and the managed clamp's own bounds) compensate the same way.
        TEST_METHOD(short_and_long_intervals_compensate_the_same_way)
        {
            Assert::AreEqual(60u, ContinuousProfiler::NextWaitMs(100, 40));
            Assert::AreEqual(50u, ContinuousProfiler::NextWaitMs(100, 80));
            Assert::AreEqual(59850u, ContinuousProfiler::NextWaitMs(60000, 150));
        }

        // ---- Tick jitter: mean-preserving, fixed at DefaultTickJitterPct (20%). ----

        // The pure jitter helper at 0% is the exact cadence: identical to NextWaitMs for every input, and the
        // PRNG state is never advanced. (Production always passes DefaultTickJitterPct; 0 pins the clamp floor.)
        TEST_METHOD(tick_jitter_zero_is_the_exact_cadence)
        {
            const uint32_t intervals[] = { 100, 250, 1000, 60000 };
            const int64_t costs[] = { -250, 0, 40, 150, 500, 90000 };
            uint64_t rng = 12345;
            for (const uint32_t interval : intervals)
            {
                for (const int64_t cost : costs)
                {
                    Assert::AreEqual(ContinuousProfiler::NextWaitMs(interval, cost), ContinuousProfiler::NextWaitMs(interval, cost, 0, rng));
                    Assert::AreEqual(ContinuousProfiler::NextWaitMs(interval, cost), ContinuousProfiler::NextWaitMs(interval, cost, -7, rng),
                        L"negative jitter clamps to 0");
                }
            }
            Assert::AreEqual(uint64_t{ 12345 }, rng, L"jitter 0 never advances the PRNG");
        }

        // The production jitter is fixed at 20%: every wait lies within +/-20% of the compensated base, and
        // the mean over 10,000 draws is within 2% of the base (mean-preserving). Draws also actually vary (it
        // is not a constant offset). Driven with DefaultTickJitterPct -- the constant the sampling worker uses.
        TEST_METHOD(tick_jitter_fixed_20_pct_mean_preserving)
        {
            Assert::AreEqual(20, static_cast<int>(ContinuousProfiler::DefaultTickJitterPct), L"production jitter is 20%");
            Assert::AreEqual(20, static_cast<int>(ContinuousProfiler::ClampTickJitterPct(ContinuousProfiler::DefaultTickJitterPct)),
                L"the default is inside the clamp");
            struct Case { uint32_t Interval; int64_t Cost; };
            const Case cases[] = { { 250, 0 }, { 1000, 0 }, { 1000, 150 }, { 100, 40 } };
            for (const Case& c : cases)
            {
                const uint32_t base = ContinuousProfiler::NextWaitMs(c.Interval, c.Cost);
                const double lo = base * 0.8;
                const double hi = base * 1.2;
                uint64_t rng = 0xC0FFEEull + c.Interval;
                double sum = 0;
                uint32_t minSeen = UINT32_MAX;
                uint32_t maxSeen = 0;
                const int draws = 10000;
                for (int i = 0; i < draws; ++i)
                {
                    const uint32_t w = ContinuousProfiler::NextWaitMs(c.Interval, c.Cost, ContinuousProfiler::DefaultTickJitterPct, rng);
                    Assert::IsTrue(w >= lo - 0.5 && w <= hi + 0.5, L"wait within +/-20% of base (rounded to whole ms)");
                    sum += w;
                    minSeen = w < minSeen ? w : minSeen;
                    maxSeen = w > maxSeen ? w : maxSeen;
                }
                const double mean = sum / draws;
                Assert::IsTrue(mean >= base * 0.98 && mean <= base * 1.02, L"mean within 2% of base");
                Assert::IsTrue(maxSeen - minSeen > base / 4, L"draws spread across the band");
            }
        }

        // Out-of-range requests clamp to 0..50.
        TEST_METHOD(tick_jitter_clamps_to_fifty_percent)
        {
            Assert::AreEqual(0, static_cast<int>(ContinuousProfiler::ClampTickJitterPct(-1)));
            Assert::AreEqual(0, static_cast<int>(ContinuousProfiler::ClampTickJitterPct(0)));
            Assert::AreEqual(20, static_cast<int>(ContinuousProfiler::ClampTickJitterPct(20)));
            Assert::AreEqual(50, static_cast<int>(ContinuousProfiler::ClampTickJitterPct(50)));
            Assert::AreEqual(50, static_cast<int>(ContinuousProfiler::ClampTickJitterPct(80)));

            uint64_t rng = 99;
            for (int i = 0; i < 10000; ++i)
            {
                const uint32_t w = ContinuousProfiler::JitterWaitMs(1000, 90, rng);
                Assert::IsTrue(w >= 500 && w <= 1500, L"90% behaves as 50%");
            }
            for (int i = 0; i < 1000; ++i)
            {
                Assert::IsTrue(ContinuousProfiler::JitterWaitMs(1, 50, rng) >= 1u, L"never below 1 ms");
            }
        }
    };
}}}
