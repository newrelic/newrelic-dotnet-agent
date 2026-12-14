// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// One index space over both kinds of site, for the call path. Global index g in [0, buildTime.Count) is the build-time
/// site g (the fixed NRIDT table); g >= buildTime.Count is run-time site g - buildTime.Count
/// (<see cref="DistroRuntimeSites"/>). A companion type bakes in <see cref="ToGlobalIndex"/> of the index
/// <see cref="DistroRuntimeSites.Append"/> returned. A null build-time table (rejected) counts as zero sites, so the
/// run-time range starts at 0.
///
/// Hot path: a build-time lookup is one range compare on a constant then the build-time array's own volatile read and
/// bounds check; a run-time lookup adds one compare and the run-time snapshot's volatile read. No locks.
/// Run-time sites are never log-forwarding; XML toggles act on the build-time table only and never see them.
/// </summary>
public sealed class DistroSiteDirectory
{
    private readonly DistroInstrumentationSites _buildTime;
    private readonly DistroRuntimeSites _runtime;
    private readonly int _buildTimeCount;

    public DistroSiteDirectory(DistroInstrumentationSites buildTime, DistroRuntimeSites runtime)
    {
        _buildTime = buildTime;
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _buildTimeCount = buildTime?.Count ?? 0;
    }

    /// <summary>The global index of the run-time site at <paramref name="runtimeIndex"/>.</summary>
    public int ToGlobalIndex(int runtimeIndex) => _buildTimeCount + runtimeIndex;

    /// <summary>The site at <paramref name="globalIndex"/>; false, with a null site, when there is none. Never throws.</summary>
    public bool TryGet(int globalIndex, out DistroInstrumentationSite site)
    {
        if ((uint)globalIndex < (uint)_buildTimeCount)
        {
            return _buildTime.TryGet(globalIndex, out site);
        }

        if (globalIndex < 0)
        {
            site = null;
            return false;
        }

        return _runtime.TryGet(globalIndex - _buildTimeCount, out site);
    }

    /// <summary>Whether the site at <paramref name="globalIndex"/> is on; false for no such site. Never throws.</summary>
    public bool IsOn(int globalIndex)
    {
        if ((uint)globalIndex < (uint)_buildTimeCount)
        {
            return _buildTime.IsOn(globalIndex);
        }

        return globalIndex >= 0 && _runtime.IsOn(globalIndex - _buildTimeCount);
    }

    /// <summary>Whether the site is an NR log-forwarding wrapper. Always false in the run-time range. Never throws.</summary>
    public bool IsLogForwarding(int globalIndex) => (uint)globalIndex < (uint)_buildTimeCount && _buildTime.IsLogForwarding(globalIndex);

    /// <summary>
    /// Replaces the run-time site at <paramref name="globalIndex"/> and its on-state. Only the run-time range
    /// (<paramref name="globalIndex"/> &gt;= the build-time count) is mutable; a build-time global index returns false
    /// and never mutates the compiled table. Returns false for a null site or an index out of range too. Never throws.
    /// </summary>
    public bool Replace(int globalIndex, DistroInstrumentationSite site, bool on)
    {
        if (globalIndex < _buildTimeCount)
        {
            return false;
        }

        return _runtime.Replace(globalIndex - _buildTimeCount, site, on);
    }

    /// <summary>
    /// Turns the run-time site at <paramref name="globalIndex"/> on or off. Only the run-time range
    /// (<paramref name="globalIndex"/> &gt;= the build-time count) is mutable; a build-time global index returns false
    /// and never mutates the compiled table. Returns false for an index out of range too. Never throws.
    /// </summary>
    public bool SetOn(int globalIndex, bool on)
    {
        if (globalIndex < _buildTimeCount)
        {
            return false;
        }

        return _runtime.SetOn(globalIndex - _buildTimeCount, on);
    }
}
