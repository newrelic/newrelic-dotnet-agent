// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroInstrumentationNativeMethodsTests
{
    private DistroInstrumentationEditorSource _editorSource;
    private DistroInstrumentationNativeMethods _nativeMethods;

    [SetUp]
    public void SetUp()
    {
        _editorSource = new DistroInstrumentationEditorSource();
        _nativeMethods = new DistroInstrumentationNativeMethods(_editorSource);
    }

    [Test]
    public void Add_ThenApply_PublishesFullSnapshotAndWaits()
    {
        TimeSpan? receivedTimeout = null;
        var triggerCalls = 0;
        _editorSource.SetApplyTrigger(timeout =>
        {
            triggerCalls++;
            receivedTimeout = timeout;
            return true;
        });

        var addResultA = _nativeMethods.AddCustomInstrumentation("a", "<extension/>");
        var addResultB = _nativeMethods.AddCustomInstrumentation("b", "<extension/>");
        var applyResult = _nativeMethods.ApplyCustomInstrumentation();

        var names = _editorSource.List().Select(e => e.HomeName).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(addResultA, Is.EqualTo(0));
            Assert.That(addResultB, Is.EqualTo(0));
            Assert.That(applyResult, Is.EqualTo(0));
            Assert.That(names, Is.EqualTo(new[]
            {
                DistroInstrumentationEditorSource.HomeNamePrefix + "a>",
                DistroInstrumentationEditorSource.HomeNamePrefix + "b>",
            }));
            Assert.That(triggerCalls, Is.EqualTo(1));
            Assert.That(receivedTimeout, Is.EqualTo(DistroInstrumentationNativeMethods.EditorApplyTimeout));
        });
    }

    [Test]
    public void Apply_ClearedSet_PublishesEmptyRemovedFromListing()
    {
        _editorSource.SetApplyTrigger(_ => true);

        _nativeMethods.AddCustomInstrumentation("a", string.Empty);
        _nativeMethods.ApplyCustomInstrumentation();

        Assert.That(_editorSource.List(), Is.Empty);
    }

    [Test]
    public void Apply_SecondCycle_ReplacesNotAccumulates()
    {
        _editorSource.SetApplyTrigger(_ => true);

        _nativeMethods.AddCustomInstrumentation("a", "<extension/>");
        _nativeMethods.ApplyCustomInstrumentation();

        Assert.That(_editorSource.List().Select(e => e.HomeName),
            Is.EqualTo(new[] { DistroInstrumentationEditorSource.HomeNamePrefix + "a>" }));

        _nativeMethods.AddCustomInstrumentation("b", "<extension/>");
        _nativeMethods.ApplyCustomInstrumentation();

        Assert.That(_editorSource.List().Select(e => e.HomeName),
            Is.EqualTo(new[] { DistroInstrumentationEditorSource.HomeNamePrefix + "b>" }));
    }

    [Test]
    public void Apply_NoAdds_PublishesEmptySnapshot()
    {
        _editorSource.SetApplyTrigger(_ => true);
        _editorSource.Publish(new[] { new System.Collections.Generic.KeyValuePair<string, string>("stale", "<extension/>") });

        var result = _nativeMethods.ApplyCustomInstrumentation();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(0));
            Assert.That(_editorSource.List(), Is.Empty);
        });
    }

    [Test]
    public void ApplyCustomInstrumentation_TriggerThrows_DoesNotThrowAndReturnsZero()
    {
        _editorSource.SetApplyTrigger(_ => throw new InvalidOperationException("boom"));
        _nativeMethods.AddCustomInstrumentation("a", "<extension/>");

        var result = 1;
        Assert.DoesNotThrow(() => result = _nativeMethods.ApplyCustomInstrumentation());
        Assert.That(result, Is.EqualTo(0));
    }

    [Test]
    public void ContinuousProfilerMembers_NoOpReturnZero()
    {
        Assert.Multiple(() =>
        {
            Assert.That(_nativeMethods.ContinuousProfilerStart(1000), Is.EqualTo(0));
            Assert.That(_nativeMethods.ContinuousProfilerStop(), Is.EqualTo(0));
            Assert.That(_nativeMethods.ContinuousProfilerReadThreadSamples(10, new byte[10]), Is.EqualTo(0));
            Assert.That(_nativeMethods.ContinuousProfilerSetTraceContext(1, 2, 3), Is.EqualTo(0));
            Assert.That(_nativeMethods.ContinuousProfilerResetTraceContext(), Is.EqualTo(0));
            Assert.That(_nativeMethods.ContinuousProfilerRetireSpans(new long[] { 1 }, 1), Is.EqualTo(0));
            Assert.That(_nativeMethods.ContinuousProfilerGetPendingPushCell(out var cell), Is.EqualTo(0));
            Assert.That(cell, Is.EqualTo(IntPtr.Zero));
            Assert.That(_nativeMethods.ContinuousProfilerSetAgentWork(), Is.EqualTo(0));
            Assert.That(_nativeMethods.ContinuousProfilerResetAgentWork(), Is.EqualTo(0));
            Assert.That(_nativeMethods.ContinuousProfilerShutdown(), Is.EqualTo(0));
        });
    }

    [Test]
    public void InstrumentationRefresh_ReturnsZero()
    {
        Assert.That(_nativeMethods.InstrumentationRefresh(), Is.EqualTo(0));
    }

    [Test]
    public void ReloadConfiguration_ReturnsZero()
    {
        Assert.That(_nativeMethods.ReloadConfiguration(), Is.EqualTo(0));
    }

    [Test]
    public void ThreadProfilerAndRequestMembers_NoOp()
    {
        Assert.Multiple(() =>
        {
            Assert.DoesNotThrow(() => _nativeMethods.ReleaseProfile());
            Assert.DoesNotThrow(() => _nativeMethods.ShutdownNativeThreadProfiler());
            Assert.That(_nativeMethods.RequestFunctionNames(new UIntPtr[0], 0, out var functionInfo), Is.EqualTo(0));
            Assert.That(functionInfo, Is.EqualTo(IntPtr.Zero));
            Assert.That(_nativeMethods.RequestProfile(out var snapshots, out var length), Is.EqualTo(0));
            Assert.That(snapshots, Is.EqualTo(IntPtr.Zero));
            Assert.That(length, Is.EqualTo(0));
        });
    }
}
