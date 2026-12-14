// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace NewRelic.Agent.Core.ContinuousProfiling;

public class ManagedThreadSample
{
    public string ThreadName { get; }
    public long OsThreadId { get; }
    public long TraceIdHigh { get; }
    public long TraceIdLow { get; }
    public long SpanId { get; }
    public IReadOnlyList<string> Frames { get; } // leaf-first

    /// <summary>
    /// True when the native sampler observed this thread inside agent-owned background dispatch (a
    /// Scheduler-invoked timer callback) at the instant of capture -- a thread-IDENTITY signal, set
    /// regardless of what frames are on the stack. Catches agent threads parked in
    /// System.Threading.Monitor.Wait that no frame-text predicate can see (follow-up #16). False for
    /// batches captured before the v3 wire format (see BufferParser).
    /// </summary>
    public bool IsAgentWork { get; }

    /// <summary>
    /// The native per-thread CPU reading for this sample (CPU delta, run state, baseline stamp).
    /// <see cref="ThreadCpuSample.Unavailable"/> when none is supplied; a pre-v7 batch parses to the same value.
    /// </summary>
    public ThreadCpuSample Cpu { get; }

    /// <summary>
    /// When the native sampler captured this sample's tick, in milliseconds since the Unix epoch: the batch's
    /// <c>StartBatch</c> timestamp, shared by every sample of the batch (one batch is one tick). 0 = unknown (a sample
    /// built without one, or a batch whose timestamp is not positive).
    /// </summary>
    public long CaptureTimeMs { get; }

    public ManagedThreadSample(string threadName, long osThreadId, long traceIdHigh, long traceIdLow, long spanId, IReadOnlyList<string> frames, bool isAgentWork = false, ThreadCpuSample? cpu = null, long captureTimeMs = 0)
    {
        ThreadName = threadName;
        OsThreadId = osThreadId;
        TraceIdHigh = traceIdHigh;
        TraceIdLow = traceIdLow;
        SpanId = spanId;
        Frames = frames;
        IsAgentWork = isAgentWork;
        Cpu = cpu ?? ThreadCpuSample.Unavailable;
        CaptureTimeMs = captureTimeMs;
    }
}
