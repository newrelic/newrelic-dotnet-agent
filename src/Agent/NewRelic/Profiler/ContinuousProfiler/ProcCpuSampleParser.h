/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#pragma once

#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <limits>

// Pure text parsing for the Linux per-thread CPU reading (ReadThreadCpuSample's PAL_STDCPP_COMPAT path), plus
// the pure first-capture CPU decision built on that reading (FirstCaptureCpuDeltaNanos and its Linux
// boot-time variant). These functions do NO I/O: ReadThreadCpuSample reads /proc/self/task/<tid>/schedstat and
// /stat into buffers and hands the (NUL-terminated) contents here, so the byte-for-byte parsing can be unit
// tested on Windows --
// the pattern OnCpuCounterReader.h uses for its platform-neutral pure helpers. Nothing here is guarded by
// PAL_STDCPP_COMPAT; it compiles and is exercised on every platform.
//
// All inputs are NUL-terminated C strings (the callers always NUL-terminate the file buffer): the field walking
// uses std::strrchr / std::strtoull, which stop at the NUL, so no separate length is consulted past the empty
// check. Written against C++11 (no std::string_view, which the Linux glibc Clang build lacks before C++17).
namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    // The top bit of a ThreadCpuSample::StartStamp, set only on a reading that came from the /stat utime+stime
    // FALLBACK (never from schedstat). starttime (ticks since boot) never reaches bit 63, so the tag is lossless;
    // ComputeCpuDeltaNanos treats a stamp whose tag differs between two ticks as unknown, so a schedstat delta and
    // a stat-fallback delta of the same thread are never mixed (their clocks differ in resolution).
    constexpr uint64_t StatFallbackStampBit = 1ULL << 63;

    // Tag a stat-fallback starttime with the source bit (see StatFallbackStampBit). Pure.
    inline uint64_t TagStatFallbackStamp(uint64_t startTime) noexcept
    {
        return startTime | StatFallbackStampBit;
    }

    // First whitespace-delimited field of /proc/self/task/<tid>/schedstat: the thread's on-CPU time in
    // nanoseconds (scheduler-accounted). Returns -1 when the content is null/empty, does not begin with a digit
    // (garbage / a kernel built without CONFIG_SCHED_INFO can leave it unreadable), or the value overflows
    // int64. Pure, no I/O.
    inline int64_t ParseSchedstatCpuNanos(const char* content, size_t length) noexcept
    {
        if (content == nullptr || length == 0)
        {
            return -1;
        }
        if (content[0] < '0' || content[0] > '9')
        {
            return -1;
        }
        char* end = nullptr;
        const unsigned long long ns = std::strtoull(content, &end, 10);
        if (end == content || ns > static_cast<unsigned long long>((std::numeric_limits<int64_t>::max)()))
        {
            return -1;
        }
        return static_cast<int64_t>(ns);
    }

    // The fields ReadThreadCpuSample needs out of /proc/self/task/<tid>/stat.
    struct StatCpuFields
    {
        // True once BOTH utime (field 14) and stime (field 15) were parsed. False when the line had no ')' or
        // was truncated before field 15 -- the stat-fallback CPU time is then unavailable.
        bool HaveCpuTicks{ false };
        uint64_t Utime{ 0 }; // field 14, clock ticks
        uint64_t Stime{ 0 }; // field 15, clock ticks

        // True once starttime (field 22) was parsed; false when the line ended before it (StartTime stays 0).
        bool HaveStartTime{ false };
        uint64_t StartTime{ 0 }; // field 22, ticks since boot -- the thread's creation/identity stamp
    };

    // Parse /proc/self/task/<tid>/stat. The 2nd field (comm) is parenthesized and may itself contain spaces and
    // ')', so fields are counted from the LAST ')' on the line rather than by splitting from the start. From the
    // last ')' the next whitespace token is field 3 (state); skip 11 tokens (fields 3..13) to reach field 14
    // (utime), read utime then stime (field 15), then skip 6 tokens (fields 16..21) to reach field 22
    // (starttime). Any early end leaves the corresponding Have* flag false. Mirrors ReadThreadCpuSample's former
    // inline walk byte-for-byte (same early-stop points, same strtoull). Pure, no I/O.
    inline StatCpuFields ParseProcStatCpuFields(const char* content) noexcept
    {
        StatCpuFields fields;
        if (content == nullptr)
        {
            return fields;
        }

        const char* lastParen = std::strrchr(content, ')');
        if (lastParen == nullptr)
        {
            return fields;
        }

        const char* cursor = lastParen + 1;
        for (int skip = 0; skip < 11; ++skip)
        {
            while (*cursor == ' ') ++cursor;
            if (*cursor == '\0') return fields;
            while (*cursor != ' ' && *cursor != '\0') ++cursor;
        }

        while (*cursor == ' ') ++cursor;
        if (*cursor == '\0') return fields;
        char* next = nullptr;
        fields.Utime = std::strtoull(cursor, &next, 10);
        cursor = next;

        while (*cursor == ' ') ++cursor;
        if (*cursor == '\0') return fields; // truncated between utime and stime: no usable CPU ticks.
        fields.Stime = std::strtoull(cursor, &next, 10);
        cursor = next;
        fields.HaveCpuTicks = true;

        // starttime is field 22: skip the six fields between stime (15) and it (16..21).
        for (int skip = 0; skip < 6; ++skip)
        {
            while (*cursor == ' ') ++cursor;
            if (*cursor == '\0') return fields; // ended before starttime: HaveStartTime stays false, StartTime 0.
            while (*cursor != ' ' && *cursor != '\0') ++cursor;
        }
        while (*cursor == ' ') ++cursor;
        if (*cursor != '\0')
        {
            fields.StartTime = std::strtoull(cursor, &next, 10);
            fields.HaveStartTime = true;
        }
        return fields;
    }

    // CPU clock ticks -> nanoseconds without overflowing the intermediate product: whole seconds, then the
    // sub-second remainder. ticksPerSecond is sysconf(_SC_CLK_TCK); returns -1 when it is not positive (the
    // caller already guards this, so in production ticksPerSecond is always > 0), or when the result would not
    // fit in int64 (more than ~292 years of ticks: never a real reading, so unknown rather than a wrapped
    // value). Pure.
    inline int64_t CpuTicksToNanos(uint64_t ticks, long ticksPerSecond) noexcept
    {
        if (ticksPerSecond <= 0)
        {
            return -1;
        }
        const uint64_t hz = static_cast<uint64_t>(ticksPerSecond);
        const uint64_t wholeSeconds = ticks / hz;
        // The remainder term is below 1e9, so leaving 1e9 of headroom keeps the sum within int64.
        const uint64_t maxWholeSeconds = (static_cast<uint64_t>((std::numeric_limits<int64_t>::max)()) - 1000000000ULL) / 1000000000ULL;
        if (wholeSeconds > maxWholeSeconds)
        {
            return -1;
        }
        return static_cast<int64_t>(wholeSeconds * 1000000000ULL + (ticks % hz) * 1000000000ULL / hz);
    }

    // First-capture CPU delta for a thread with no baseline yet, once the caller has decided whether the thread
    // was created at or after the session-start reference. A thread created at or after it has spent ALL of
    // its cumulative CPU inside this session, so its first delta is that whole cumulative reading, CLAMPED to
    // the session's elapsed time (a thread cannot have burned more CPU than the session has existed; this
    // bounds a wall-clock step on Windows and the boot/monotonic clock-base ambiguity on Linux). A thread
    // created before the reference, or an unknown reading (cumulativeCpuNanos < 0), returns -1: the reading
    // becomes the baseline and only later deltas ship. A negative sessionElapsedNanos means "elapsed unknown"
    // and skips the clamp. Shared by both platforms' first-capture paths. Pure.
    inline int64_t FirstCaptureCpuDeltaNanos(int64_t cumulativeCpuNanos, bool createdAfterReference, int64_t sessionElapsedNanos) noexcept
    {
        if (cumulativeCpuNanos < 0 || !createdAfterReference)
        {
            return -1;
        }
        if (sessionElapsedNanos >= 0 && cumulativeCpuNanos > sessionElapsedNanos)
        {
            return sessionElapsedNanos;
        }
        return cumulativeCpuNanos;
    }

    // Linux first-capture decision. The creation stamp is /proc stat starttime in clock ticks since boot (with
    // the stat-fallback source bit already masked off); the session-start reference and "now" are
    // CLOCK_BOOTTIME nanoseconds. The stamp is converted to nanoseconds with CpuTicksToNanos so both sides are
    // compared in one domain: created at or after the reference (equal counts as after) -> the cumulative
    // reading clamped to the elapsed time since the reference (0 when "now" is not past it); otherwise -1.
    // Returns -1 when the reference was never captured (0), the stamp is unknown (0), the reading failed
    // (cumulativeCpuNanos < 0), ticksPerSecond is not positive, or the stamp is too large to convert. An
    // elapsed time beyond int64 saturates rather than wrapping. Pure; compiled and tested on every platform.
    inline int64_t BootTimeFirstCaptureCpuDeltaNanos(uint64_t creationStampTicks, long ticksPerSecond,
        uint64_t sessionStartNanos, uint64_t nowNanos, int64_t cumulativeCpuNanos) noexcept
    {
        if (sessionStartNanos == 0 || creationStampTicks == 0 || cumulativeCpuNanos < 0)
        {
            return -1;
        }
        const int64_t creationNanos = CpuTicksToNanos(creationStampTicks, ticksPerSecond);
        if (creationNanos < 0)
        {
            return -1;
        }
        const bool createdAfter = static_cast<uint64_t>(creationNanos) >= sessionStartNanos;
        int64_t elapsedNanos = 0;
        if (nowNanos > sessionStartNanos)
        {
            const uint64_t elapsed = nowNanos - sessionStartNanos;
            const uint64_t maxElapsed = static_cast<uint64_t>((std::numeric_limits<int64_t>::max)());
            elapsedNanos = static_cast<int64_t>(elapsed > maxElapsed ? maxElapsed : elapsed);
        }
        return FirstCaptureCpuDeltaNanos(cumulativeCpuNanos, createdAfter, elapsedNanos);
    }
}}}
