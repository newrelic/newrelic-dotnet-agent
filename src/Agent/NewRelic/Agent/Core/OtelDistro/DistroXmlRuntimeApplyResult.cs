// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The outcome of a <see cref="DistroXmlRuntimeInstrumenter.ApplyDesired"/> pass: how many customer run-time points were
/// newly applied, removed, edited in place, suppressed by precedence, or skipped as genuinely unsupported, plus how many
/// stayed pending (their target assembly is not loaded, or a transient failure left them to retry).
/// </summary>
public sealed class DistroXmlRuntimeApplyResult
{
    public int Added { get; }

    public int Removed { get; }

    public int Edited { get; }

    public int Suppressed { get; }

    public int Skipped { get; }

    public int Pending { get; }

    public DistroXmlRuntimeApplyResult(int added, int removed, int edited, int suppressed, int skipped, int pending)
    {
        Added = added;
        Removed = removed;
        Edited = edited;
        Suppressed = suppressed;
        Skipped = skipped;
        Pending = pending;
    }
}
