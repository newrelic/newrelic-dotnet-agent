// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using NewRelic.Agent.Extensions.Logging;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Log lines and supportability counts of <see cref="DistroAttributeInstrumenter"/>. Attribute instrumentation runs from
/// the plugin's <c>AssemblyLoad</c> handler, usually before Core has started, when the logger may still be the no-op one,
/// so lines are held (bounded) until <see cref="SetLoggerReady"/> (Core start, by <see cref="DistroAgentManager"/>), as
/// <see cref="DistroMethodResolutionDiagnostics"/> does. Counts go through <see cref="DistroConfigMetrics"/>, which holds
/// them until connect. Lines are formatted with the invariant culture and logged as literal text. Never throws.
/// </summary>
public static class DistroAttributeDiagnostics
{
    public const string InstrumentedMetricName = "Supportability/Dotnet/OtelDistro/Attributes/Instrumented";
    public const string SkippedMetricName = "Supportability/Dotnet/OtelDistro/Attributes/Skipped";

    /// <summary>The most lines held before Core starts; later ones are counted and reported as dropped.</summary>
    public const int MaxHeldLines = 5000;

    private static readonly object Gate = new object();
    private static readonly List<KeyValuePair<Level, string>> Held = new List<KeyValuePair<Level, string>>();

    private static bool _loggerReady;
    private static int _dropped;

    /// <summary>The Info line per scanned assembly that has attributed methods.</summary>
    public static void ReportAssembly(string assembly, int instrumented, int skipped, string companions, double scanMs, double buildMs, double registerMs)
    {
        DistroConfigMetrics.Record(InstrumentedMetricName, instrumented);
        DistroConfigMetrics.Record(SkippedMetricName, skipped);
        Write(Level.Info, string.Format(
            CultureInfo.InvariantCulture,
            "OTel distro mode: attributes in {0}: {1} instrumented, {2} skipped, companion {3}, scan-ms={4:F1} build-ms={5:F1} register-ms={6:F1}",
            assembly, instrumented, skipped, companions, scanMs, buildMs, registerMs));
    }

    /// <summary>The Warn line per attributed method that is not instrumented (it is counted by <see cref="ReportAssembly"/>).</summary>
    public static void ReportMethodNotInstrumented(string typeName, string methodName, string[] parameterTypeNames, string reason)
    {
        Write(Level.Warn, "OTel distro mode: attribute method not instrumented: " + typeName + "." + methodName + "(" + string.Join(",", parameterTypeNames) + "): " + reason);
    }

    /// <summary>An attributed overload OTel's one definition for its printed signature covers together with another one.</summary>
    public static void ReportMethodSharedDefinition(string typeName, string methodName, string[] parameterTypeNames)
    {
        Write(Level.Info, "OTel distro mode: attribute method instrumented under a shared definition: " + typeName + "." + methodName + "(" + string.Join(",", parameterTypeNames) + "): another attributed overload prints the same signature");
    }

    public static void ReportNotScanned(string assembly, string reason)
    {
        Write(Level.Warn, "OTel distro mode: attributes in " + assembly + " not scanned: " + reason + ".");
    }

    /// <summary>
    /// The same line as <see cref="ReportNotScanned"/>, at Debug: for an assembly that cannot be scanned and does not
    /// reference <c>NewRelic.Api.Agent</c> (for example OTel's own byte-loaded Loader on .NET Framework, in every process).
    /// </summary>
    public static void ReportNotScannedUnlikelyAttributed(string assembly, string reason)
    {
        Write(Level.Debug, "OTel distro mode: attributes in " + assembly + " not scanned: " + reason + ".");
    }

    public static void ReportCompanionNotBuilt(string companion, string reason)
    {
        Write(Level.Warn, "OTel distro mode: attribute companion " + companion + " not built: " + reason + ".");
    }

    public static void ReportCompanionBuiltOnRequest(string companion, int on, int total)
    {
        Write(Level.Info, string.Format(CultureInfo.InvariantCulture, "OTel distro mode: attribute companion {0} built on request: {1} of {2} sites on.", companion, on, total));
    }

    public static void ReportCoordinatorUnavailable(string reason)
    {
        Write(Level.Warn, "OTel distro mode: attribute batch coordinator unavailable (" + reason + "); attribute companions are numbered in this AppDomain only from now on.");
    }

    public static void ReportSignerUnavailable(string reason)
    {
        Write(Level.Warn, "OTel distro mode: attribute companions are not strong-named (" + reason + "); strong-named callers cannot bind them.");
    }

    public static void ReportHandlerFailed(string reason)
    {
        Write(Level.Warn, "OTel distro mode: attribute instrumentation of an assembly failed: " + reason);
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
            Emit(Level.Warn, string.Format(CultureInfo.InvariantCulture, "OTel distro mode: {0} attribute diagnostic lines were dropped before the agent started.", dropped));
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
            if (level == Level.Warn)
            {
                Log.Warn("{0}", text);
            }
            else if (level == Level.Debug)
            {
                Log.Debug("{0}", text);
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
