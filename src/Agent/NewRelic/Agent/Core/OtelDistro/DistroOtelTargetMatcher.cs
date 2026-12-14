// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The one place that decides whether an OTel built-in integration target (assembly, type, method, parameter type
/// names) is the same method as another target. Shared by <see cref="DistroOtelPrecedenceDiagnostics"/> (OTel-wins
/// reporting) and the plugin's <c>DistroOtelOwnership</c> (the <see cref="DistroXmlPrecedenceGate"/>'s OTel-ownership
/// check), so the two stay in lockstep: assembly simple name case-insensitive, type and method ordinal, and parameter
/// type names whitespace- and case-insensitive. A null candidate signature matches every overload (an NR/customer site
/// with no parameters attribute).
/// </summary>
public static class DistroOtelTargetMatcher
{
    /// <summary>
    /// True when the OTel target (<paramref name="otelAssembly"/>/<paramref name="otelType"/>/<paramref name="otelMethod"/>/
    /// <paramref name="otelSignature"/>) is the same method as the candidate target. Assembly compared case-insensitively
    /// (simple name), type and method ordinally, signatures by <see cref="SignaturesMatch"/>.
    /// </summary>
    public static bool Matches(
        string otelAssembly,
        string otelType,
        string otelMethod,
        IReadOnlyList<string> otelSignature,
        string candidateAssembly,
        string candidateType,
        string candidateMethod,
        IReadOnlyList<string> candidateSignature)
    {
        return AssemblyNamesEqual(otelAssembly, candidateAssembly)
            && string.Equals(otelType, candidateType, StringComparison.Ordinal)
            && string.Equals(otelMethod, candidateMethod, StringComparison.Ordinal)
            && SignaturesMatch(otelSignature, candidateSignature);
    }

    /// <summary>Assembly simple names compared case-insensitively.</summary>
    public static bool AssemblyNamesEqual(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the OTel signature matches the candidate's. A null <paramref name="candidateSignature"/> matches every
    /// overload (a site with no parameters attribute). Otherwise the counts must be equal and each parameter type name
    /// must match once whitespace is removed, case-insensitively. A null <paramref name="otelSignature"/> is treated as
    /// parameterless.
    /// </summary>
    public static bool SignaturesMatch(IReadOnlyList<string> otelSignature, IReadOnlyList<string> candidateSignature)
    {
        if (candidateSignature == null)
        {
            return true;
        }

        var otel = otelSignature ?? Array.Empty<string>();
        if (otel.Count != candidateSignature.Count)
        {
            return false;
        }

        for (var i = 0; i < otel.Count; i++)
        {
            if (!string.Equals(RemoveWhitespace(otel[i]), RemoveWhitespace(candidateSignature[i]), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Removes all whitespace from <paramref name="value"/>; null/empty returns empty.</summary>
    public static string RemoveWhitespace(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (!char.IsWhiteSpace(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
