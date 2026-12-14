// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.ContinuousProfiling;

/// <summary>
/// Whether a thread was on a CPU when the native sampler paused the runtime (wire v8+): native compares the
/// thread's CPU clock read before the pause with one read right after it. The numeric values are the wire encoding.
/// </summary>
public enum ThreadRunState : byte
{
    /// <summary>Not read (an older batch) or the read failed. Attributed like a running sample.</summary>
    Unknown = 0,

    /// <summary>On a CPU at the pause.</summary>
    Running = 1,

    /// <summary>Not on a CPU at the pause (blocked or waiting).</summary>
    Waiting = 2
}
