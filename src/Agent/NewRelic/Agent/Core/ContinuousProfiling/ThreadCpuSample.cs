// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.ContinuousProfiling;

/// <summary>
/// The native sampler's per-thread CPU reading carried by one continuous-profiling sample: the CPU time since the
/// thread's previous visit (wire v7+), whether it was on a CPU at the pause, and its CPU-baseline creation stamp
/// (wire v8+). <see cref="Unavailable"/> is the value for older batches and for samples built without a reading.
/// </summary>
public readonly struct ThreadCpuSample
{
    /// <summary>No CPU reading: delta -1 (unknown), <see cref="ThreadRunState.Unknown"/>, stamp 0 (unknown).</summary>
    public static readonly ThreadCpuSample Unavailable = new ThreadCpuSample(-1, ThreadRunState.Unknown, 0);

    /// <summary>
    /// Nanoseconds of CPU time the thread consumed since the native sampler's previous observation of it, as
    /// measured by the native side (wire v7+). -1 means unknown: the thread had no prior baseline (first
    /// sighting, tid reuse), the read failed, or the batch predates v7.
    /// </summary>
    public long CpuDeltaNanos { get; }

    /// <summary>
    /// Whether the thread was on a CPU when the native sampler paused the runtime (wire v8+).
    /// <see cref="ThreadRunState.Unknown"/> for older batches or when the read failed.
    /// </summary>
    public ThreadRunState RunState { get; }

    /// <summary>
    /// The native CPU-baseline creation stamp for this thread (wire v8+), used with the sample's OS thread id to tell
    /// a reused OS thread id apart from the thread that previously held it. 0 = unknown (older batches).
    /// </summary>
    public long ThreadStamp { get; }

    public ThreadCpuSample(long cpuDeltaNanos, ThreadRunState runState, long threadStamp)
    {
        CpuDeltaNanos = cpuDeltaNanos;
        RunState = runState;
        ThreadStamp = threadStamp;
    }
}
