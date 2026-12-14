/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#include "stdafx.h"
#include "CppUnitTest.h"

#include <cstdint>
#include <cstring>
#include <limits>
#include <string>

// Pure parsing helpers for the Linux /proc per-thread CPU reading. No logger globals and no live CLR needed --
// the whole point of lifting them out of ReadThreadCpuSample is to pin the byte-for-byte parsing on Windows.
#include "../ContinuousProfiler/ProcCpuSampleParser.h"

using namespace Microsoft::VisualStudio::CppUnitTestFramework;

namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    // A realistic /proc/self/task/<tid>/stat line. After the LAST ')' the whitespace tokens are, in order:
    // state(3) then ten more to complete the 11-field skip (fields 3..13), then utime(14), stime(15), six
    // fields (16..21), then starttime(22). This line therefore yields utime=11, stime=12, starttime=19.
    static const char* const kFullStatLine =
        "4242 (comm) S 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20";

    TEST_CLASS(ProcCpuSampleParserTest)
    {
    public:
        // ---- ParseSchedstatCpuNanos ----

        TEST_METHOD(schedstat_normal_first_field_is_cpu_nanos)
        {
            const char* line = "123456789 0 0\n";
            Assert::AreEqual(int64_t{ 123456789 }, ParseSchedstatCpuNanos(line, std::strlen(line)));
        }

        TEST_METHOD(schedstat_single_value_no_trailing_fields)
        {
            const char* line = "42";
            Assert::AreEqual(int64_t{ 42 }, ParseSchedstatCpuNanos(line, std::strlen(line)));
        }

        TEST_METHOD(schedstat_empty_is_unknown)
        {
            Assert::AreEqual(int64_t{ -1 }, ParseSchedstatCpuNanos("", 0));
            Assert::AreEqual(int64_t{ -1 }, ParseSchedstatCpuNanos(nullptr, 0));
        }

        TEST_METHOD(schedstat_garbage_is_unknown)
        {
            // Does not begin with a digit (a kernel without CONFIG_SCHED_INFO, or junk) -> unknown.
            const char* junk = "not a number";
            Assert::AreEqual(int64_t{ -1 }, ParseSchedstatCpuNanos(junk, std::strlen(junk)));
            const char* leadingSpace = " 123"; // the real file never leads with space; the digit guard rejects it
            Assert::AreEqual(int64_t{ -1 }, ParseSchedstatCpuNanos(leadingSpace, std::strlen(leadingSpace)));
        }

        TEST_METHOD(schedstat_overflow_is_unknown)
        {
            // 2^64-1 > INT64_MAX -> rejected rather than wrapping negative.
            const char* big = "18446744073709551615";
            Assert::AreEqual(int64_t{ -1 }, ParseSchedstatCpuNanos(big, std::strlen(big)));
            // INT64_MAX itself is accepted.
            const char* max = "9223372036854775807";
            Assert::AreEqual((std::numeric_limits<int64_t>::max)(), ParseSchedstatCpuNanos(max, std::strlen(max)));
        }

        // ---- ParseProcStatCpuFields ----

        TEST_METHOD(stat_normal_extracts_utime_stime_and_starttime)
        {
            const StatCpuFields f = ParseProcStatCpuFields(kFullStatLine);
            Assert::IsTrue(f.HaveCpuTicks);
            Assert::AreEqual(uint64_t{ 11 }, f.Utime);
            Assert::AreEqual(uint64_t{ 12 }, f.Stime);
            Assert::IsTrue(f.HaveStartTime);
            Assert::AreEqual(uint64_t{ 19 }, f.StartTime);
        }

        // comm (the parenthesized 2nd field) may itself contain spaces AND a ')', so fields must be counted
        // from the LAST ')' on the line, not the first.
        TEST_METHOD(stat_comm_with_spaces_and_parens)
        {
            const char* line = "4242 (my ) proc) S a b c d e f g h i j 100 200 x x x x x x 9999 rest";
            const StatCpuFields f = ParseProcStatCpuFields(line);
            Assert::IsTrue(f.HaveCpuTicks);
            Assert::AreEqual(uint64_t{ 100 }, f.Utime);
            Assert::AreEqual(uint64_t{ 200 }, f.Stime);
            Assert::IsTrue(f.HaveStartTime);
            Assert::AreEqual(uint64_t{ 9999 }, f.StartTime);
        }

        TEST_METHOD(stat_no_closing_paren_is_unusable)
        {
            const StatCpuFields f = ParseProcStatCpuFields("4242 garbage no paren 1 2 3");
            Assert::IsFalse(f.HaveCpuTicks);
            Assert::IsFalse(f.HaveStartTime);
        }

        TEST_METHOD(stat_null_is_unusable)
        {
            const StatCpuFields f = ParseProcStatCpuFields(nullptr);
            Assert::IsFalse(f.HaveCpuTicks);
            Assert::IsFalse(f.HaveStartTime);
        }

        // Line ends after utime but before stime (field 15): no usable CPU ticks at all.
        TEST_METHOD(stat_truncated_before_stime_has_no_cpu_ticks)
        {
            const char* line = "4242 (c) S 1 2 3 4 5 6 7 8 9 10 11"; // after ')': 11 tokens then utime(=11), then EOL
            const StatCpuFields f = ParseProcStatCpuFields(line);
            Assert::IsFalse(f.HaveCpuTicks, L"stime missing -> the fallback CPU time is unavailable");
            Assert::IsFalse(f.HaveStartTime);
        }

        // utime+stime present but the line ends before starttime (field 22): CPU ticks usable, starttime 0.
        TEST_METHOD(stat_truncated_before_starttime_keeps_cpu_ticks)
        {
            const char* line = "4242 (c) S 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15"; // through field 18, no field 22
            const StatCpuFields f = ParseProcStatCpuFields(line);
            Assert::IsTrue(f.HaveCpuTicks);
            Assert::AreEqual(uint64_t{ 11 }, f.Utime);
            Assert::AreEqual(uint64_t{ 12 }, f.Stime);
            Assert::IsFalse(f.HaveStartTime, L"ended before field 22");
            Assert::AreEqual(uint64_t{ 0 }, f.StartTime);
        }

        // ---- CpuTicksToNanos ----

        TEST_METHOD(cpu_ticks_to_nanos_whole_seconds)
        {
            // 300 ticks at 100 Hz = 3 s = 3e9 ns, with no remainder.
            Assert::AreEqual(int64_t{ 3000000000 }, CpuTicksToNanos(300, 100));
        }

        TEST_METHOD(cpu_ticks_to_nanos_sub_second_remainder)
        {
            // 250 ticks at 100 Hz = 2.5 s; the remainder term keeps the half-second.
            Assert::AreEqual(int64_t{ 2500000000 }, CpuTicksToNanos(250, 100));
        }

        TEST_METHOD(cpu_ticks_to_nanos_common_250hz)
        {
            // 1 tick at 250 Hz = 4 ms.
            Assert::AreEqual(int64_t{ 4000000 }, CpuTicksToNanos(1, 250));
        }

        TEST_METHOD(cpu_ticks_to_nanos_no_overflow_on_large_ticks)
        {
            // A large tick count (whole-seconds-then-remainder avoids overflowing the intermediate product).
            // 1e9 ticks at 100 Hz = 1e7 s = 1e16 ns.
            Assert::AreEqual(int64_t{ 10000000000000000LL }, CpuTicksToNanos(1000000000ULL, 100));
        }

        TEST_METHOD(cpu_ticks_to_nanos_nonpositive_hz_is_unknown)
        {
            Assert::AreEqual(int64_t{ -1 }, CpuTicksToNanos(300, 0));
            Assert::AreEqual(int64_t{ -1 }, CpuTicksToNanos(300, -1));
        }

        TEST_METHOD(cpu_ticks_to_nanos_result_beyond_int64_is_unknown)
        {
            // ~9.2e18 ticks at 1 Hz is ~9.2e18 s: far beyond int64 nanoseconds. Unknown, never a wrapped value.
            Assert::AreEqual(int64_t{ -1 }, CpuTicksToNanos((1ULL << 63) - 1, 1));
            Assert::AreEqual(int64_t{ -1 }, CpuTicksToNanos((std::numeric_limits<uint64_t>::max)(), 100));
            // The largest whole-second count that still fits converts exactly.
            const uint64_t maxSeconds = (static_cast<uint64_t>((std::numeric_limits<int64_t>::max)()) - 1000000000ULL) / 1000000000ULL;
            Assert::AreEqual(static_cast<int64_t>(maxSeconds * 1000000000ULL), CpuTicksToNanos(maxSeconds, 1));
        }

        // ---- FirstCaptureCpuDeltaNanos / BootTimeFirstCaptureCpuDeltaNanos (Linux first-capture decision) ----
        // Units: creation stamp in clock ticks since boot, session start and "now" in CLOCK_BOOTTIME ns.

        TEST_METHOD(boot_time_thread_created_after_session_start_ships_cumulative)
        {
            // 200 ticks at 100 Hz = 2 s after boot; the session started at 1 s; elapsed is large.
            Assert::AreEqual(int64_t{ 5000 }, BootTimeFirstCaptureCpuDeltaNanos(200, 100, 1000000000ULL, 1000000000000ULL, 5000));
        }

        TEST_METHOD(boot_time_thread_created_before_session_start_is_unknown)
        {
            // 50 ticks at 100 Hz = 0.5 s, before the 1 s session start.
            Assert::AreEqual(int64_t{ -1 }, BootTimeFirstCaptureCpuDeltaNanos(50, 100, 1000000000ULL, 1000000000000ULL, 5000));
        }

        TEST_METHOD(boot_time_thread_created_exactly_at_session_start_counts_as_after)
        {
            // 100 ticks at 100 Hz = exactly 1 s == the session start.
            Assert::AreEqual(int64_t{ 5000 }, BootTimeFirstCaptureCpuDeltaNanos(100, 100, 1000000000ULL, 1000000000000ULL, 5000));
            // Same instant at another HZ: 250 ticks at 250 Hz.
            Assert::AreEqual(int64_t{ 5000 }, BootTimeFirstCaptureCpuDeltaNanos(250, 250, 1000000000ULL, 1000000000000ULL, 5000));
            // One tick earlier is before.
            Assert::AreEqual(int64_t{ -1 }, BootTimeFirstCaptureCpuDeltaNanos(249, 250, 1000000000ULL, 1000000000000ULL, 5000));
        }

        TEST_METHOD(boot_time_cumulative_is_clamped_to_session_elapsed)
        {
            const uint64_t start = 1000000000ULL;
            Assert::AreEqual(int64_t{ 3000 }, BootTimeFirstCaptureCpuDeltaNanos(200, 100, start, start + 3000, 5000),
                L"cannot have burned more CPU than the session has existed");
            Assert::AreEqual(int64_t{ 3000 }, BootTimeFirstCaptureCpuDeltaNanos(200, 100, start, start + 3000, 3000), L"equal is kept");
            Assert::AreEqual(int64_t{ 0 }, BootTimeFirstCaptureCpuDeltaNanos(200, 100, start, start, 5000), L"no elapsed time -> 0");
            Assert::AreEqual(int64_t{ 0 }, BootTimeFirstCaptureCpuDeltaNanos(200, 100, start, start - 1, 5000), L"now behind the start -> 0");
        }

        TEST_METHOD(boot_time_zero_or_invalid_clock_ticks_is_unknown)
        {
            Assert::AreEqual(int64_t{ -1 }, BootTimeFirstCaptureCpuDeltaNanos(200, 0, 1000000000ULL, 1000000000000ULL, 5000));
            Assert::AreEqual(int64_t{ -1 }, BootTimeFirstCaptureCpuDeltaNanos(200, -1, 1000000000ULL, 1000000000000ULL, 5000));
        }

        TEST_METHOD(boot_time_missing_inputs_are_unknown)
        {
            Assert::AreEqual(int64_t{ -1 }, BootTimeFirstCaptureCpuDeltaNanos(200, 100, 0, 1000000000000ULL, 5000), L"no session reference");
            Assert::AreEqual(int64_t{ -1 }, BootTimeFirstCaptureCpuDeltaNanos(0, 100, 1000000000ULL, 1000000000000ULL, 5000), L"no creation stamp");
            Assert::AreEqual(int64_t{ -1 }, BootTimeFirstCaptureCpuDeltaNanos(200, 100, 1000000000ULL, 1000000000000ULL, -1), L"failed CPU read");
        }

        TEST_METHOD(boot_time_overflow_is_guarded)
        {
            // A creation stamp too large to convert to ns is unknown rather than a wrapped (bogus) comparison.
            Assert::AreEqual(int64_t{ -1 }, BootTimeFirstCaptureCpuDeltaNanos((1ULL << 63) - 1, 1, 1000000000ULL, 1000000000000ULL, 5000));
            // An elapsed time beyond int64 saturates: the result stays the (non-negative) cumulative reading.
            const int64_t cumulative = (std::numeric_limits<int64_t>::max)();
            Assert::AreEqual(cumulative, BootTimeFirstCaptureCpuDeltaNanos(200, 100, 1, (std::numeric_limits<uint64_t>::max)(), cumulative));
            Assert::AreEqual(int64_t{ 5000 }, BootTimeFirstCaptureCpuDeltaNanos(200, 100, 1, (std::numeric_limits<uint64_t>::max)(), 5000));
        }

        TEST_METHOD(first_capture_clamp_shared_helper)
        {
            Assert::AreEqual(int64_t{ 5000 }, FirstCaptureCpuDeltaNanos(5000, true, 1000000));
            Assert::AreEqual(int64_t{ 10000 }, FirstCaptureCpuDeltaNanos(50000, true, 10000));
            Assert::AreEqual(int64_t{ -1 }, FirstCaptureCpuDeltaNanos(5000, false, 1000000));
            Assert::AreEqual(int64_t{ -1 }, FirstCaptureCpuDeltaNanos(-1, true, 1000000));
            Assert::AreEqual(int64_t{ 5000 }, FirstCaptureCpuDeltaNanos(5000, true, -1), L"unknown elapsed skips the clamp");
        }

        // ---- Source tagging (schedstat vs stat-fallback) ----

        TEST_METHOD(stat_fallback_stamp_sets_the_top_bit)
        {
            Assert::IsTrue(StatFallbackStampBit == (1ULL << 63));
            const uint64_t tagged = TagStatFallbackStamp(9999);
            Assert::IsTrue((tagged & StatFallbackStampBit) != 0, L"fallback readings carry the source bit");
            Assert::AreEqual(uint64_t{ 9999 }, tagged & ~StatFallbackStampBit, L"the starttime survives under the tag");
        }

        // A schedstat-sourced stamp (the normal path) is the bare starttime: the top bit is clear, so a delta
        // is never computed between it and a stat-fallback stamp of the same thread.
        TEST_METHOD(schedstat_and_fallback_stamps_never_collide)
        {
            const uint64_t schedstatStamp = 9999;              // ReadThreadCpuSample stores starttime untagged
            const uint64_t fallbackStamp = TagStatFallbackStamp(9999);
            Assert::IsTrue(schedstatStamp != fallbackStamp, L"same starttime, different source -> different stamp");
        }
    };
}}}
