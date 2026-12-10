// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using NewRelic.Agent.Core.ContinuousProfiling;
using NUnit.Framework;

namespace NewRelic.Agent.Core.UnitTest.ContinuousProfiling;

[TestFixture]
public class ManagedThreadSampleTests
{
    [Test]
    public void Constructor_assigns_all_properties()
    {
        var frames = new List<string> { "Leaf", "Root" };

        var sample = new ManagedThreadSample("ThreadName", 42, 1, 2, 3, frames, true);

        Assert.Multiple(() =>
        {
            Assert.That(sample.ThreadName, Is.EqualTo("ThreadName"));
            Assert.That(sample.OsThreadId, Is.EqualTo(42));
            Assert.That(sample.TraceIdHigh, Is.EqualTo(1));
            Assert.That(sample.TraceIdLow, Is.EqualTo(2));
            Assert.That(sample.SpanId, Is.EqualTo(3));
            Assert.That(sample.Frames, Is.SameAs(frames));
            Assert.That(sample.IsAgentWork, Is.True);
        });
    }

    [Test]
    public void CaptureTimeMs_is_assigned_and_defaults_to_zero()
    {
        var withTime = new ManagedThreadSample("ThreadName", 1, 0, 0, 0, new List<string>(), false, null, 1234);
        var withoutTime = new ManagedThreadSample("ThreadName", 1, 0, 0, 0, new List<string>());

        Assert.Multiple(() =>
        {
            Assert.That(withTime.CaptureTimeMs, Is.EqualTo(1234));
            Assert.That(withoutTime.CaptureTimeMs, Is.EqualTo(0));
        });
    }

    [Test]
    public void IsAgentWork_defaults_to_false_when_not_specified()
    {
        var sample = new ManagedThreadSample("ThreadName", 1, 0, 0, 0, new List<string>());

        Assert.That(sample.IsAgentWork, Is.False);
    }

    [Test]
    public void Constructor_defaults_cpu_delta_nanos_to_minus_one()
    {
        var sample = new ManagedThreadSample("ThreadName", 1, 0, 0, 0, new List<string>());

        Assert.That(sample.Cpu.CpuDeltaNanos, Is.EqualTo(-1L));
    }

    [Test]
    public void Constructor_assigns_cpu_delta_nanos()
    {
        var sample = new ManagedThreadSample("ThreadName", 1, 0, 0, 0, new List<string>(), false, new ThreadCpuSample(2_500_000L, ThreadRunState.Unknown, 0));

        Assert.That(sample.Cpu.CpuDeltaNanos, Is.EqualTo(2_500_000L));
    }

    [Test]
    public void Constructor_defaults_run_state_to_unknown_and_thread_stamp_to_zero()
    {
        var sample = new ManagedThreadSample("ThreadName", 1, 0, 0, 0, new List<string>());

        Assert.Multiple(() =>
        {
            Assert.That(sample.Cpu.RunState, Is.EqualTo(ThreadRunState.Unknown));
            Assert.That(sample.Cpu.ThreadStamp, Is.EqualTo(0L));
        });
    }

    [Test]
    public void Constructor_assigns_run_state_and_thread_stamp()
    {
        var sample = new ManagedThreadSample("ThreadName", 1, 0, 0, 0, new List<string>(), false, new ThreadCpuSample(5L, ThreadRunState.Waiting, 987654321L));

        Assert.Multiple(() =>
        {
            Assert.That(sample.Cpu.CpuDeltaNanos, Is.EqualTo(5L));
            Assert.That(sample.Cpu.RunState, Is.EqualTo(ThreadRunState.Waiting));
            Assert.That(sample.Cpu.ThreadStamp, Is.EqualTo(987654321L));
        });
    }

    [Test]
    public void ThreadRunState_has_the_wire_values()
    {
        Assert.Multiple(() =>
        {
            Assert.That((byte)ThreadRunState.Unknown, Is.EqualTo(0));
            Assert.That((byte)ThreadRunState.Running, Is.EqualTo(1));
            Assert.That((byte)ThreadRunState.Waiting, Is.EqualTo(2));
        });
    }
}
