// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using NewRelic.Agent.Extensions.Logging;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Log lines and supportability counts of <see cref="DistroXmlRuntimeInstrumenter"/>. The instrumenter runs both from the
/// spike-02 XML watcher (after Core has started) and from the plugin's <c>AssemblyLoad</c> handler (which can fire before
/// Core's logger is ready), so lines are held (bounded) until <see cref="SetLoggerReady"/>, exactly as
/// <see cref="DistroAttributeDiagnostics"/> does. Counts go through <see cref="DistroConfigMetrics"/>, which holds them
/// until connect. Lines are formatted with the invariant culture and logged as literal text. Never throws.
/// </summary>
public static class DistroXmlRuntimeDiagnostics
{
    public const string AppliedMetricName = "Supportability/Dotnet/OtelDistro/CustomXml/Applied";
    public const string SuppressedMetricName = "Supportability/Dotnet/OtelDistro/CustomXml/Suppressed";
    public const string UnsupportedMetricName = "Supportability/Dotnet/OtelDistro/CustomXml/Unsupported";

    /// <summary>The most lines held before Core starts; later ones are counted and reported as dropped.</summary>
    public const int MaxHeldLines = 5000;

    private static readonly object Gate = new object();
    private static readonly List<KeyValuePair<Level, string>> Held = new List<KeyValuePair<Level, string>>();

    private static bool _loggerReady;
    private static int _dropped;

    /// <summary>The Info summary of one apply pass (counts also go to supportability metrics).</summary>
    public static void ReportApplied(int added, int removed, int edited, int suppressed, int skipped)
    {
        DistroConfigMetrics.Record(AppliedMetricName, added);
        DistroConfigMetrics.Record(SuppressedMetricName, suppressed);
        DistroConfigMetrics.Record(UnsupportedMetricName, skipped);
        Write(Level.Info, string.Format(
            CultureInfo.InvariantCulture,
            "OTel distro mode: custom instrumentation applied: {0} added, {1} removed, {2} edited, {3} suppressed by precedence, {4} unsupported.",
            added, removed, edited, suppressed, skipped));
    }

    /// <summary>A customer point not applied because an NR shipped site or an OTel built-in integration already owns the method.</summary>
    public static void ReportPrecedenceSuppressed(string typeName, string methodName, string[] parameterTypeNames, string tracerFactoryName, string ownerKind, string ownerId)
    {
        Write(Level.Warn, "OTel distro mode: custom instrumentation point " + typeName + "." + methodName + "(" + string.Join(",", parameterTypeNames) + ") [" + tracerFactoryName + "] not applied: owned by " + ownerKind + " " + ownerId + ".");
    }

    /// <summary>A customer point that matched a real method the part-2 eligibility rules reject (generic, &gt; max parameters, ...).</summary>
    public static void ReportUnsupported(string typeName, string methodName, string[] parameterTypeNames, string reason)
    {
        Write(Level.Warn, "OTel distro mode: custom instrumentation point " + typeName + "." + methodName + "(" + string.Join(",", parameterTypeNames) + "): " + reason + ".");
    }

    /// <summary>Two customer points target the same method; one is kept (parameters-named first, then lowest point key) and the other ignored.</summary>
    public static void ReportTieDropped(string typeName, string methodName, string[] parameterTypeNames)
    {
        Write(Level.Warn, "OTel distro mode: custom instrumentation points collide on " + typeName + "." + methodName + "(" + string.Join(",", parameterTypeNames) + "): keeping one, ignoring the other.");
    }

    public static void ReportApplyFailed(string reason)
    {
        Write(Level.Warn, "OTel distro mode: applying custom instrumentation failed: " + reason);
    }

    public static void ReportAssemblyLoadFailed(string reason)
    {
        Write(Level.Warn, "OTel distro mode: resolving custom instrumentation on an assembly load failed: " + reason);
    }

    /// <summary><c>TypeName: message</c>, for reasons in log lines.</summary>
    public static string Describe(Exception exception) => exception.GetType().Name + ": " + exception.Message;

    /// <summary>
    /// Marks Core's logger ready (true: flushes the held lines, in order, and logs later ones directly) or not ready
    /// (false, at shutdown: later lines are held again). Never throws.
    /// </summary>
    public static void SetLoggerReady(bool ready)
    {
        KeyValuePair<Level, string>[] lines;
        int dropped;
        lock (Gate)
        {
            _loggerReady = ready;
            if (!ready)
            {
                return;
            }

            lines = Held.ToArray();
            dropped = _dropped;
            Held.Clear();
            _dropped = 0;
        }

        foreach (var line in lines)
        {
            Emit(line.Key, line.Value);
        }

        if (dropped > 0)
        {
            Emit(Level.Warn, string.Format(CultureInfo.InvariantCulture, "OTel distro mode: {0} custom instrumentation diagnostic lines were dropped before the agent started.", dropped));
        }
    }

    /// <summary>Test seam: forgets held lines and marks the logger not ready.</summary>
    public static void ResetForTesting()
    {
        lock (Gate)
        {
            _loggerReady = false;
            _dropped = 0;
            Held.Clear();
        }
    }

    private static void Write(Level level, string text)
    {
        lock (Gate)
        {
            if (!_loggerReady)
            {
                if (Held.Count < MaxHeldLines)
                {
                    Held.Add(new KeyValuePair<Level, string>(level, text));
                }
                else
                {
                    _dropped++;
                }

                return;
            }
        }

        Emit(level, text);
    }

    private static void Emit(Level level, string text)
    {
        try
        {
            // The text is preformatted and may contain braces (type names, exception messages): pass it as an argument.
            // Only Warn and Info lines are produced here (no Debug ones), so those are the only two levels emitted.
            if (level == Level.Warn)
            {
                Log.Warn("{0}", text);
            }
            else
            {
                Log.Info("{0}", text);
            }
        }
        catch (Exception)
        {
            // Diagnostics must never reach the AssemblyLoad handler, OTel start-up, or the app.
        }
    }
}
