// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

// Linked into Core (see Core.csproj), which defines NR_OTELDISTRO_CORE; the generator build compiles the other branch.
#if NR_OTELDISTRO_CORE
namespace NewRelic.Agent.Core.OtelDistro.Xml;
#else
namespace NewRelic.OtelDistro.Generators;
#endif

/// <summary>
/// Builds a <c>tracerArguments</c> value (the agent's <c>TracerFlags</c> bitset, see
/// <c>NewRelic.Agent.Core.Tracer.TracerFlags</c> and <c>TracerArgument</c>) for an OTel distro customer XML point, in
/// the same bit layout the native profiler packs for agent mode.
///
/// Step 0 findings (pinned, see also InstrumentationConfiguration.h:297,300,362-404):
/// - Transaction naming priority occupies bits 26..24 (<c>(xstoi(transactionNamingPriorityString) &amp; 0x7) &lt;&lt; 24</c>,
///   InstrumentationConfiguration.h:397-404), read back by <c>TracerArgument.GetTransactionNamingPriority</c> as
///   <c>(tracerArguments &gt;&gt; 24) &amp; 0x7</c>.
/// - The <c>level</c> attribute occupies bits 18..16 (<c>(xstoi(levelString) &amp; 0x7) &lt;&lt; 16</c>,
///   InstrumentationConfiguration.h:362-368) -- it IS packed by the native profiler in agent mode, not a dead
///   attribute. No managed consumer (searched all of <c>Agent/Core</c>) reads bits 18..16 back out of
///   <c>tracerArguments</c> today -- only the transaction-naming-priority and flag bits above bit 19 are consumed on
///   the managed side -- but <see cref="Encode"/> still folds it: the goal here is a <c>tracerArguments</c> value
///   that is bit-for-bit what agent mode would have produced for the same XML, not only the subset the managed side
///   currently reads. A later managed reader (if one is ever added) then needs no change to this encoder.
/// - Both attributes are parsed with <see cref="XstoiParser"/>, mirroring the profiler's <c>xstoi</c>
///   (<c>std::stoi</c>): a leading-digit parse ("3abc" -&gt; 3) that defaults to 0 on anything with no leading digits
///   at all, rather than the profiler's throw-and-drop-the-whole-file behavior, which has no analog in this
///   point-at-a-time encoder.
/// </summary>
public static class TracerArgumentEncoder
{
    /// <param name="baseFlags">Flag bits already computed for the point (metric type, suppress-recursive-calls, etc.).</param>
    /// <param name="transactionNamingPriority">0..7 (already parsed and clamped by the caller); 0 means "no priority".</param>
    /// <param name="level">Raw <c>&lt;tracerFactory level="..."&gt;</c> text, or null/empty when the attribute is absent
    /// (absent means no level bits are set at all, matching InstrumentationConfiguration.h:363's
    /// <c>if (!levelString.empty())</c> guard).</param>
    public static uint Encode(uint baseFlags, int transactionNamingPriority, string level)
    {
        var result = baseFlags | (((uint)transactionNamingPriority & 0x7) << 24);

        if (!string.IsNullOrEmpty(level))
        {
            result |= ((uint)XstoiParser.Parse(level) & 0x7) << 16;
        }

        return result;
    }
}
