// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace NewRelic.Agent.Core.ContinuousProfiling;

/// <summary>
/// Why <see cref="UnavailableCpuDeltaTracker.Track(IReadOnlyList{ManagedThreadSample},int)"/> warned. Set only on
/// the drain that returns true; stays at its previous value (or <see cref="None"/>) otherwise.
/// </summary>
public enum UnavailableCpuDeltaWarningReason
{
    /// <summary>No warning has fired this session.</summary>
    None,

    /// <summary>
    /// The batch's wire version is older than <see cref="BufferParser.MinBatchVersionWithCpuDeltas"/> -- the
    /// loaded NewRelic.Profiler.dll predates per-sample CPU deltas by wire format, not by a runtime failure.
    /// </summary>
    StaleProfilerVersion,

    /// <summary>
    /// The batch's wire version carries per-sample CPU deltas, but per-thread CPU reads are failing at runtime
    /// (e.g. <c>/proc</c> unreadable) so every sample still arrives with an unknown delta.
    /// </summary>
    RuntimeCpuReadUnavailable
}

/// <summary>
/// Detects a native profiler that never produces per-sample CPU deltas. Sample values are the native per-sample CPU
/// delta (wire v7+); a stale (pre-v7) home profiler parses every sample with an unknown delta (-1), so every sample is
/// valued 0 and nothing ships. Two distinct causes are detected:
/// <para>
/// <b>Stale wire version</b> (batch version below <see cref="BufferParser.MinBatchVersionWithCpuDeltas"/>): every
/// sample is unconditionally unknown-delta by wire format, so this warns on the very first such drain -- there is
/// nothing to wait and see, the installed NewRelic.Profiler.dll cannot produce deltas regardless of how long the
/// run continues.
/// </para>
/// <para>
/// <b>Current wire version, runtime CPU reads failing</b>: a version check can't catch this (the profiler DLL is
/// new enough), so this falls back to counting consecutive drains whose every sample has an unknown delta, and
/// reports once per session when the run reaches <see cref="DrainThreshold"/> drains that each revisit a thread
/// seen earlier. A thread's FIRST sample legitimately has no native baseline, so an all-unknown drain counts only
/// when it revisits a thread -- same (OsThreadId, ThreadStamp) -- already seen earlier in the run (in an earlier
/// all-unknown drain, or a repeat within one drain). That keeps the first round-robin rotation of a process with
/// more threads than native capture slots (every sample a first visit, possibly for several drains in a row) from
/// warning on a healthy install, while a native that never produces deltas revisits its threads and is still
/// caught. For a single steady thread the warning comes on the third all-unknown drain: the first only sees it. A
/// drain with any known delta resets the run and forgets the seen threads.
/// </para>
/// Either cause warns at most once per session (see <see cref="WarningReason"/>).
/// Not thread safe: callers serialize access (the CP service calls it under its lifecycle lock).
/// </summary>
public sealed class UnavailableCpuDeltaTracker
{
    /// <summary>Revisiting all-unknown drains in one run needed before <see cref="Track(IReadOnlyList{ManagedThreadSample},int)"/> reports the warning.</summary>
    public const int DrainThreshold = 2;

    /// <summary>
    /// Upper bound on the remembered (OsThreadId, ThreadStamp) keys, so a process churning through threads while no
    /// delta is known cannot grow the set without limit. Past the cap no new keys are added; the keys already held
    /// still detect a revisit.
    /// </summary>
    public const int MaxSeenThreads = 4096;

    // (OsThreadId, ThreadStamp) of every sample in the all-unknown drains since the last drain that carried a delta.
    private readonly HashSet<(long OsThreadId, long ThreadStamp)> _seenThreads = new HashSet<(long OsThreadId, long ThreadStamp)>();

    // How many drains of the current run revisited an already-seen thread (compared against DrainThreshold).
    private int _revisitingDrains;

    // Warn-once latch for the session; cleared only by ResetForNewSession.
    private bool _warned;

    /// <summary>Consecutive all-unknown drains in the current run (the count the warning reports).</summary>
    public int ConsecutiveUnavailableDrains { get; private set; }

    /// <summary>
    /// Why the warning fired (set only on the drain where <see cref="Track(IReadOnlyList{ManagedThreadSample},int)"/>
    /// returns true; <see cref="UnavailableCpuDeltaWarningReason.None"/> until then).
    /// </summary>
    public UnavailableCpuDeltaWarningReason WarningReason { get; private set; }

    /// <summary>
    /// Folds one drain's samples into the run, assuming a batch version that carries per-sample CPU deltas (wire
    /// v7+). Equivalent to calling <see cref="Track(IReadOnlyList{ManagedThreadSample},int)"/> with
    /// <see cref="BufferParser.MinBatchVersionWithCpuDeltas"/>. Kept for callers (and existing tests) that already
    /// know the batch is current-version and only need the revisit-based heuristic.
    /// </summary>
    public bool Track(IReadOnlyList<ManagedThreadSample> samples) => Track(samples, BufferParser.MinBatchVersionWithCpuDeltas);

    /// <summary>
    /// Folds one drain's samples into the run. <paramref name="batchVersion"/> is this drain's wire
    /// <c>BatchVersion</c> (0 if unknown, treated the same as a current version). Returns true exactly when the
    /// caller should warn now -- the first time this session that either detector trips:
    /// <list type="bullet">
    /// <item>the batch version is older than <see cref="BufferParser.MinBatchVersionWithCpuDeltas"/> -- warns on
    /// this very first drain, since no amount of waiting changes a wire-format limitation;</item>
    /// <item>otherwise, the run reaches <see cref="DrainThreshold"/> revisiting all-unknown drains.</item>
    /// </list>
    /// </summary>
    public bool Track(IReadOnlyList<ManagedThreadSample> samples, int batchVersion)
    {
        var allUnknown = true;
        for (var i = 0; i < samples.Count; i++)
        {
            if (samples[i].Cpu.CpuDeltaNanos != -1)
            {
                allUnknown = false;
                break;
            }
        }

        if (!allUnknown)
        {
            Reset();
            return false;
        }

        ConsecutiveUnavailableDrains++;
        if (_warned)
            return false; // warned once this session; nothing left to detect

        // A version check can't be fooled by "no visits yet": a batch below MinBatchVersionWithCpuDeltas can
        // never carry a known delta regardless of revisits, so there is nothing to wait for.
        if (batchVersion > 0 && batchVersion < BufferParser.MinBatchVersionWithCpuDeltas)
        {
            _warned = true;
            WarningReason = UnavailableCpuDeltaWarningReason.StaleProfilerVersion;
            return true;
        }

        var revisited = false;
        for (var i = 0; i < samples.Count; i++)
        {
            var key = (samples[i].OsThreadId, ThreadCpuSample.ThreadIdentity(samples[i].Cpu.ThreadStamp));
            if (_seenThreads.Contains(key))
                revisited = true;
            else if (_seenThreads.Count < MaxSeenThreads)
                _seenThreads.Add(key);
        }

        if (!revisited)
            return false; // only first visits: native had no baseline for any of them yet

        if (++_revisitingDrains < DrainThreshold)
            return false;

        _warned = true;
        WarningReason = UnavailableCpuDeltaWarningReason.RuntimeCpuReadUnavailable;
        return true;
    }

    /// <summary>
    /// Forgets the all-unknown run and the threads seen in it; the warn-once latch is per session and is left alone.
    /// Call wherever native's CPU baselines are dropped, so every thread is a first visit again.
    /// </summary>
    public void Reset()
    {
        ConsecutiveUnavailableDrains = 0;
        _revisitingDrains = 0;
        _seenThreads.Clear();
    }

    /// <summary><see cref="Reset"/>, and re-arms the warn-once latch for a fresh session.</summary>
    public void ResetForNewSession()
    {
        Reset();
        _warned = false;
    }
}
