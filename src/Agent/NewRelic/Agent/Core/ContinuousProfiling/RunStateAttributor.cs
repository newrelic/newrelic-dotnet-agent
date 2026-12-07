// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace NewRelic.Agent.Core.ContinuousProfiling;

/// <summary>
/// The samples and per-sample values (ns; 0 = excluded) of one drain, ready for <c>OtlpProfileBuilder.Build</c>.
/// </summary>
public sealed class AttributedDrain
{
    public IReadOnlyList<ManagedThreadSample> Samples { get; }
    public IReadOnlyList<long> ValuesNanos { get; }

    public AttributedDrain(IReadOnlyList<ManagedThreadSample> samples, IReadOnlyList<long> valuesNanos)
    {
        Samples = samples;
        ValuesNanos = valuesNanos;
    }
}

/// <summary>
/// Values every continuous-profiling sample with its thread's CPU time since the thread's previous visit, attributed
/// with the previous-stack rule: a running (or unknown-state) sample keeps its own stack; a waiting sample's CPU was
/// spent before it blocked, so it is credited to the thread's last running sample (its stack, trace context and
/// <see cref="ManagedThreadSample.IsAgentWork"/>), or valued 0 (dropped) when there is none. An unknown or non-positive
/// delta is valued 0 (dropped). State is kept per OS thread within one session and discarded by <see cref="Reset"/>.
/// Two rules keep a failed native read from clobbering good state: an unknown-state sample never replaces a remembered
/// running sample, and a <see cref="ThreadCpuSample.ThreadStamp"/> of 0 means "stamp unknown" (a failed per-thread CPU
/// read), so it neither starts fresh state nor overwrites the stored stamp (a stored 0 adopts the next real stamp).
/// Not thread safe: callers serialize access (the drain path, and the session stop/pause that resets it).
/// </summary>
public sealed class RunStateAttributor
{
    private sealed class ThreadState
    {
        public long Stamp;
        public ManagedThreadSample LastRunning;
        public long LastSeenMs;
    }

    /// <summary>A thread's state is evicted once it has gone unseen this long (bounds growth as threads exit).</summary>
    public static readonly TimeSpan EvictAfter = TimeSpan.FromSeconds(300);

    private readonly Func<long> _nowMs;
    private readonly List<long> _evictionScratch = new List<long>();

    // Keyed by OS thread id; the entry also carries the CPU-baseline creation stamp, so a reused thread id (a different
    // stamp) starts from fresh state instead of inheriting the previous thread's remembered stack.
    private readonly Dictionary<long, ThreadState> _threads = new Dictionary<long, ThreadState>();

    /// <summary>Number of threads currently holding state.</summary>
    public int TrackedThreadCount => _threads.Count;

    public RunStateAttributor() : this(null)
    {
    }

    /// <param name="nowMilliseconds">Monotonic clock in milliseconds; defaults to <see cref="Stopwatch"/>.</param>
    public RunStateAttributor(Func<long> nowMilliseconds)
    {
        _nowMs = nowMilliseconds ?? (() => TimestampToMilliseconds(Stopwatch.GetTimestamp(), Stopwatch.Frequency));
    }

    /// <summary>
    /// Converts a <see cref="Stopwatch"/> timestamp to milliseconds without the overflow of <c>timestamp * 1000</c>
    /// (which wraps after ~106 days of uptime at the 1 GHz Linux frequency): whole seconds and the sub-second
    /// remainder are scaled separately.
    /// </summary>
    public static long TimestampToMilliseconds(long timestamp, long frequency)
    {
        return timestamp / frequency * 1000L + timestamp % frequency * 1000L / frequency;
    }

    /// <summary>
    /// Returns the samples to ship (a waiting sample replaced by its thread's remembered running sample) and one value
    /// per sample, index-aligned with <paramref name="samples"/>. Advances the per-thread state.
    /// </summary>
    public AttributedDrain Attribute(IReadOnlyList<ManagedThreadSample> samples)
    {
        var now = _nowMs();
        EvictStale(now);

        var count = samples.Count;
        var outSamples = new ManagedThreadSample[count];
        var outValues = new long[count];

        for (var i = 0; i < count; i++)
        {
            var sample = samples[i];
            var cpu = sample.Cpu;
            var delta = cpu.CpuDeltaNanos > 0 ? cpu.CpuDeltaNanos : 0;
            var state = GetState(sample, now);

            if (cpu.RunState != ThreadRunState.Waiting)
            {
                // An Unknown sample (failed or unsupported state read) never replaces a remembered Running one.
                if (cpu.RunState != ThreadRunState.Unknown || state.LastRunning?.Cpu.RunState != ThreadRunState.Running)
                    state.LastRunning = sample;

                outSamples[i] = sample;
                outValues[i] = delta;
                continue;
            }

            var remembered = state.LastRunning;
            if (remembered == null)
            {
                outSamples[i] = sample;
                outValues[i] = 0;
                continue;
            }

            outSamples[i] = new ManagedThreadSample(remembered.ThreadName, remembered.OsThreadId, remembered.TraceIdHigh, remembered.TraceIdLow,
                remembered.SpanId, remembered.Frames, remembered.IsAgentWork, cpu);
            outValues[i] = delta;
        }

        return new AttributedDrain(outSamples, outValues);
    }

    /// <summary>Discards every thread's remembered stack (called when a session stops or pauses).</summary>
    public void Reset()
    {
        _threads.Clear();
    }

    // Drops state for threads not seen for longer than EvictAfter, so a churning app cannot grow the map (and the stacks
    // it pins) without bound.
    private void EvictStale(long now)
    {
        if (_threads.Count == 0)
            return;

        var horizonMs = (long)EvictAfter.TotalMilliseconds;
        foreach (var entry in _threads)
        {
            if (now - entry.Value.LastSeenMs > horizonMs)
                _evictionScratch.Add(entry.Key);
        }

        foreach (var tid in _evictionScratch)
            _threads.Remove(tid);

        _evictionScratch.Clear();
    }

    // ThreadStamp 0 means "stamp unknown" (a failed native CPU read ships 0), not a distinct thread: a zero-stamp sample
    // keeps the existing entry and its stored stamp, and an entry stored with stamp 0 adopts the first real stamp seen.
    // Any other stamp mismatch is a reused thread id and starts fresh state.
    private ThreadState GetState(ManagedThreadSample sample, long now)
    {
        var stamp = sample.Cpu.ThreadStamp;
        if (!_threads.TryGetValue(sample.OsThreadId, out var state))
        {
            state = new ThreadState { Stamp = stamp };
            _threads[sample.OsThreadId] = state;
        }
        else if (stamp != 0 && state.Stamp != stamp)
        {
            if (state.Stamp == 0)
            {
                state.Stamp = stamp;
            }
            else
            {
                state = new ThreadState { Stamp = stamp };
                _threads[sample.OsThreadId] = state;
            }
        }

        state.LastSeenMs = now;
        return state;
    }
}
