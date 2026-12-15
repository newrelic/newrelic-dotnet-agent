// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NewRelic.Agent.Extensions.Logging;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// <see cref="INativeMethods"/> for OTel distro mode: turns <see cref="NewRelic.Agent.Core.Instrumentation.InstrumentationService"/>'s
/// <see cref="AddCustomInstrumentation"/>/<see cref="ApplyCustomInstrumentation"/> calls into a publish to a
/// <see cref="DistroInstrumentationEditorSource"/> plus a waitable apply, instead of a real native call. Every other
/// member behaves exactly like <see cref="NoOpNativeMethods"/> (distro mode starts no native profiler and no
/// <c>InstrumentationWatcher</c>, so those members are never meaningfully called); each one delegates to a shared
/// <see cref="NoOpNativeMethods"/> instance to keep that behavior in one place.
///
/// <c>InstrumentationService.ApplyInstrumentation</c> always re-adds every current entry of its instrumentation
/// store (including a cleared entry, which arrives as an empty-string value) before calling
/// <see cref="ApplyCustomInstrumentation"/>, so the buffer staged by <see cref="AddCustomInstrumentation"/> calls since
/// the previous apply is already the full, authoritative snapshot for this cycle -- not an incremental diff.
///
/// Thread-safety: <c>InstrumentationService</c> serializes every call into this type under its own
/// <c>_nativeMethodsLock</c>, so staging only ever happens from one thread at a time in practice; the buffer is still
/// guarded by a lock here defensively, since nothing in this type's own contract depends on that external lock.
/// </summary>
public sealed class DistroInstrumentationNativeMethods : INativeMethods
{
    /// <summary>
    /// How long <see cref="ApplyCustomInstrumentation"/> waits for the instrumentation pipeline to finish applying
    /// the published snapshot. Ample for one method's worth of ReJIT work.
    /// </summary>
    public static readonly TimeSpan EditorApplyTimeout = TimeSpan.FromSeconds(30);

    private readonly DistroInstrumentationEditorSource _editorSource;
    private readonly NoOpNativeMethods _noOp = new NoOpNativeMethods();
    private readonly object _bufferLock = new object();
    private Dictionary<string, string> _buffer = new Dictionary<string, string>();

    public DistroInstrumentationNativeMethods(DistroInstrumentationEditorSource editorSource)
    {
        _editorSource = editorSource;
    }

    public int AddCustomInstrumentation(string fileName, string xml)
    {
        lock (_bufferLock)
        {
            _buffer[fileName] = xml;
        }

        return 0;
    }

    public int ApplyCustomInstrumentation()
    {
        List<KeyValuePair<string, string>> sets;
        lock (_bufferLock)
        {
            sets = new List<KeyValuePair<string, string>>(_buffer);
            _buffer = new Dictionary<string, string>();
        }

        try
        {
            _editorSource.Publish(sets);
            _editorSource.ApplyAndWait(EditorApplyTimeout);
        }
        catch (Exception ex)
        {
            TryLog(() => Log.Warn(ex, "OTel distro mode: applying custom instrumentation through the native-methods seam failed."));
        }

        return 0;
    }

    public void ReleaseProfile() => _noOp.ReleaseProfile();

    public int RequestFunctionNames(UIntPtr[] functionIds, int length, [Out] out IntPtr functionInfo) =>
        _noOp.RequestFunctionNames(functionIds, length, out functionInfo);

    public int RequestProfile([Out] out IntPtr snapshots, [Out] out int length) =>
        _noOp.RequestProfile(out snapshots, out length);

    public void ShutdownNativeThreadProfiler() => _noOp.ShutdownNativeThreadProfiler();

    public int InstrumentationRefresh() => _noOp.InstrumentationRefresh();

    public int ReloadConfiguration() => _noOp.ReloadConfiguration();

    public int ContinuousProfilerStart(int intervalMs) => _noOp.ContinuousProfilerStart(intervalMs);

    public int ContinuousProfilerStop() => _noOp.ContinuousProfilerStop();

    public int ContinuousProfilerReadThreadSamples(int len, byte[] buffer) => _noOp.ContinuousProfilerReadThreadSamples(len, buffer);

    public int ContinuousProfilerSetTraceContext(long traceIdHigh, long traceIdLow, long spanId) =>
        _noOp.ContinuousProfilerSetTraceContext(traceIdHigh, traceIdLow, spanId);

    public int ContinuousProfilerResetTraceContext() => _noOp.ContinuousProfilerResetTraceContext();

    public int ContinuousProfilerRetireSpans(long[] spanIds, int count) => _noOp.ContinuousProfilerRetireSpans(spanIds, count);

    public int ContinuousProfilerGetPendingPushCell([Out] out IntPtr cell) => _noOp.ContinuousProfilerGetPendingPushCell(out cell);

    public int ContinuousProfilerSetAgentWork() => _noOp.ContinuousProfilerSetAgentWork();

    public int ContinuousProfilerResetAgentWork() => _noOp.ContinuousProfilerResetAgentWork();

    public int ContinuousProfilerShutdown() => _noOp.ContinuousProfilerShutdown();

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
            // Logging must never reach the caller (InstrumentationService, holding its own lock).
        }
    }
}
