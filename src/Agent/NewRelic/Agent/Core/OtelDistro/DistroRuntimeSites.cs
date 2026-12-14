// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Instrumentation sites appended at run time (the companion integration types generated for NR attributes), after the
/// fixed build-time table. A site is addressed by its run-time index (0, 1, 2, ... in append order);
/// <see cref="DistroSiteDirectory"/> maps the global index baked into a companion type onto it.
///
/// Copy-on-write: the sites and their on-state live in one immutable snapshot that <see cref="Append"/> replaces whole
/// (under a lock that only appenders take), so a reader does one volatile read and a bounds check and never locks, and
/// sees either the old snapshot or the new one. Appends are rare (once per attributed method), reads happen on every
/// instrumented call.
/// </summary>
public sealed class DistroRuntimeSites
{
    private static readonly Snapshot Empty = new Snapshot(new DistroInstrumentationSite[0], new bool[0]);

    private readonly object _appendLock = new object();

    // Never mutated after it is published; Append swaps in a copy one entry longer.
    private Snapshot _snapshot = Empty;

    public int Count => Volatile.Read(ref _snapshot).Sites.Length;

    /// <summary>
    /// Adds <paramref name="site"/>, with its initial on-state, and returns its run-time index. Thread-safe. Throws
    /// ArgumentNullException for a null site; nothing is appended then.
    /// </summary>
    public int Append(DistroInstrumentationSite site, bool on)
    {
        if (site == null)
        {
            throw new ArgumentNullException(nameof(site));
        }

        lock (_appendLock)
        {
            var current = _snapshot;
            var length = current.Sites.Length;
            var sites = new DistroInstrumentationSite[length + 1];
            var states = new bool[length + 1];
            Array.Copy(current.Sites, sites, length);
            Array.Copy(current.On, states, length);
            sites[length] = site;
            states[length] = on;
            Volatile.Write(ref _snapshot, new Snapshot(sites, states));
            return length;
        }
    }

    /// <summary>
    /// Adds <paramref name="sites"/>, in order and each with its initial on-state, as one contiguous range, and returns the
    /// run-time index of the first (<see cref="Count"/> before the call; for an empty list nothing is added). One snapshot
    /// copy for the whole range: a companion batch of thousands of methods costs one copy, not one per method. Thread-safe.
    /// Throws ArgumentNullException for a null list or a null site; nothing is appended then.
    /// </summary>
    public int AppendRange(IReadOnlyList<(DistroInstrumentationSite Site, bool On)> sites)
    {
        if (sites == null)
        {
            throw new ArgumentNullException(nameof(sites));
        }

        // Checked before the lock, so a bad list never publishes a partial range.
        var count = sites.Count;
        for (var i = 0; i < count; i++)
        {
            if (sites[i].Site == null)
            {
                throw new ArgumentNullException(nameof(sites), "Site " + i + " is null.");
            }
        }

        lock (_appendLock)
        {
            var current = _snapshot;
            var length = current.Sites.Length;
            if (count == 0)
            {
                return length;
            }

            var all = new DistroInstrumentationSite[length + count];
            var states = new bool[length + count];
            Array.Copy(current.Sites, all, length);
            Array.Copy(current.On, states, length);
            for (var i = 0; i < count; i++)
            {
                all[length + i] = sites[i].Site;
                states[length + i] = sites[i].On;
            }

            Volatile.Write(ref _snapshot, new Snapshot(all, states));
            return length;
        }
    }

    /// <summary>
    /// Replaces the site at <paramref name="runtimeIndex"/> and its on-state in one copy-on-write publish, so a reader
    /// doing one snapshot read sees either the old (site, on) pair or the new one, never a mix. Serializes with
    /// <see cref="Append"/> and <see cref="SetOn"/> under the append lock, so no concurrent update is lost. Returns
    /// false, changing nothing, for a null site or an index out of range. Thread-safe; never throws.
    /// </summary>
    public bool Replace(int runtimeIndex, DistroInstrumentationSite site, bool on)
    {
        if (site == null)
        {
            return false;
        }

        lock (_appendLock)
        {
            var current = _snapshot;
            var length = current.Sites.Length;
            if ((uint)runtimeIndex >= (uint)length)
            {
                return false;
            }

            var sites = (DistroInstrumentationSite[])current.Sites.Clone();
            var states = (bool[])current.On.Clone();
            sites[runtimeIndex] = site;
            states[runtimeIndex] = on;
            Volatile.Write(ref _snapshot, new Snapshot(sites, states));
            return true;
        }
    }

    /// <summary>
    /// Turns the site at <paramref name="runtimeIndex"/> on or off in a copy-on-write publish of the state array only
    /// (the site reference is unchanged). Serializes with <see cref="Append"/> and <see cref="Replace"/> under the
    /// append lock, so no concurrent update is lost. Returns false, changing nothing, for an index out of range.
    /// Thread-safe; never throws.
    /// </summary>
    public bool SetOn(int runtimeIndex, bool on)
    {
        lock (_appendLock)
        {
            var current = _snapshot;
            if ((uint)runtimeIndex >= (uint)current.On.Length)
            {
                return false;
            }

            var states = (bool[])current.On.Clone();
            states[runtimeIndex] = on;

            // The sites array is never mutated in place, so the new snapshot reuses it (no copy): a reader of the new
            // snapshot still sees the same, unchanged, site for every index and the (site, on) pair stays consistent.
            Volatile.Write(ref _snapshot, new Snapshot(current.Sites, states));
            return true;
        }
    }

    /// <summary>
    /// The site at <paramref name="runtimeIndex"/>. Returns false, with a null <paramref name="site"/>, when the index is
    /// negative or not less than <see cref="Count"/>. Lock-free; never throws.
    /// </summary>
    public bool TryGet(int runtimeIndex, out DistroInstrumentationSite site)
    {
        var sites = Volatile.Read(ref _snapshot).Sites;
        if ((uint)runtimeIndex >= (uint)sites.Length)
        {
            site = null;
            return false;
        }

        site = sites[runtimeIndex];
        return true;
    }

    /// <summary>Whether the site at <paramref name="runtimeIndex"/> is on; false for an index out of range. Lock-free; never throws.</summary>
    public bool IsOn(int runtimeIndex)
    {
        var on = Volatile.Read(ref _snapshot).On;
        return (uint)runtimeIndex < (uint)on.Length && on[runtimeIndex];
    }

    private sealed class Snapshot
    {
        public readonly DistroInstrumentationSite[] Sites;
        public readonly bool[] On;

        public Snapshot(DistroInstrumentationSite[] sites, bool[] on)
        {
            Sites = sites;
            On = on;
        }
    }
}
