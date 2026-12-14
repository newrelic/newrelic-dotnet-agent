// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// newrelic.config's <c>&lt;instrumentation&gt;&lt;rules&gt;</c> ignore list
/// (<see cref="NewRelic.Agent.Configuration.IConfiguration.IgnoredInstrumentation"/>, keys
/// <c>assemblyName</c> / <c>className</c> -- see <c>DefaultConfiguration.IgnoredInstrumentation</c>), matched the same
/// way agent mode's native ignore path does: <c>IgnoreInstrumentation::Matches</c> in
/// src/Agent/NewRelic/Profiler/Configuration/IgnoreInstrumentation.h compares the assembly name with
/// <c>Strings::AreEqualCaseInsensitive</c> (a match requires the assembly name to be equal, case-insensitively), and
/// then either the rule's class name is empty (matches every class in that assembly) or it compares the class name
/// the same case-insensitive way. Distro mode has no equivalent native path -- the profiler's rewrite-time ignore
/// list does not exist here -- so <see cref="DistroXmlEffectiveSet.Compute"/> applies this gate managed-side instead,
/// to both compiled shipped sites and customer run-time points.
/// </summary>
public sealed class DistroIgnoreRules
{
    /// <summary>No rules: <see cref="IsIgnored"/> is always false. Avoids allocating an entry list for the common no-rules case.</summary>
    public static readonly DistroIgnoreRules Empty = new DistroIgnoreRules(null);

    private readonly List<Entry> _entries;

    /// <summary>
    /// Builds the rule set from <see cref="NewRelic.Agent.Configuration.IConfiguration.IgnoredInstrumentation"/>.
    /// A null <paramref name="rules"/>, a null entry, or an entry with no (or empty) <c>assemblyName</c> is skipped --
    /// an ignore rule always names an assembly (the native parser requires it too). A missing or null
    /// <c>className</c> is treated as "match every class", exactly as an empty <c>className</c> is.
    /// </summary>
    public DistroIgnoreRules(IEnumerable<IDictionary<string, string>> rules)
    {
        if (rules == null)
        {
            _entries = null;
            return;
        }

        List<Entry> entries = null;
        foreach (var rule in rules)
        {
            if (rule == null || !rule.TryGetValue("assemblyName", out var assemblyName) || string.IsNullOrEmpty(assemblyName))
            {
                continue;
            }

            rule.TryGetValue("className", out var className);
            entries ??= new List<Entry>();
            entries.Add(new Entry(assemblyName, className ?? string.Empty));
        }

        _entries = entries;
    }

    /// <summary>
    /// True when <paramref name="assemblyName"/>/<paramref name="typeName"/> matches a rule: a rule's assembly name
    /// equals <paramref name="assemblyName"/> (ordinal, case-insensitive) and the rule's class name is empty (every
    /// class in that assembly) or equals <paramref name="typeName"/> (same comparison). False for a null or empty
    /// <paramref name="assemblyName"/> (never throws for a null <paramref name="typeName"/>) and whenever there are
    /// no rules.
    /// </summary>
    public bool IsIgnored(string assemblyName, string typeName)
    {
        if (_entries == null || string.IsNullOrEmpty(assemblyName))
        {
            return false;
        }

        foreach (var entry in _entries)
        {
            if (!string.Equals(entry.AssemblyName, assemblyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.ClassName.Length == 0 || string.Equals(entry.ClassName, typeName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private readonly struct Entry
    {
        public readonly string AssemblyName;
        public readonly string ClassName;

        public Entry(string assemblyName, string className)
        {
            AssemblyName = assemblyName;
            ClassName = className;
        }
    }
}
