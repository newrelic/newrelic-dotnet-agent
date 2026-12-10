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
/// with the previous-stack rule: a waiting sample's CPU was spent before it blocked, so -- when the thread's
/// IMMEDIATELY PREVIOUS sample (in arrival order, across drains) was Running -- it is credited to that running
/// sample's <see cref="ManagedThreadSample.Frames"/>, <see cref="ManagedThreadSample.ThreadName"/> and
/// <see cref="ManagedThreadSample.IsAgentWork"/>, but keeps its OWN trace context
/// (<see cref="ManagedThreadSample.TraceIdHigh"/>/<see cref="ManagedThreadSample.TraceIdLow"/>/
/// <see cref="ManagedThreadSample.SpanId"/>), since the span that was live while the thread waited is the waiting
/// sample's own. Only that one waiting sample borrows the stack: the running sample is consumed by it, and after ANY
/// non-running sample -- a waiting one (substituted or not) or an unknown-state one -- nothing is remembered, so the
/// next waiting sample ships as itself (its own frames, trace/span and IsAgentWork) instead of borrowing an
/// arbitrarily old stack. A running sample keeps its own stack and becomes the thread's remembered running sample; an
/// unknown-state sample also keeps its own stack but never becomes remembered -- only an actual Running sample does.
/// The native sampler ships no sample for a thread that used no CPU on a tick, so "immediately previous received
/// sample" can span many ticks. The borrow is therefore also age-limited: the remembered running sample must be no
/// more than <see cref="MaxRememberedAgeIntervals"/> sampling ticks old, allowing half an interval of tick jitter
/// (the gap is counted in ticks by rounding it to the nearest whole interval), measured between the two samples' native
/// capture times (<see cref="ManagedThreadSample.CaptureTimeMs"/>, one per tick), so it does not depend on when each
/// drain happened to run. When either sample has no capture time (0: an older batch format, or no usable
/// timestamp), the age falls back to the distance between the two samples' <see cref="Attribute"/> calls on the
/// attributor clock, which is only as precise as the drain cadence. A waiting sample that finds an older remembered
/// sample ships as itself and the remembered sample is cleared.
/// Every sample ships, valued at its own CPU delta; an unknown or non-positive delta is valued 0 (dropped).
/// State is kept per OS thread within one session and discarded by <see cref="Reset"/>. A
/// <see cref="ThreadCpuSample.ThreadStamp"/> of 0 means "stamp unknown" (a failed per-thread CPU read), so it neither
/// starts fresh state nor overwrites the stored stamp (a stored 0 adopts the next real stamp). Stamps are compared by
/// <see cref="ThreadCpuSample.ThreadIdentity"/>, so the native CPU-source tag does not make a thread look new.
/// Not thread safe: callers serialize access (the drain path, and the session stop/pause that resets it).
/// </summary>
public sealed class RunStateAttributor
{
    private sealed class ThreadState
    {
        public long Stamp;
        public ManagedThreadSample LastRunning;
        public long LastRunningCaptureMs;
        public long LastRunningDrainMs;
        public long LastSeenMs;
    }

    /// <summary>A thread's state is evicted once it has gone unseen this long (bounds growth as threads exit).</summary>
    public static readonly TimeSpan EvictAfter = TimeSpan.FromSeconds(300);

    /// <summary>
    /// A waiting sample borrows the remembered running sample's stack only when that running sample is within this
    /// many sampling ticks (inclusive: exactly this many still borrows). Real ticks are about one interval apart with
    /// some jitter, so the age is rounded to whole ticks: it may exceed this many intervals by up to half an interval.
    /// </summary>
    public const int MaxRememberedAgeIntervals = 2;

    private readonly Func<long> _nowMs;
    private readonly List<long> _evictionScratch = new List<long>();

    // Keyed by OS thread id; the entry also carries the CPU-baseline creation identity, so a reused thread id (a different
    // identity) starts from fresh state instead of inheriting the previous thread's remembered stack.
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
    /// Returns the samples to ship (a waiting sample whose thread's previous sample was Running takes that running
    /// sample's stack; every other sample is shipped as itself) and one value per sample, index-aligned with <paramref name="samples"/>.
    /// Advances the per-thread state.
    /// </summary>
    /// <param name="samples">The drain's samples, in arrival order.</param>
    /// <param name="sampleIntervalMs">The active native sampling interval in milliseconds; a waiting sample borrows a
    /// remembered running sample only if it is within <see cref="MaxRememberedAgeIntervals"/> of these ticks old
    /// (allowing half an interval of tick jitter).</param>
    public AttributedDrain Attribute(IReadOnlyList<ManagedThreadSample> samples, int sampleIntervalMs)
    {
        var now = _nowMs();
        EvictStale(now);
        // "Within N ticks" with half an interval of jitter allowance: gap <= (N + 0.5) * interval, doubled to stay in
        // integers.
        var maxRememberedAgeDoubledMs = (2L * MaxRememberedAgeIntervals + 1L) * sampleIntervalMs;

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
                // Only an actual Running sample is remembered, and only until the thread's next sample. An Unknown
                // sample (failed or unsupported state read) ships its own stack/value but clears whatever was
                // remembered: the thread's most recent sample was not Running, so the next Waiting sample must not
                // borrow an older stack.
                state.LastRunning = cpu.RunState == ThreadRunState.Running ? sample : null;
                state.LastRunningCaptureMs = sample.CaptureTimeMs;
                state.LastRunningDrainMs = now;

                outSamples[i] = sample;
                outValues[i] = delta;
                continue;
            }

            // The remembered running sample is consumed by this Waiting sample whether or not it is used: a second
            // consecutive Waiting sample must ship as itself.
            var remembered = state.LastRunning;
            state.LastRunning = null;
            if (remembered == null || 2L * RememberedAgeMs(state, sample, now) > maxRememberedAgeDoubledMs)
            {
                // The thread's previous sample was not Running, or that Running sample is more than the allowed
                // number of sampling ticks old (the ticks between were idle-skipped by native, so its stack
                // says nothing about where this CPU was spent): ship the waiting sample as itself --
                // its own frames, its own trace/span, its own IsAgentWork -- valued at its own delta (positive
                // deltas only, same as every other sample; a non-positive delta still values 0 below).
                outSamples[i] = sample;
                outValues[i] = delta;
                continue;
            }

            // Frames/ThreadName/IsAgentWork come from the remembered running sample (that's the stack the CPU
            // was actually spent on); trace context comes from THIS waiting sample, not the remembered one --
            // the span live while the thread waited is its own, not whatever span was live the last time the
            // thread ran. A waiting sample with no span (TraceIdHigh/Low/SpanId all 0) keeps that: the
            // substituted sample still carries all zeros, and OtlpProfileBuilder treats an all-zero id as "no
            // link" (see its own handling), so this never fabricates a link out of the remembered sample's span.
            outSamples[i] = new ManagedThreadSample(remembered.ThreadName, sample.OsThreadId, sample.TraceIdHigh, sample.TraceIdLow,
                sample.SpanId, remembered.Frames, remembered.IsAgentWork, cpu, sample.CaptureTimeMs);
            outValues[i] = delta;
        }

        return new AttributedDrain(outSamples, outValues);
    }

    /// <summary>Discards every thread's remembered stack (called when a session stops or pauses).</summary>
    public void Reset()
    {
        _threads.Clear();
    }

    // Age of the remembered running sample as seen by this waiting sample: the capture-time distance when both samples
    // carry one, otherwise the attributor-clock distance between their Attribute calls.
    private static long RememberedAgeMs(ThreadState state, ManagedThreadSample waiting, long now)
    {
        if (waiting.CaptureTimeMs > 0 && state.LastRunningCaptureMs > 0)
            return waiting.CaptureTimeMs - state.LastRunningCaptureMs;

        return now - state.LastRunningDrainMs;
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
        var stamp = ThreadCpuSample.ThreadIdentity(sample.Cpu.ThreadStamp);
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
