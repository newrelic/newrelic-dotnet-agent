// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

// Linked into Core (see Core.csproj), which defines NR_OTELDISTRO_CORE; the generator build compiles the other branch.
#if NR_OTELDISTRO_CORE
namespace NewRelic.Agent.Core.OtelDistro.Xml;
#else
namespace NewRelic.OtelDistro.Generators;
#endif

/// <summary>
/// Mirrors the profiler's <c>xstoi</c> (Common/xplat.h), a thin wrapper over <c>std::stoi</c>, for the numeric
/// <c>&lt;tracerFactory&gt;</c> attributes (<c>transactionNamingPriority</c>, <c>level</c>) that
/// <see cref="TracerArgumentEncoder"/> and <see cref="InstrumentationXmlParser"/> fold into <c>tracerArguments</c>.
/// <c>std::stoi</c> skips leading whitespace, accepts one optional leading <c>+</c>/<c>-</c>, then consumes as many
/// leading decimal digits as are present and stops at the first character that isn't one -- so <c>"3abc"</c> parses
/// as <c>3</c>. It throws <c>std::invalid_argument</c> when no digits follow the optional sign at all (<c>""</c>,
/// <c>"abc"</c>, <c>"-"</c>) and <c>std::out_of_range</c> when the digits don't fit in a 32-bit <c>int</c>.
///
/// In the profiler both of those throws are caught by InstrumentationConfiguration.h's per-file try/catch
/// (lines 38-56) and discard the *entire instrumentation file*, not just the offending attribute -- there is no
/// equivalent of "drop one point" in agent mode. That file-level behavior has no analog in this encoder, which
/// handles one attribute of one already-accepted point at a time, so both error cases are mapped to a caller-chosen
/// fallback (0 by default) here instead of throwing. See <see cref="Parse"/>.
/// </summary>
public static class XstoiParser
{
    public static int Parse(string text, int fallback = 0)
    {
        if (string.IsNullOrEmpty(text))
        {
            return fallback;
        }

        var i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        var start = i;
        if (i < text.Length && (text[i] == '+' || text[i] == '-'))
        {
            i++;
        }

        var digitsStart = i;
        while (i < text.Length && text[i] >= '0' && text[i] <= '9')
        {
            i++;
        }

        if (i == digitsStart)
        {
            // No digits after the optional sign at all -- std::stoi's std::invalid_argument case.
            return fallback;
        }

        return int.TryParse(text.Substring(start, i - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            // The digits parsed but don't fit in a 32-bit int -- std::stoi's std::out_of_range case.
            : fallback;
    }
}
