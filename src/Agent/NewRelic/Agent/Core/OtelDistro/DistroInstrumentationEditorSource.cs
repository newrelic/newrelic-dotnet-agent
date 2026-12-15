// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;
using NewRelic.Agent.Core.OtelDistro.Xml;
using NewRelic.Agent.Extensions.Logging;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The in-memory counterpart of <see cref="DistroXmlFileSource"/> for the Custom Instrumentation Editor: the collector
/// delivers named XML "sets" (full documents, one per editor group) rather than files on disk, so this class holds the
/// latest full-replace snapshot and lists/reads it as <see cref="DistroXmlFileEntry"/>/<see cref="DistroXmlFile"/>, the
/// same shapes <see cref="DistroXmlEffectiveSet.Compute"/> already consumes. An empty or whitespace-only set is treated as
/// a removal: it is dropped from the snapshot and so disappears from <see cref="List"/>, taking its run-time point with it.
///
/// Each set's virtual name is <see cref="HomeNamePrefix"/> + the set name + "&gt;". The angle brackets are invalid
/// characters in a Windows file name, so this name can never collide with a file <see cref="DistroXmlFileSource"/> lists
/// from disk, while the set name stays visible in the applied-summary log
/// (<see cref="DistroXmlToggleDiagnostics.ReportApplied"/> logs changed file names as-is). Every consumer this class's
/// entries flow through (<see cref="DistroXmlEffectiveSet.Compute"/>, <see cref="DistroShippedXmlManifest.TryFindFile"/>,
/// <see cref="DistroXmlToggles"/>, <see cref="DistroXmlToggleDiagnostics"/>, <see cref="DistroXmlChangeWatcher"/>) treats
/// <see cref="DistroXmlFileEntry.HomeName"/>/<see cref="DistroXmlFileEntry.Path"/> as opaque strings (dictionary keys,
/// equality, string formatting) and never passes them to a <c>System.IO.Path</c> API, which would throw
/// <see cref="ArgumentException"/> on .NET Framework for a name containing '&lt;' or '&gt;'.
///
/// Also owns the apply trigger (<see cref="SetApplyTrigger"/>/<see cref="ApplyAndWait"/>) late-bound once by
/// <c>DistroAgentManager.CreateXmlToggles</c>, so the native-methods seam and the toggle pipeline share exactly one
/// instance of this class. Thread-safe: <see cref="Publish"/> replaces an immutable snapshot behind a single volatile
/// field; <see cref="List"/>/<see cref="Read"/> read whatever snapshot is current. Never throws.
/// </summary>
public sealed class DistroInstrumentationEditorSource
{
    /// <summary>
    /// The prefix of every virtual home name this class produces: <c>HomeNamePrefix + setName + "&gt;"</c>. Starts and the
    /// full name ends with characters ('&lt;', '&gt;') that are invalid in a Windows file name, so a virtual name can never
    /// be produced by a real directory listing.
    /// </summary>
    public const string HomeNamePrefix = "<instrumentation-editor:";

    private const string HomeNameSuffix = ">";

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

    private volatile Snapshot _snapshot = Snapshot.Empty;
    private volatile Func<TimeSpan, bool> _applyTrigger;

    /// <summary>
    /// Full replace of every published set. Entries whose value is null, empty, or whitespace-only
    /// (<see cref="string.IsNullOrWhiteSpace"/>) are dropped -- an empty set is a removal, not an edit. The remaining sets
    /// are listed in <see cref="List"/> ordered by set name (ordinal), for a stable listing across calls with the same
    /// sets. A null <paramref name="sets"/> clears every set. Never throws.
    /// </summary>
    public void Publish(IEnumerable<KeyValuePair<string, string>> sets)
    {
        _snapshot = Snapshot.From(sets);
    }

    /// <summary>
    /// One entry per currently published, non-empty set, ordered by set name (ordinal). <see cref="DistroXmlFileEntry.HomeName"/>
    /// and <see cref="DistroXmlFileEntry.Path"/> are both the set's virtual name; <see cref="DistroXmlFileEntry.LastWriteTimeUtc"/>
    /// is derived from the set's content hash (stable for unchanged content, different for different content, so a
    /// change-watcher diff over these entries is well-behaved); <see cref="DistroXmlFileEntry.Length"/> is the set's UTF-8
    /// byte length. Never throws.
    /// </summary>
    public IReadOnlyList<DistroXmlFileEntry> List() => _snapshot.Entries;

    /// <summary>
    /// The set's XML as UTF-8 bytes (no byte order mark), matching the mock collector's <c>encoding="utf-8"</c> string. A
    /// name that is not one of the current snapshot's virtual names (including null, or a name that was removed by a later
    /// <see cref="Publish"/>) returns a <see cref="DistroXmlFile"/> with null bytes and a read error; defensive, never
    /// throws.
    /// </summary>
    public DistroXmlFile Read(DistroXmlFileEntry entry)
    {
        var homeName = entry?.HomeName;
        if (homeName != null && _snapshot.ContentByHomeName.TryGetValue(homeName, out var content))
        {
            return new DistroXmlFile(homeName, entry.Path, Utf8NoBom.GetBytes(content), null);
        }

        return new DistroXmlFile(homeName, entry?.Path, null, "The instrumentation editor set is no longer published.");
    }

    /// <summary>
    /// Wires the apply trigger <see cref="ApplyAndWait"/> delegates to. Late-bound once by
    /// <c>DistroAgentManager.CreateXmlToggles</c>, after instrumentation start-up has set up the toggle pipeline. Never
    /// throws.
    /// </summary>
    public void SetApplyTrigger(Func<TimeSpan, bool> trigger)
    {
        _applyTrigger = trigger;
    }

    /// <summary>
    /// Asks the wired apply trigger to re-apply instrumentation and waits up to <paramref name="timeout"/>, returning what
    /// it returns. Before a trigger is wired (an editor update arrived before instrumentation start-up finished), logs an
    /// Info explaining that the published snapshot will be picked up at start-up instead, and returns false; the published
    /// snapshot is not lost -- <see cref="List"/> already reflects it, and <c>ApplyAtStartup</c> reads it like any other
    /// source. A trigger that throws counts as a failed apply (returns false). Never throws.
    /// </summary>
    public bool ApplyAndWait(TimeSpan timeout)
    {
        var trigger = _applyTrigger;
        if (trigger == null)
        {
            TryLog(() => Log.Info("OTel distro mode: custom instrumentation editor update received before instrumentation start-up; it will be applied at start-up."));
            return false;
        }

        try
        {
            return trigger(timeout);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
            // Logging must never reach the caller (OTel start-up, the native seam, or the collector callback).
        }
    }

    // Immutable: a new one is built whole by Publish and swapped in behind the volatile field, so List/Read never see a
    // partially-updated state.
    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new Snapshot(new DistroXmlFileEntry[0], new Dictionary<string, string>(StringComparer.Ordinal));

        public IReadOnlyList<DistroXmlFileEntry> Entries { get; }

        public IReadOnlyDictionary<string, string> ContentByHomeName { get; }

        private Snapshot(IReadOnlyList<DistroXmlFileEntry> entries, IReadOnlyDictionary<string, string> contentByHomeName)
        {
            Entries = entries;
            ContentByHomeName = contentByHomeName;
        }

        public static Snapshot From(IEnumerable<KeyValuePair<string, string>> sets)
        {
            if (sets == null)
            {
                return Empty;
            }

            var names = new List<string>();
            var contentByHomeName = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var set in sets)
            {
                if (string.IsNullOrWhiteSpace(set.Value))
                {
                    continue;
                }

                var homeName = HomeNamePrefix + set.Key + HomeNameSuffix;
                if (contentByHomeName.ContainsKey(homeName))
                {
                    // A later duplicate set name in the same publish wins (full replace semantics), and still occupies
                    // its single sorted slot.
                    contentByHomeName[homeName] = set.Value;
                    continue;
                }

                names.Add(homeName);
                contentByHomeName.Add(homeName, set.Value);
            }

            names.Sort(StringComparer.Ordinal);

            var entries = new DistroXmlFileEntry[names.Count];
            for (var i = 0; i < names.Count; i++)
            {
                var homeName = names[i];
                var content = contentByHomeName[homeName];
                var hash = XmlContentHasher.Compute(content);
                entries[i] = new DistroXmlFileEntry(homeName, homeName, StampFor(hash), Utf8NoBom.GetByteCount(content));
            }

            return new Snapshot(entries, contentByHomeName);
        }

        // Maps a content hash to a deterministic, always-valid UTC timestamp: different content (almost always) gets a
        // different stamp, and the same content always gets the same one, which is all DistroXmlFileEntry.SameAs needs.
        private static DateTime StampFor(ulong hash)
        {
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var maxOffsetTicks = (ulong)(DateTime.MaxValue - epoch).Ticks;
            var offsetTicks = (long)(hash % maxOffsetTicks);
            return epoch.AddTicks(offsetTicks);
        }
    }
}
