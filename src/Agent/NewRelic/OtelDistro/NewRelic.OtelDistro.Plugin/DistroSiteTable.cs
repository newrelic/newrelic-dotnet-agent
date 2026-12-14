// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Diagnostics;
using NewRelic.Agent.Core.OtelDistro;

namespace NewRelic.OtelDistro.Plugin;

/// <summary>
/// The generated definitions table, read once per AppDomain: the definitions <see cref="Plugin"/> registers with OTel,
/// the sites the generated integration classes find by their <c>SiteIndex</c> through <see cref="DistroCallTarget"/>,
/// and the manifest of shipped XML files the table was built from.
/// The type initializer does the read, so whichever comes first in an AppDomain (start-up, or an instrumented call in an
/// AppDomain where start-up never ran) reads the table, and every later use shares that result. A rejected table leaves
/// <see cref="Sites"/> and <see cref="Manifest"/> null, so every instrumented call runs without a tracer. TryRead never
/// throws (a failure to load Core itself would still surface as a TypeInitializationException, as the old per-class
/// static constructors would have).
/// </summary>
internal static class DistroSiteTable
{
    internal static readonly bool Loaded;
    internal static readonly IReadOnlyList<DistroCallTargetDefinition> Definitions;
    internal static readonly DistroInstrumentationSites Sites;
    internal static readonly DistroShippedXmlManifest Manifest;
    internal static readonly string FailureReason;

    /// <summary>
    /// How long the table read took (the generated class's initializer and <c>TryRead</c>), in ms, wherever the type
    /// initializer ran: the plugin's <c>definitions-load-ms</c> when the read happened before the payload window (attribute
    /// instrumentation starts in <c>Initializing</c> and needs the run-time sites).
    /// </summary>
    internal static readonly double ReadMs;

    /// <summary>
    /// Sites appended at run time (companion types generated for NR attributes). Never seen by the XML toggles, which
    /// work on <see cref="Sites"/> only.
    /// </summary>
    internal static readonly DistroRuntimeSites Runtime;

    /// <summary>
    /// Build-time and run-time sites under one global index; every lookup on the call path goes through it. Works with a
    /// rejected table (<see cref="Sites"/> null): the run-time range then starts at 0.
    /// </summary>
    internal static readonly DistroSiteDirectory Directory;

    // Explicit, so the type is not beforefieldinit: the read runs on first access (inside one of Plugin's non-inlined
    // helpers: attribute start-up, or the payload's timed window when Core did not start), never earlier.
    static DistroSiteTable()
    {
        var readTimer = Stopwatch.StartNew();
        Loaded = InstrumentationDefinitionsTable.TryRead(Generated.GeneratedDistroDefinitions.Table, out Definitions, out Sites, out Manifest, out FailureReason);
        readTimer.Stop();
        ReadMs = readTimer.Elapsed.TotalMilliseconds;
        Runtime = new DistroRuntimeSites();
        Directory = new DistroSiteDirectory(Sites, Runtime);
    }

    /// <summary>
    /// The per-site gate checked first on every instrumented call: whether the site's tracer should run (on by default
    /// unless the shipped XML disables its point; the XML on disk can turn it off and back on at run time). False for a
    /// rejected table or an index out of range. One volatile read; never throws.
    /// </summary>
    internal static bool IsOn(int siteIndex) => Directory.IsOn(siteIndex);

    /// <summary>
    /// Whether the site is an NR log-forwarding wrapper, so the call target brackets it with the OTel/NR log dedupe
    /// counter. Always false for a run-time site, and for an index out of range. One array read; never throws.
    /// </summary>
    internal static bool IsLogForwarding(int siteIndex) => Directory.IsLogForwarding(siteIndex);

    /// <summary>
    /// Swaps the run-time site at <paramref name="siteIndex"/> and its on-state for a live customer-XML edit: the
    /// companion's baked-in site index keeps pointing at the new definition. Only the run-time range is mutable; a
    /// build-time index is ignored (returns false). Copy-on-write; a concurrent instrumented call sees one whole pair.
    /// </summary>
    internal static bool Replace(int siteIndex, DistroInstrumentationSite site, bool on) => Directory.Replace(siteIndex, site, on);

    /// <summary>
    /// Turns the run-time site at <paramref name="siteIndex"/> on or off (a removed customer point is turned off; the
    /// native rewrite stays). Only the run-time range is mutable; a build-time index is ignored (returns false).
    /// </summary>
    internal static bool SetOn(int siteIndex, bool on) => Directory.SetOn(siteIndex, on);
}
