// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NewRelic.Agent.Configuration;
using NewRelic.Agent.Core.AgentHealth;
using NewRelic.Agent.Core.ContinuousProfiling;
using NewRelic.Agent.Core.DataTransport;
using NewRelic.Agent.Core.DataTransport.ContinuousProfiling;
using NewRelic.Agent.Core.Events;
using NewRelic.Agent.Core.ThreadProfiling;
using NewRelic.Agent.Core.Time;
using NewRelic.Agent.Core.Utilities;
using NewRelic.Agent.Extensions.Logging;
using NUnit.Framework;
using Telerik.JustMock;
using ExportProfilesRequest = OpenTelemetry.Proto.Collector.Profiles.V1Development.ExportProfilesServiceRequest;

namespace NewRelic.Agent.Core.UnitTest.ContinuousProfiling;

[TestFixture]
public class ContinuousProfilingServiceTests
{
    private ISampleSource _source;
    private INativeContinuousProfiler _native;
    private IProfilesTransport _transport;
    private IScheduler _scheduler;
    private IAgentHealthReporter _health;
    private IConfiguration _config;
    private ContinuousProfilingService _service;

    [SetUp]
    public void SetUp()
    {
        _source = Mock.Create<ISampleSource>();
        _native = Mock.Create<INativeContinuousProfiler>();
        _transport = Mock.Create<IProfilesTransport>();
        _scheduler = Mock.Create<IScheduler>();
        _health = Mock.Create<IAgentHealthReporter>();
        _config = Mock.Create<IConfiguration>();

        // Send now returns bool; default to "accepted" so every existing Drain_tick_* test below keeps
        // exercising healthy-send behavior. Otherwise an unarranged mock returns false, which would trip
        // the send-failure backoff after two drains and pause native sampling mid-test.
        Mock.Arrange(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);

        _service = new ContinuousProfilingService(_source, _native, _transport, _scheduler, _health);

        // DrainOnce is gated on having connected -- put _service into the connected state so every
        // existing test below (none of which care about the pre-connect gate) keeps exercising
        // "already connected" behavior. The pre-connect gate itself is tested separately, against a
        // service instance that deliberately never receives this event.
        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });
    }

    [TearDown]
    public void TearDown()
    {
        _service.Dispose();
        // Reset the process-wide seam and the hot-path pre-filter so one test's enabled context can't leak
        // into another (Enable/Disable on the real service flips AnyEnabled).
        ContinuousProfilingContext.Instance = new ContinuousProfilingContext();
        ContinuousProfilingContext.AnyEnabled = false;
        // Log is a process-wide static facade; a test that installs a mock logger (the native-return-code
        // warning tests below) must not leak it into a later test. Reset to the inert default.
        Log.Initialize(new NoOpLogger());
    }

    private void ArrangeEnabled(int intervalMs = 10000, bool highSecurityModeEnabled = false)
    {
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(intervalMs);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => _config.HighSecurityModeEnabled).Returns(highSecurityModeEnabled);
        _service.OverrideConfigForTesting(_config);
    }

    [Test]
    public void Enabling_via_config_starts_the_drain_schedule()
    {
        ArrangeEnabled(10000);

        _service.StartIfEnabled();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(5000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void StartIfEnabled_logs_session_started_with_the_drain_poll_interval()
    {
        // The "Session started; sampling every {0} ms, draining every {1} ms." line reports the interval the
        // scheduler actually polls at (DrainPollIntervalMs: half the report interval), not the report interval.
        // The mock logger sees the unformatted template plus the raw args.
        var logger = Mock.Create<ILogger>();
        Log.Initialize(logger);
        ArrangeEnabled(10000);

        _service.StartIfEnabled(); // connected via SetUp -> logs the canonical line at start

        var drainPollIntervalMs = ContinuousProfilingService.DrainPollIntervalMs(10000);
        Assert.That(drainPollIntervalMs, Is.EqualTo(5000));
        Mock.Assert(() => logger.Info(
            Arg.Matches<string>(m => m.Contains("Session started; sampling every")),
            Arg.Matches<object[]>(a => a.Length == 2 && (int)a[0] == 10000 && (int)a[1] == 5000)), Occurs.Once());
    }

    [Test]
    public void The_drain_action_registered_with_the_scheduler_dispatches_DrainOnce_asynchronously_instead_of_running_it_inline()
    {
        // ArrangeEnabled: StartIfEnabled is a no-op (and never registers a drain action) against an
        // unarranged config mock, whose ContinuousProfilingEnabled defaults to false -- not called out in
        // the brief's literal test body, added here so the test actually reaches ExecuteEvery.
        ArrangeEnabled(10000);

        Action drainAction = null;
        Mock.Arrange(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()))
            .DoInstead((Action action, TimeSpan interval, TimeSpan? initialDelay, bool trackAsAgentWork) => drainAction = action);

        _service.StartIfEnabled();

        Assert.That(drainAction, Is.Not.Null);

        // Calling the registered action must return promptly even though DrainOnce itself would block on
        // _sampleSource.ReadBatch/_transport.Send -- proving it's dispatched, not invoked inline. Arrange a
        // slow ReadBatch to make an inline call observably hang if this regresses.
        var readBatchStarted = new ManualResetEventSlim(false);
        var releaseReadBatch = new ManualResetEventSlim(false);
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>()))
            .DoInstead(() => { readBatchStarted.Set(); releaseReadBatch.Wait(TimeSpan.FromSeconds(5)); })
            .Returns(0);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        drainAction();
        sw.Stop();

        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "the registered action must dispatch, not block, the calling thread");
        Assert.That(readBatchStarted.Wait(TimeSpan.FromSeconds(5)), Is.True, "the dispatched drain must actually run on some thread");

        releaseReadBatch.Set();
    }

    [Test]
    public void StartIfEnabled_when_disabled_does_not_schedule()
    {
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(_config);

        _service.StartIfEnabled();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StartIfEnabled_when_already_active_does_not_reschedule()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        _service.StartIfEnabled();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
    }

    [Test]
    public void Disabling_via_config_stops_the_drain_schedule()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);
        _service.ApplyConfigChange();

        Mock.Assert(() => _scheduler.StopExecuting(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan?>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void ApplyConfigChange_still_enabled_same_interval_does_not_restart()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        _service.ApplyConfigChange();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Mock.Assert(() => _scheduler.StopExecuting(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan?>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void ApplyConfigChange_interval_change_while_running_retunes()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var retuned = Mock.Create<IConfiguration>();
        Mock.Arrange(() => retuned.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => retuned.ContinuousProfilingSamplingIntervalMs).Returns(20000);
        Mock.Arrange(() => retuned.ApplicationNames).Returns(new[] { "MyApp" });
        _service.OverrideConfigForTesting(retuned);
        _service.ApplyConfigChange();

        Mock.Assert(() => _scheduler.StopExecuting(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan?>()), Occurs.Once());
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(10000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void StartFromCommand_with_cpu_starts_the_sampler_using_local_config_interval_by_default()
    {
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: null, cpuReportIntervalMs: null);

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.True);
            Assert.That(result.ActiveTypes, Is.EqualTo(new[] { "cpu" }));
            Assert.That(result.Exceptions, Is.Empty);
        });
    }

    [Test]
    public void StartFromCommand_cpu_report_interval_drives_the_drain_cadence_not_native_sampling_and_clamps()
    {
        // Cluster 3 (Major): cpu_report_interval is the coarse drain/report cadence, NOT the native sampling
        // cadence. With no sample_interval, native sampling falls back to the local config interval (10s); the
        // drain schedule uses cpu_report_interval, clamped up from 500ms to the 1000ms floor. The old collapse
        // (`cpuReportIntervalMs ?? sampleIntervalMs ?? config`) drove native sampling off cpu_report_interval,
        // so it would have called _native.Start(1000) -- this test fails against that.
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: null, cpuReportIntervalMs: 500);

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Mock.Assert(() => _native.Start(1000), Occurs.Never());
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(500), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.Multiple(() =>
        {
            Assert.That(result.SampleIntervalMs, Is.EqualTo(10000));
            Assert.That(result.CpuReportIntervalMs, Is.EqualTo(1000));
        });
    }

    [Test]
    public void StartFromCommand_uses_sample_interval_for_native_sampling_and_cpu_report_interval_for_the_drain_cadence()
    {
        // Cluster 3 (Major), the core invariant: the two independently-meaningful wire fields must not
        // collapse. sample_interval drives native sampling cadence (and the profile's period);
        // cpu_report_interval drives the managed drain/report schedule. The old
        // `cpuReportIntervalMs ?? sampleIntervalMs ?? config` collapse drove native sampling off the
        // report interval instead, silently under-sampling by orders of magnitude whenever the two
        // differed -- this test fails against that collapse (it would have called _native.Start(30000)).
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: 2000, cpuReportIntervalMs: 30000);

        Mock.Assert(() => _native.Start(2000), Occurs.Once());
        Mock.Assert(() => _native.Start(30000), Occurs.Never());
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(15000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(1000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Never());
        Assert.Multiple(() =>
        {
            Assert.That(result.SampleIntervalMs, Is.EqualTo(2000));
            Assert.That(result.CpuReportIntervalMs, Is.EqualTo(30000));
        });
    }

    [TestCase(2000, 30000, 1)]
    [TestCase(2000, 2000, 0)]
    [TestCase(30000, 2000, 0)]
    public void StartFromCommand_logs_at_finest_only_when_the_report_interval_exceeds_the_sample_interval(int sampleIntervalMs, int cpuReportIntervalMs, int expectedLogs)
    {
        // A report interval longer than the sample interval drops native sweeps between drains. That is
        // left to the caller, but it is surfaced at Finest so a thin profile can be explained from the log.
        var logger = Mock.Create<ILogger>();
        Log.Initialize(logger);
        ArrangeEnabled(10000);

        _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: sampleIntervalMs, cpuReportIntervalMs: cpuReportIntervalMs);

        Mock.Assert(() => logger.Finest(Arg.Matches<string>(m => m.Contains("exceeds sample interval")), Arg.IsAny<object[]>()), Occurs.Exactly(expectedLogs));
    }

    [Test]
    public void StartFromCommand_with_only_sample_interval_defaults_the_report_cadence_to_config_not_the_sample_interval()
    {
        // With cpu_report_interval absent, the report/drain cadence falls back to the local config interval
        // INDEPENDENTLY -- it must not inherit sample_interval. A fix that merely reordered the old collapse
        // (e.g. made report fall back to sample_interval) would still couple the two fields; this pins that
        // each field falls back on its own.
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: 2000, cpuReportIntervalMs: null);

        Mock.Assert(() => _native.Start(2000), Occurs.Once());
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(5000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.Multiple(() =>
        {
            Assert.That(result.SampleIntervalMs, Is.EqualTo(2000));
            Assert.That(result.CpuReportIntervalMs, Is.EqualTo(10000));
        });
    }

    [Test]
    public void StartFromCommand_while_already_active_is_an_idempotent_noop()
    {
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        var result = _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: null, cpuReportIntervalMs: 30000);

        // Already running -- a repeat start does not retune, per the spec's idempotent-no-op requirement.
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once());
        Assert.That(result.Exceptions, Is.Empty);
    }

    [Test]
    public void StartFromCommand_with_cpu_reports_the_native_start_failure_instead_of_swallowing_it()
    {
        // H5: a genuine runtime start failure must reach the command result's Exceptions, not just the
        // log -- StartFromCommand's caller (StartContinuousProfilerCommand) has no other way to learn
        // the command actually failed.
        Mock.Arrange(() => _native.Start(Arg.AnyInt)).Throws(new InvalidOperationException("boom"));
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "cpu" }, null, null);

        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.False);
            Assert.That(result.Exceptions["cpu"], Is.EqualTo("boom"));
        });
    }

    [Test]
    public void StartFromCommand_failure_leaves_the_cpu_bundle_command_owned_but_not_running()
    {
        // Known limitation (see PR description): ownership is claimed BEFORE RealizeCommandStartLocked
        // attempts the native start, and a failure there does not release it -- the type ends up
        // command-owned but not running, with no way back to config control except a matching stop
        // command. Pinned here so a later fix (rollback on failure) or an accidental regression of this
        // exact state is visible, not silent.
        Mock.Arrange(() => _native.Start(Arg.AnyInt)).Throws(new InvalidOperationException("boom"));
        ArrangeEnabled(10000);

        _service.StartFromCommand(new[] { "cpu" }, null, null);
        Assert.That(_service.IsActive, Is.False, "the failed native start must not report itself as active");

        // ApplyConfigChange's command-ownership guard is the observable proof: it refuses to touch a
        // command-owned type (see ApplyConfigChange), so a config-driven start attempt here must be
        // refused precisely because ownership survived the earlier failure -- if the failure had rolled
        // ownership back, this call would reach _native.Start a second time.
        _service.ApplyConfigChange();
        Mock.Assert(() => _native.Start(Arg.AnyInt), Occurs.Once(),
            "a config-driven start must be refused while the cpu bundle remains command-owned from the failed command start");

        // A matching stop command is still accepted cleanly, confirming the type really is command-owned
        // (StopFromCommand's own release path has nothing else to fail on for an unrecognized type).
        var stopResult = _service.StopFromCommand(new string[0]);
        Assert.That(stopResult.Exceptions, Is.Empty);
    }

    [Test]
    public void StartFromCommand_with_heap_reports_not_supported_and_does_not_start_anything()
    {
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "heap" }, null, null);

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.False);
            Assert.That(result.Exceptions["heap"], Is.EqualTo("not supported"));
        });
    }

    [Test]
    public void StartFromCommand_with_all_starts_cpu_and_reports_heap_as_not_supported()
    {
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "all" }, null, null);

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.Multiple(() =>
        {
            Assert.That(result.ActiveTypes, Is.EqualTo(new[] { "cpu" }));
            Assert.That(result.Exceptions["heap"], Is.EqualTo("not supported"));
        });
    }

    [Test]
    public void StartFromCommand_with_unknown_token_reports_it_as_not_supported()
    {
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "bogus" }, null, null);

        Assert.That(result.Exceptions["bogus"], Is.EqualTo("not supported"));
    }

    [Test]
    public void StartFromCommand_with_empty_include_is_a_query_that_changes_nothing()
    {
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(Array.Empty<string>(), null, null);

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
        Assert.That(result.ActiveTypes, Is.Empty);
    }

    [Test]
    public void StartFromCommand_with_cpu_under_high_security_mode_reports_not_supported_and_does_not_start_anything()
    {
        ArrangeEnabled(10000, highSecurityModeEnabled: true);

        var result = _service.StartFromCommand(new[] { "cpu" }, null, null);

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.False);
            Assert.That(result.Exceptions["cpu"], Is.EqualTo("not supported: high security mode enabled"));
        });
    }

    [Test]
    public void StartFromCommand_with_all_under_high_security_mode_reports_cpu_and_heap_as_not_supported()
    {
        ArrangeEnabled(10000, highSecurityModeEnabled: true);

        var result = _service.StartFromCommand(new[] { "all" }, null, null);

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.False);
            Assert.That(result.Exceptions["cpu"], Is.EqualTo("not supported: high security mode enabled"));
            Assert.That(result.Exceptions["heap"], Is.EqualTo("not supported"));
        });
    }

    [Test]
    public void StartFromCommand_under_high_security_mode_does_not_mark_cpu_command_controlled()
    {
        ArrangeEnabled(10000, highSecurityModeEnabled: true);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        // HSM lifted: a subsequent config-driven ApplyConfigChange must still be able to start -- the
        // rejected command start must not have claimed command ownership of cpu with nothing there to
        // release it.
        var reconfigured = Mock.Create<IConfiguration>();
        Mock.Arrange(() => reconfigured.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => reconfigured.ContinuousProfilingSamplingIntervalMs).Returns(10000);
        Mock.Arrange(() => reconfigured.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => reconfigured.HighSecurityModeEnabled).Returns(false);
        _service.OverrideConfigForTesting(reconfigured);
        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void StartFromCommand_deferred_behind_thread_profiling_actually_starts_once_it_finishes()
    {
        ArrangeEnabled(10000);

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        _service.ThreadProfilingStatus = tpStatus;

        Action retry = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => retry = action);

        var result = _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: null, cpuReportIntervalMs: 5000);

        // Deferred: no native start yet, but a retry was scheduled and command ownership was still claimed.
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
        Assert.That(result.Exceptions, Is.Empty);
        Assert.That(retry, Is.Not.Null);

        // Thread profiling finishes; firing the ACTUAL scheduled retry (not re-issuing the command) must
        // start CP -- going through ApplyConfigChange instead would no-op here because
        // _commandControlledTypes still holds "cpu" from the StartFromCommand call above (see H2). The
        // deferred retry must carry BOTH cadences through: native sampling at the config sample default
        // (10s, since sample_interval was absent), drain schedule at cpu_report_interval (5s).
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        retry.Invoke();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(2500), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void StartFromCommand_deferred_retry_is_a_noop_if_stop_command_released_ownership_first()
    {
        ArrangeEnabled(10000);

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        _service.ThreadProfilingStatus = tpStatus;

        Action retry = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => retry = action);

        _service.StartFromCommand(new[] { "cpu" }, null, null);

        // Operator changes their mind and stops before the deferred retry ever fires.
        _service.StopFromCommand(new[] { "cpu" });

        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        retry.Invoke();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StopFromCommand_with_cpu_stops_an_active_session()
    {
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        var result = _service.StopFromCommand(new[] { "cpu" });

        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.False);
            Assert.That(result.ActiveTypes, Is.Empty);
        });
    }

    [Test]
    public void StopFromCommand_while_not_active_is_an_idempotent_noop()
    {
        ArrangeEnabled(10000);

        var result = _service.StopFromCommand(new[] { "cpu" });

        Mock.Assert(() => _native.Stop(), Occurs.Never());
        Assert.That(result.Exceptions, Is.Empty);
    }

    [Test]
    public void StopFromCommand_with_empty_include_stops_the_active_session()
    {
        // M11: an empty/absent "include" on a stop command means "stop everything currently active or
        // command-controlled", not "nothing to stop" -- asymmetric with start, where an empty include is
        // a no-op query (see StartFromCommand_with_empty_include_is_a_query_that_changes_nothing).
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        var result = _service.StopFromCommand(Array.Empty<string>());

        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.False);
            Assert.That(result.ActiveTypes, Is.Empty);
            Assert.That(result.Exceptions, Is.Empty);
        });
    }

    [Test]
    public void StopFromCommand_with_empty_include_while_not_active_is_still_a_success_noop()
    {
        ArrangeEnabled(10000);

        var result = _service.StopFromCommand(Array.Empty<string>());

        Mock.Assert(() => _native.Stop(), Occurs.Never());
        Assert.That(result.Exceptions, Is.Empty);
    }

    [Test]
    public void A_stop_command_is_not_undone_by_a_subsequent_config_update_reporting_enabled()
    {
        // M10: an operator's stop_continuous_profiling command must survive the next
        // ConfigurationUpdatedEvent (e.g. a reconnect) as long as server-side config still says
        // enabled=true -- otherwise the very next reconciliation resurrects the session the operator
        // just explicitly stopped.
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        _service.StopFromCommand(new[] { "cpu" });
        Mock.Assert(() => _native.Stop(), Occurs.Once());

        // Config never changed -- ContinuousProfilingEnabled is still true -- yet the reconciliation
        // that a reconnect's ConfigurationUpdatedEvent triggers must not restart the stopped session.
        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void An_explicit_start_command_lifts_a_prior_stop_commands_suppression()
    {
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);
        _service.StopFromCommand(new[] { "cpu" });

        // The operator changes their mind again and explicitly restarts -- this must succeed and must
        // also clear the suppression a plain config update alone could not lift.
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Exactly(2));
        Assert.That(_service.IsActive, Is.True);

        _service.StopFromCommand(new[] { "cpu" });
        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Exactly(2));
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void A_command_started_session_is_immune_to_an_unrelated_config_update_until_explicitly_stopped()
    {
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        // Simulate an unrelated config-update event (e.g. a reconnect, or an SSC push for something else)
        // that would otherwise stop CP because local config still reports it disabled.
        var disabledConfig = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabledConfig.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabledConfig);
        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Stop(), Occurs.Never());
        Assert.That(_service.IsActive, Is.True);

        // An explicit stop command releases ownership; a subsequent config update can act again.
        _service.StopFromCommand(new[] { "cpu" });
        _service.ApplyConfigChange(); // config still says disabled -- this is now a legitimate no-op stop path, already stopped

        Mock.Assert(() => _native.Stop(), Occurs.Once());
    }

    [Test]
    public void StartLocked_starts_the_native_profiler_at_the_configured_interval()
    {
        ArrangeEnabled(10000);

        _service.StartIfEnabled();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
    }

    [Test]
    public void StartLocked_unwinds_to_inactive_when_the_native_start_throws()
    {
        // IsActive is armed before the native start so the thread-profiling guard sees it as early as
        // possible; a failed start must therefore unwind it, or nothing would ever start again.
        Mock.Arrange(() => _native.Start(Arg.AnyInt)).Throws(new InvalidOperationException("boom"));
        ArrangeEnabled(10000);

        _service.StartIfEnabled();

        Assert.That(_service.IsActive, Is.False);
        Mock.Assert(() => _native.Stop(), Occurs.Once());
    }

    [Test]
    public void StartLocked_unwinds_to_inactive_when_the_native_start_returns_a_nonzero_status()
    {
        // Cluster B (M3): before the CP native entry points carried an int status, a non-throwing native
        // failure -- an uninitialized profiler singleton, a null ICorProfilerInfo, or a caught
        // worker-thread creation failure -- returned void, so StartLocked armed _isActive, scheduled
        // drains, and reported success while native collected nothing forever (ReadBatch == 0 with no
        // signal; IsActive stuck true, permanently refusing thread profiling). With the ABI fixed,
        // StartLocked must treat a non-zero result IDENTICALLY to a thrown exception: log, unwind via
        // StopLocked, and do NOT arm the drain schedule. This test fails against the old void ABI (there
        // was no way to return a failure) and against a fix that only handled the thrown-exception path.
        Mock.Arrange(() => _native.Start(Arg.AnyInt)).Returns(unchecked((int)0x80004003)); // E_POINTER
        ArrangeEnabled(10000);

        _service.StartIfEnabled();

        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.False, "a non-zero native start must not leave the session armed");
            Mock.Assert(() => _native.Stop(), Occurs.Once());
            Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Never());
        });
    }

    [Test]
    public void StartLocked_failure_unwind_runs_outside_the_mutual_exclusion_gate()
    {
        // M4 (2026-09 review): the native-start failure path must call StopLocked OUTSIDE
        // ProfilingMutualExclusionGate.Acquire(). StopLocked can block for up to _drainShutdownWaitTimeout
        // (60s default) on an in-flight drain or a concurrent stop; holding the process-wide Gate across
        // that unwind would stall ThreadProfilingService.StartThreadProfilingSession -- which takes the
        // same Gate synchronously on the agent-command thread -- and the whole command batch behind it.
        // Prove the Gate is free while the unwind's _native.Stop() runs (against the old code, where the
        // catch called StopLocked while still holding the Gate, the probe below would time out).
        ArrangeEnabled(10000);
        Mock.Arrange(() => _native.Start(Arg.AnyInt)).Throws(new InvalidOperationException("boom"));

        var gateFreeDuringUnwind = false;
        Mock.Arrange(() => _native.Stop()).DoInstead(() =>
        {
            // StopLocked is executing now (it calls _native.Stop()). Contend for the Gate from another
            // thread: if StartLocked still held it across the unwind, this acquire would block until the
            // unwind returned rather than succeeding immediately.
            var acquired = false;
            var probe = new Thread(() =>
            {
                using (ProfilingMutualExclusionGate.Acquire())
                {
                    acquired = true;
                }
            }) { IsBackground = true };
            probe.Start();
            probe.Join(TimeSpan.FromSeconds(5));
            gateFreeDuringUnwind = acquired;
        });

        _service.StartIfEnabled();

        Assert.That(gateFreeDuringUnwind, Is.True, "StopLocked's failure unwind must not hold ProfilingMutualExclusionGate.Lock");
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StopLocked_stops_the_native_profiler()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);
        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Stop(), Occurs.Once());
    }

    [Test]
    public void StopLocked_logs_a_warning_when_native_stop_reports_failure_but_still_clears_liveness()
    {
        // Cluster 3 (Minor), ledger F4: the managed<->native liveness confirmation was asymmetric --
        // StartLocked checked and acted on the native Start() result, but StopLocked ignored the native
        // Stop() return code and cleared _isActive regardless. A non-zero Stop() means native sampling
        // (and its stop-the-world suspend) may still be live while ProfilingMutualExclusionGate/the thread
        // profiler read the managed flag as inactive. The actual concurrent-suspend outcome is backstopped
        // by the native SuspendMutex, so this is a liveness-REPORTING gap -- but the stale flag must not go
        // silently unobserved. The fix logs a Warn while still clearing the flag (a wedged Stop must not
        // block teardown). Fails against the old code, which never read Stop()'s result.
        var logger = Mock.Create<ILogger>();
        Log.Initialize(logger);

        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _native.Stop()).Returns(unchecked((int)0x80004005)); // E_FAIL

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);
        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Mock.Assert(() => logger.Warn(Arg.IsAny<string>(), Arg.IsAny<object[]>()), Occurs.AtLeastOnce());
        Assert.That(_service.IsActive, Is.False, "a non-zero native stop must still clear managed liveness state");
    }

    [Test]
    public void Dispose_logs_a_warning_when_native_shutdown_reports_failure()
    {
        // Cluster 3 (Minor), ledger F4: Dispose ignored the native Shutdown() return code the same way
        // StopLocked ignored Stop(). A non-zero Shutdown() means the native worker thread may not have
        // joined cleanly (only the destructor's safety-net join is left), and must be observed rather than
        // swallowed. Fails against the old code, which never read Shutdown()'s result.
        var logger = Mock.Create<ILogger>();
        Log.Initialize(logger);

        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _native.Shutdown()).Returns(unchecked((int)0x80004005)); // E_FAIL

        _service.Dispose();

        Mock.Assert(() => _native.Shutdown(), Occurs.AtLeastOnce());
        Mock.Assert(() => logger.Warn(Arg.IsAny<string>(), Arg.IsAny<object[]>()), Occurs.AtLeastOnce());
    }

    [Test]
    public void Retune_stops_then_restarts_the_native_profiler_at_the_new_interval()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var retuned = Mock.Create<IConfiguration>();
        Mock.Arrange(() => retuned.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => retuned.ContinuousProfilingSamplingIntervalMs).Returns(20000);
        Mock.Arrange(() => retuned.ApplicationNames).Returns(new[] { "MyApp" });
        _service.OverrideConfigForTesting(retuned);
        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Mock.Assert(() => _native.Start(20000), Occurs.Once());
    }

    [Test]
    public void A_service_constructed_while_disabled_can_still_be_live_enabled_later()
    {
        // Regression test: the factory now always constructs the service, even when continuous profiling
        // is disabled at startup. This mirrors that -- construction (via SetUp) plus a disabled config --
        // and proves the object still reacts to a later live config change, exactly as ApplyConfigChange
        // is invoked from OnConfigurationUpdated for every other config-reactive service.
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(_config);

        _service.StartIfEnabled();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);

        ArrangeEnabled(10000);
        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void ApplyConfigChange_enabling_from_disabled_starts()
    {
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(_config);
        _service.StartIfEnabled();
        Assert.That(_service.IsActive, Is.False);

        ArrangeEnabled(10000);
        _service.ApplyConfigChange();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(5000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void Drain_tick_with_no_data_does_not_send()
    {
        // Must start first: the drain buffer is now allocated lazily on session start, so an unstarted
        // service's DrainOnce short-circuits before ReadBatch (that gate is covered by its own test below).
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns(0);

        _service.DrainOnce();

        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never());
    }

    [Test]
    public void Drain_tick_with_negative_ReadBatch_return_does_not_send()
    {
        // Same `bytesRead <= 0` branch as the zero-return case above; a negative return from the native
        // read is a documented "nothing to drain" signal, not an error, and must be handled identically.
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns(-1);

        _service.DrainOnce();

        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never());
    }

    [Test]
    public void Drain_tick_with_data_parses_builds_and_sends()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var batch = OneSampleBatch("worker-1", 4242, 0x11, 0x22, 0x33, new[] { "A.B.Leaf()", "A.B.Root()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        _service.DrainOnce();

        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Once());
    }

    [Test]
    public void Drain_tick_with_data_reports_supportability_metric()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var batch = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "F()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        _service.DrainOnce();

        // Pin the exact counts: the batch carries one sample, so Samples must report 1 (not "any long"),
        // and Drain reports its default count of 1. Occurs.Once() also catches a duplicate report.
        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/Drain", 1), Occurs.Once());
        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/Samples", 1), Occurs.Once());
    }

    [Test]
    public void Drain_tick_with_a_failed_send_reports_the_error_metric_not_drain_or_samples()
    {
        // A dropped profile isn't a healthy drain -- Drain/Samples must not fire on a failed send, and the
        // failure should route to the same error metric the other defensive branches use.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();

        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/Error"), Occurs.Once());
        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/Drain"), Occurs.Never());
        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/Samples", Arg.IsAny<long>()), Occurs.Never());
    }

    [Test]
    public void Drain_tick_with_bytesRead_exceeding_buffer_length_is_discarded()
    {
        // Start first so the drain buffer is allocated (lazy since H2); otherwise DrainOnce short-circuits
        // before ReadBatch and the discard branch is never reached.
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) => dest.Length + 1);

        Assert.DoesNotThrow(() => _service.DrainOnce());
        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never());
    }

    [Test]
    public void Drain_tick_with_an_unknown_batch_version_reports_the_error_metric_and_sends_nothing()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        using var s = new MemoryStream();
        s.WriteByte(StartBatch); s.WriteByte(99); WriteLong(s, 123456789L); // unknown/future version
        s.WriteByte(EndBatch);
        var batch = s.ToArray();
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        _service.DrainOnce();

        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never());
        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/Error"), Occurs.Once());
    }

    [Test]
    public void Drain_tick_that_fills_the_entire_drain_buffer_reports_the_boundary_metric()
    {
        // Simulates native having filled (or exceeded, then been clamped by ReadBatch itself) the whole
        // managed buffer -- the tripwire for the two buffer-size constants drifting apart again.
        // Start first so the drain buffer is allocated (lazy since H2).
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) => dest.Length);

        _service.DrainOnce();

        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/DrainBufferBoundary"), Occurs.Once());
    }

    [Test]
    public void Drain_tick_with_a_small_batch_does_not_report_the_boundary_metric()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        ArrangeReadableBatch();

        _service.DrainOnce();

        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/DrainBufferBoundary"), Occurs.Never());
    }

    [Test]
    public void Drain_tick_never_throws_when_source_throws()
    {
        // Start first so the drain buffer is allocated (lazy since H2) and ReadBatch is actually reached.
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Throws(new InvalidOperationException("boom"));

        Assert.DoesNotThrow(() => _service.DrainOnce());
        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never());
    }

    [Test]
    public void Drain_tick_never_throws_when_transport_throws()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var batch = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "F()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });
        Mock.Arrange(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()))
            .Throws(new InvalidOperationException("send failed"));

        Assert.DoesNotThrow(() => _service.DrainOnce());
    }

    [Test]
    public void A_second_concurrent_DrainOnce_is_a_no_op_while_one_is_already_in_flight()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);

        var readCount = 0;
        var innerDrainRan = false;
        var batch = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "F()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            readCount++;
            // Simulate a second timer tick landing while this drain is still "in flight" -- the read
            // itself is the earliest point at which a real concurrent drain would already be racing
            // this one over _drainBuffer, so re-entering DrainOnce from here is the tightest simulation
            // available without a real second thread.
            if (readCount == 1)
            {
                service.DrainOnce();
                innerDrainRan = true;
            }
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        service.DrainOnce();

        Assert.That(innerDrainRan, Is.True, "the test setup itself should have triggered the nested call");
        Assert.That(readCount, Is.EqualTo(1), "the nested/concurrent DrainOnce must not have read the buffer a second time");
    }

    [Test]
    public void A_drain_whose_body_throws_still_releases_the_in_flight_guard_for_the_next_tick()
    {
        // The guard is released in a finally, and the CompareExchange that takes it is immediately
        // followed by that try -- so no throw anywhere in a drain can leak it. A leak would be permanent:
        // every later tick would lose the guard and no-op for the rest of the process's life.
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var readCount = 0;
        var batch = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "F()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            readCount++;
            if (readCount == 1)
                throw new InvalidOperationException("boom");

            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        _service.DrainOnce(); // throws inside the drain body; swallowed by DrainOnce's own catch
        _service.DrainOnce();

        Assert.That(readCount, Is.EqualTo(2), "the second tick must not have been skipped as 'a drain is already in flight'");
        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Once());
    }

    [Test]
    public void DrainOnce_releases_the_in_flight_guard_so_the_next_tick_is_not_skipped()
    {
        // The release (now Interlocked.Exchange, matching the acquire side's CompareExchange) must still
        // clear the guard back to "idle" so a normal, non-overlapping next tick is never mistaken for a
        // still-in-flight drain and skipped.
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        ArrangeReadableBatch();

        _service.DrainOnce();
        _service.DrainOnce();

        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(2));
    }

    #region H2 -- lazy drain-buffer allocation

    [Test]
    public void Drain_buffer_is_not_allocated_when_constructed_and_never_started()
    {
        // The multi-MB LOH drain buffer must not be allocated in the constructor: a process that never
        // enables continuous profiling (the default) should pay zero LOH for it.
        using var service = new ContinuousProfilingService(_source, _native, _transport, _scheduler, _health);

        Assert.That(service.IsDrainBufferAllocatedForTesting, Is.False);
    }

    [Test]
    public void Starting_a_session_allocates_a_drain_buffer_of_exactly_four_megabytes()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        Assert.That(_service.IsDrainBufferAllocatedForTesting, Is.True);

        // The array actually handed to the sample source must be the full 4 MB buffer, not a smaller one.
        byte[] captured = null;
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) => { captured = dest; return 0; });

        _service.DrainOnce();

        Assert.That(captured, Is.Not.Null, "the drain must have handed a buffer to ReadBatch");
        Assert.That(captured.Length, Is.EqualTo(4 * 1024 * 1024));
    }

    [Test]
    public void Stopping_a_session_releases_the_drain_buffer()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Assert.That(_service.IsDrainBufferAllocatedForTesting, Is.True);

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);
        _service.ApplyConfigChange();

        Assert.That(_service.IsDrainBufferAllocatedForTesting, Is.False, "the LOH buffer must be released on stop");
    }

    [Test]
    public void Stopping_then_starting_again_reallocates_the_buffer_and_a_drain_still_works()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);
        _service.ApplyConfigChange();
        Assert.That(_service.IsDrainBufferAllocatedForTesting, Is.False);

        // Re-enable: the buffer is reallocated and the drain path is live again end to end.
        ArrangeEnabled(10000);
        _service.ApplyConfigChange();
        Assert.That(_service.IsDrainBufferAllocatedForTesting, Is.True);

        ArrangeReadableBatch();
        _service.DrainOnce();

        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Once());
    }

    [Test]
    public void DrainOnce_with_no_buffer_allocated_returns_without_reading_and_without_throwing()
    {
        // _service is connected (SetUp) but never started, so the lazy buffer is null. DrainOnce must
        // short-circuit before ReadBatch rather than NullReferenceException on the buffer.
        Assert.That(_service.IsDrainBufferAllocatedForTesting, Is.False);

        Assert.DoesNotThrow(() => _service.DrainOnce());

        Mock.Assert(() => _source.ReadBatch(Arg.IsAny<byte[]>()), Occurs.Never(), "a drain with no buffer allocated must not read the native sample buffer");
    }

    [Test]
    public void A_retune_reallocates_the_buffer_and_the_drain_still_works_afterward()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        // A config-driven interval change stops and restarts native sampling (a retune), which frees and
        // reallocates the buffer.
        var retuned = Mock.Create<IConfiguration>();
        Mock.Arrange(() => retuned.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => retuned.ContinuousProfilingSamplingIntervalMs).Returns(20000);
        Mock.Arrange(() => retuned.ApplicationNames).Returns(new[] { "MyApp" });
        _service.OverrideConfigForTesting(retuned);
        _service.ApplyConfigChange();

        Assert.That(_service.IsDrainBufferAllocatedForTesting, Is.True);

        ArrangeReadableBatch();
        _service.DrainOnce();

        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Once());
    }

    #endregion

    [Test]
    public void StartIfEnabled_serializes_on_ProfilingMutualExclusionGate()
    {
        // Proves StartLocked's guard-check-and-arm sequence actually takes
        // ProfilingMutualExclusionGate.Acquire() -- the same lock ThreadProfilingService.
        // StartThreadProfilingSession takes -- rather than merely documenting the intent in a comment.
        ArrangeEnabled(10000);

        Task startTask;

        // Signaled by the background task the instant before it calls StartIfEnabled, so the assertion
        // below runs only after the worker is provably executing -- not while it may still be sitting
        // unscheduled in the ThreadPool queue (which would let the "did not complete" check pass without
        // the gate ever being contended).
        using var workerReachedStart = new ManualResetEventSlim(false);

        using (ProfilingMutualExclusionGate.Acquire())
        {
            startTask = Task.Run(() =>
            {
                workerReachedStart.Set();
                _service.StartIfEnabled();
            });

            Assert.That(workerReachedStart.Wait(5000), Is.True, "Background worker never started.");

            var completedWhileHeld = Task.WaitAny(new Task[] { startTask }, 200) == 0;
            Assert.That(completedWhileHeld, Is.False, "StartIfEnabled must block while the gate is held elsewhere.");
        }

        Assert.That(startTask.Wait(5000), Is.True, "StartIfEnabled must complete once the gate is released.");
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void StartIfEnabled_defers_when_thread_profiling_active()
    {
        ArrangeEnabled(10000);

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        _service.ThreadProfilingStatus = tpStatus;

        _service.StartIfEnabled();

        // Deferred: no recurring drain scheduled, not active, but a retry was scheduled.
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Never());
        Mock.Assert(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()), Occurs.AtLeast(1));
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StartIfEnabled_starts_when_thread_profiling_inactive()
    {
        ArrangeEnabled(10000);

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        _service.ThreadProfilingStatus = tpStatus;

        _service.StartIfEnabled();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(5000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void ApplyConfigChange_defers_start_when_thread_profiling_active()
    {
        ArrangeEnabled(10000);

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        _service.ThreadProfilingStatus = tpStatus;

        _service.ApplyConfigChange();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void Deferred_start_activates_once_thread_profiling_finishes()
    {
        ArrangeEnabled(10000);

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        _service.ThreadProfilingStatus = tpStatus;

        // First attempt defers (TP active) and schedules a retry.
        _service.StartIfEnabled();
        Assert.That(_service.IsActive, Is.False);

        // TP finishes; a retry now succeeds.
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        _service.StartIfEnabled();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(5000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void Dispose_stops_scheduled_drain_when_active()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        _service.Dispose();

        Mock.Assert(() => _scheduler.StopExecuting(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan?>()), Occurs.Once());
    }

    [Test]
    public void Dispose_shuts_down_the_native_profiler()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        _service.Dispose();

        Mock.Assert(() => _native.Shutdown(), Occurs.Once());
    }

    [Test]
    public void Dispose_shuts_down_the_native_profiler_even_when_never_started()
    {
        _service.Dispose();

        Mock.Assert(() => _native.Shutdown(), Occurs.Once());
    }

    [Test]
    public void Dispose_does_not_throw_when_native_shutdown_throws()
    {
        Mock.Arrange(() => _native.Shutdown()).Throws(new InvalidOperationException("boom"));

        Assert.DoesNotThrow(() => _service.Dispose());
    }

    [Test]
    public void Starting_enables_the_process_wide_trace_context()
    {
        ArrangeEnabled(10000);

        _service.StartIfEnabled();

        Assert.That(ContinuousProfilingContext.Instance.IsEnabled, Is.True);
    }

    [Test]
    public void Stopping_disables_the_process_wide_trace_context()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);
        _service.ApplyConfigChange();

        Assert.That(ContinuousProfilingContext.Instance.IsEnabled, Is.False);
    }

    [Test]
    public void Dispose_disables_the_process_wide_trace_context()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        _service.Dispose();

        Assert.That(ContinuousProfilingContext.Instance.IsEnabled, Is.False);
    }

    #region AgentConnectedEvent -- collector-endpoint resolution

    [Test]
    public void AgentConnected_updates_the_transport_to_the_collector_endpoint()
    {
        // A dedicated transport mock: _transport is shared with _service (already connected in SetUp),
        // whose own handler would also fire on this test's Publish call and double-count the assertion.
        var transport = Mock.Create<IProfilesTransport>();
        using var service = new ContinuousProfilingService(_source, _native, transport, _scheduler, _health);

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.eu01.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);

        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        Mock.Assert(() => transport.UpdateEndpoint("https://collector.eu01.nr-data.net/v1/profiles"), Occurs.Once());
    }

    [Test]
    public void AgentConnected_does_not_update_the_transport_when_connect_info_has_no_host()
    {
        // Dedicated transport mock -- see note above.
        var transport = Mock.Create<IProfilesTransport>();
        using var service = new ContinuousProfilingService(_source, _native, transport, _scheduler, _health);

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.Host).Returns(string.Empty);

        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        Mock.Assert(() => transport.UpdateEndpoint(Arg.IsAny<string>()), Occurs.Never());
    }

    [Test]
    public void DrainOnce_before_the_agent_has_connected_drops_without_reading_the_native_buffer()
    {
        // A fresh, never-connected instance -- distinct from _service (SetUp already connects it) --
        // so this proves the pre-connect gate, not just "nothing to drain."
        using var service = new ContinuousProfilingService(_source, _native, _transport, _scheduler, _health);

        service.DrainOnce();

        Mock.Assert(() => _source.ReadBatch(Arg.IsAny<byte[]>()), Occurs.Never());
        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never());
    }

    [Test]
    public void DrainOnce_after_Dispose_reads_nothing_and_ships_nothing()
    {
        // Regression test for the missing _disposed gate: AgentManager disposes CP before the container-
        // owned Scheduler, so a queued drain tick can fire after Dispose has already joined the native
        // worker thread. Without the gate it P/Invokes into a dead sampler and ships one last profile.
        var (service, transport) = NewConnectedService();
        EnableAndStart(service);
        ArrangeReadableBatch();

        service.Dispose();
        service.DrainOnce();

        Mock.Assert(() => _source.ReadBatch(Arg.IsAny<byte[]>()), Occurs.Never(), "a drain after Dispose must not touch the native sample buffer");
        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never(), "a drain after Dispose must not ship a profile");
    }

    [Test]
    public void AgentConnected_landing_after_Dispose_does_not_set_the_endpoint()
    {
        // Regression test for the missing _disposed gate in OnAgentConnected. Reproduces the exact race
        // window -- _disposed already set, but base.Dispose() hasn't yet removed the subscription -- by
        // publishing the connect from inside the mocked _native.Shutdown(), which Dispose calls after
        // setting _disposed and before unsubscribing. Without the gate this would set _isConnected and the
        // profiles endpoint on an already-disposed service, letting a queued drain ship a profile.
        var transport = Mock.Create<IProfilesTransport>();
        var service = new ContinuousProfilingService(_source, _native, transport, _scheduler, _health);

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        Mock.Arrange(() => _native.Shutdown()).DoInstead(() =>
            EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo }));

        service.Dispose();

        Mock.Assert(() => transport.UpdateEndpoint(Arg.IsAny<string>()), Occurs.Never(), "a connect landing after _disposed is set must not resolve/set the profiles endpoint");
    }

    [Test]
    public void A_reconnect_that_resolves_no_endpoint_clears_the_connected_state_so_drains_stop_posting()
    {
        // Cluster 3 (Minor): _isConnected gates DrainOnce doing real work. It used to be set true on the
        // first connect and NEVER reset. If a later reconnect's ProfilesEndpointResolver returned null (no
        // usable connection info), OnAgentConnected logged and returned WITHOUT updating the endpoint --
        // leaving _isConnected true and the transport pointed at the stale, previously-resolved endpoint, so
        // drains kept POSTing there. The flag must track the real resolution state: a reconnect that
        // resolves no endpoint clears _isConnected so drains pause instead of shipping to a dead endpoint.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);

        service.DrainOnce();
        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Once(), "precondition: the first connect resolved an endpoint, so a drain ships");

        // A reconnect arrives whose connection info yields no usable endpoint (null Host -> resolver returns null).
        var deadConnectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => deadConnectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => deadConnectionInfo.Host).Returns((string)null);
        Mock.Arrange(() => deadConnectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = deadConnectionInfo });

        service.DrainOnce();

        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Once(),
            "after a reconnect resolves no endpoint, _isConnected must be cleared so the drain drops instead of POSTing to the stale endpoint");
    }

    #endregion

    #region Native-sampling-gated-on-connect

    // A connected, enabled, started service built WITHOUT SetUp's auto-connect dependency: these tests need
    // to control the connect transition themselves, so they construct their own instance and never rely on
    // the SetUp-connected _service.
    private ContinuousProfilingService NewUnconnectedEnabledService(IProfilesTransport transport, int intervalMs = 10000)
    {
        var service = new ContinuousProfilingService(_source, _native, transport, _scheduler, _health);
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(intervalMs);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => _config.ContinuousProfilingIncludeAgentCode).Returns(false);
        service.OverrideConfigForTesting(_config);
        return service;
    }

    private static void PublishConnect(string host = "collector.nr-data.net")
    {
        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns(host);
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });
    }

    private static void PublishDisconnect()
    {
        // A reconnect whose connection info yields no usable endpoint (null host -> resolver returns null).
        var deadConnectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => deadConnectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => deadConnectionInfo.Host).Returns((string)null);
        Mock.Arrange(() => deadConnectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = deadConnectionInfo });
    }

    [Test]
    public void StartIfEnabled_while_not_connected_defers_native_sampling_but_arms_the_drain_schedule()
    {
        // The core fix: a CP-enabled process that has not connected (bad license / air-gapped) must NOT run
        // the stop-the-world native sampler -- it would suspend the runtime every tick forever while every
        // drain is dropped. The session is still armed (drain schedule running) so sending begins the
        // instant we connect. IsActive reports false so the thread profiler's mutual-exclusion guard is free.
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);

        service.StartIfEnabled();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(5000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.That(service.IsActive, Is.False);
    }

    [Test]
    public void Connecting_after_a_deferred_start_begins_native_sampling()
    {
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);
        service.StartIfEnabled();
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());

        PublishConnect();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(service.IsActive, Is.True);
    }

    [Test]
    public void A_disconnect_while_sampling_pauses_native_on_the_next_drain_tick()
    {
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);
        PublishConnect();
        service.StartIfEnabled();
        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(service.IsActive, Is.True);

        PublishDisconnect();
        // Native must only be stopped from the drain thread (holds the _drainInFlight guard), so the pause
        // happens on the next tick, not synchronously in the connect handler.
        service.DrainOnce();

        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Mock.Assert(() => _source.ReadBatch(Arg.IsAny<byte[]>()), Occurs.Never(), "a disconnected drain must pause, not read the native buffer");
        Assert.That(service.IsActive, Is.False);
    }

    [Test]
    public void A_reconnect_after_a_disconnect_resumes_native_sampling()
    {
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);
        PublishConnect();
        service.StartIfEnabled();
        PublishDisconnect();
        service.DrainOnce(); // pauses native
        Assert.That(service.IsActive, Is.False);

        PublishConnect();

        // Started once initially, stopped on disconnect, started again on reconnect.
        Mock.Assert(() => _native.Start(10000), Occurs.Exactly(2));
        Assert.That(service.IsActive, Is.True);
    }

    [Test]
    public void Disposing_while_awaiting_connect_never_starts_native()
    {
        var transport = Mock.Create<IProfilesTransport>();
        var service = NewUnconnectedEnabledService(transport);
        service.StartIfEnabled(); // armed but deferred (not connected)

        Assert.DoesNotThrow(() => service.Dispose());

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
    }

    [Test]
    public void Disabling_via_config_while_awaiting_connect_stops_the_session_without_ever_starting_native()
    {
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);
        service.StartIfEnabled(); // armed but deferred (not connected)
        Assert.That(service.IsActive, Is.False);

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        service.OverrideConfigForTesting(disabled);
        service.ApplyConfigChange();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Mock.Assert(() => _scheduler.StopExecuting(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan?>()), Occurs.Once());
        Assert.That(service.IsActive, Is.False);

        // After the stop cleared the awaiting-connect state, a later connect must not resurrect native.
        PublishConnect();
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
    }

    [Test]
    public void A_backoff_probe_that_fires_while_disconnected_does_not_resume_native()
    {
        // Backoff only trips while connected and sampling. If the agent then disconnects, the pending backoff
        // probe must not restart the stop-the-world sampler while there is nowhere to send; it stays paused
        // until a reconnect resumes it.
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);
        PublishConnect();
        service.StartIfEnabled();
        Mock.Assert(() => _native.Start(10000), Occurs.Once());

        ArrangeReadableBatch();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        Action probe = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probe = action);

        service.DrainOnce(); // failure 1
        service.DrainOnce(); // failure 2 -> trips backoff, pauses native, schedules the probe
        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Assert.That(probe, Is.Not.Null);

        // Disconnect, THEN fire the probe: it must not resume native while disconnected.
        PublishDisconnect();
        probe.Invoke();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once(), "the backoff probe must not restart native sampling while the agent is disconnected");
    }

    [Test]
    public void DrainOnce_self_heals_a_missed_connect_wakeup_by_starting_native_when_connected_but_still_awaiting()
    {
        // Reproduce the connected-but-still-awaiting state (what a lost-wakeup leaves behind) deterministically:
        // a thread-profiling session is active when connect lands, so ResumeAfterConnect defers and leaves
        // _awaitingConnect set with native not started -- same observable state as a missed wakeup. Then clear
        // thread profiling and prove the next drain tick self-heals: it starts native and skips the drain.
        // Backed by a captured flag (not repeated Arrange calls -- re-arranging the same mock member does not
        // take precedence in JustMock Lite; the first registration wins). Thread profiling must be INACTIVE
        // at start time (so StartLocked arms the deferred session rather than deferring on thread-profiling
        // grounds) and ACTIVE only at connect time (so ResumeAfterConnect defers, leaving the session parked
        // connected-but-awaiting -- the same observable state a lost wakeup produces).
        var threadProfilingActive = false;
        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(() => threadProfilingActive);
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);
        service.ThreadProfilingStatus = tpStatus;

        service.StartIfEnabled(); // not connected, TP inactive -> arms deferred session, native not started
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());

        threadProfilingActive = true;
        PublishConnect();         // connects, but ResumeAfterConnect defers because thread profiling is active
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(service.IsActive, Is.False);

        threadProfilingActive = false; // thread profiling ends
        ArrangeReadableBatch();

        service.DrainOnce(); // self-heal: connected && awaiting -> start native, skip this tick

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Mock.Assert(() => _source.ReadBatch(Arg.IsAny<byte[]>()), Occurs.Never(), "the self-healing tick starts native and returns rather than draining");
        Assert.That(service.IsActive, Is.True);
    }

    [Test]
    public void Connecting_when_no_session_is_awaiting_is_a_harmless_no_op()
    {
        // OnAgentConnected now calls ResumeAfterConnect unconditionally (to close the lost-wakeup race). It
        // must be a no-op when nothing is awaiting connect: a reconnect to an already-running session must
        // not start native a second time.
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);
        PublishConnect();
        service.StartIfEnabled();
        Mock.Assert(() => _native.Start(10000), Occurs.Once());

        PublishConnect(); // reconnect while already running and not awaiting

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once(), "an unconditional ResumeAfterConnect must not restart an already-running session");
        Assert.That(service.IsActive, Is.True);
    }

    [Test]
    public void Repeated_drain_ticks_while_thread_profiling_defers_the_resume_keep_only_one_retry_pending()
    {
        // While thread profiling blocks the connect-resume, every self-healing drain tick (and the connect
        // itself) calls ResumeAfterConnect and gets DeferredThreadProfilingActive. Each deferral must NOT
        // schedule its own retry timer, or retry chains stack for the length of the TP session. At most one
        // retry stays pending; once TP ends, native starts.
        var threadProfilingActive = false;
        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(() => threadProfilingActive);
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);
        service.ThreadProfilingStatus = tpStatus;

        var retryCount = 0;
        // The connect-resume retry is scheduled at DeferredStartRetryInterval (15s); no other ExecuteOnce
        // fires in this test (no delay/duration/backoff configured).
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromSeconds(15)))
            .DoInstead(() => retryCount++);

        service.StartIfEnabled(); // not connected, TP inactive -> arms the deferred session
        threadProfilingActive = true;
        PublishConnect();         // connected, but resume defers (TP active) -> schedules one retry

        ArrangeReadableBatch();
        for (var i = 0; i < 5; i++)
            service.DrainOnce();  // each self-heal defers again, but must not schedule another retry

        Assert.That(retryCount, Is.EqualTo(1), "only one connect-resume retry may be pending regardless of how many ticks defer");

        threadProfilingActive = false;
        service.DrainOnce();      // self-heal now succeeds

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(service.IsActive, Is.True);
    }

    [Test]
    public void Deferred_session_logs_the_canonical_Session_started_line_on_first_connect_and_a_distinct_line_on_reconnect()
    {
        // The "Session started; sampling every N ms, draining every M ms." line is an integration/container
        // test contract. In the deferred-start flow (not connected at startup) it must fire at the first
        // native start -- i.e. on connect -- not at session-arm; and a later resume after a disconnect-pause
        // must log a DISTINCT line so tests counting session starts don't double-count. (Mock logger sees the
        // unformatted template; the real file logger formats {0}/{1} into the regex the tests match.)
        var logger = Mock.Create<ILogger>();
        Log.Initialize(logger);
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);

        service.StartIfEnabled(); // deferred: logs "Session armed", NOT the canonical line
        Mock.Assert(() => logger.Info(Arg.Matches<string>(m => m.Contains("Session started; sampling every")), Arg.IsAny<object[]>()), Occurs.Never());

        PublishConnect();         // first native start -> canonical "Session started"
        Mock.Assert(() => logger.Info(Arg.Matches<string>(m => m.Contains("Session started; sampling every")), Arg.IsAny<object[]>()), Occurs.Once());

        PublishDisconnect();
        service.DrainOnce();      // pause native
        PublishConnect();         // reconnect -> distinct "Resumed" line, NOT a second "Session started"

        Mock.Assert(() => logger.Info(Arg.Matches<string>(m => m.Contains("Session started; sampling every")), Arg.IsAny<object[]>()), Occurs.Once());
        Mock.Assert(() => logger.Info(Arg.Matches<string>(m => m.Contains("Resumed native sampling after reconnect")), Arg.IsAny<object[]>()), Occurs.Once());
    }

    [Test]
    public void Deferred_session_logs_session_started_with_the_drain_poll_interval_on_first_connect()
    {
        // Same contract as StartIfEnabled's line, via the ResumeAfterConnect path: {1} is the drain poll
        // interval (half the report interval), not the report interval.
        var logger = Mock.Create<ILogger>();
        Log.Initialize(logger);
        var transport = Mock.Create<IProfilesTransport>();
        using var service = NewUnconnectedEnabledService(transport);

        service.StartIfEnabled();
        PublishConnect();         // first native start -> canonical "Session started"

        Mock.Assert(() => logger.Info(
            Arg.Matches<string>(m => m.Contains("Session started; sampling every")),
            Arg.Matches<object[]>(a => a.Length == 2 && (int)a[0] == 10000 && (int)a[1] == 5000)), Occurs.Once());
    }

    #endregion

    #region Send-failure backoff

    // A dedicated (service, transport) pair per test, already connected: SetUp's blanket
    // `_transport.Send(...) => true` arrangement is a fixture-wide default these tests need to override
    // per call, and re-arranging the SAME shared mock in a test body does not take precedence over the
    // arrangement already registered in SetUp (empirically -- the earlier-registered match wins). A fresh
    // transport mock has no prior arrangement to compete with.
    private (ContinuousProfilingService Service, IProfilesTransport Transport) NewConnectedService()
    {
        var transport = Mock.Create<IProfilesTransport>();
        var service = new ContinuousProfilingService(_source, _native, transport, _scheduler, _health);

        // DrainOnce reads _configuration (ApplicationNames, ContinuousProfilingIncludeAgentCode) on its
        // way to Send. Without this, the service falls back to the real DefaultConfiguration.Instance
        // (unsafe outside the full agent harness) and DrainOnce's outer catch silently swallows the
        // resulting exception -- Send is never reached, and every test here would look like it passed
        // for the wrong reason (no failure ever recorded because no send ever happened).
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => _config.ContinuousProfilingIncludeAgentCode).Returns(false);
        service.OverrideConfigForTesting(_config);

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        return (service, transport);
    }

    private void ArrangeReadableBatch()
    {
        var batch = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "F()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });
    }

    private void EnableAndStart(ContinuousProfilingService service, int intervalMs = 10000)
    {
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(intervalMs);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        service.OverrideConfigForTesting(_config);
        service.StartIfEnabled();
    }

    [Test]
    public void One_send_failure_alone_does_not_trip_backoff()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service); // allocate the lazy drain buffer (H2) so the drain actually reaches Send
        ArrangeReadableBatch();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();

        Mock.Assert(() => _native.Stop(), Occurs.Never());
        Mock.Assert(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()), Occurs.Never());
    }

    [Test]
    public void Two_consecutive_send_failures_trip_backoff_at_the_first_step()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service); // allocate the lazy drain buffer (H2) so the drain actually reaches Send
        ArrangeReadableBatch();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce();

        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(2));
        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Mock.Assert(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromSeconds(15)), Occurs.Once());
    }

    [Test]
    public void A_thrown_send_exception_counts_as_a_failure()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service); // allocate the lazy drain buffer (H2) so the drain actually reaches Send
        ArrangeReadableBatch();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()))
            .Throws(new InvalidOperationException("send failed"));

        service.DrainOnce();
        service.DrainOnce();

        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Mock.Assert(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromSeconds(15)), Occurs.Once());
    }

    [Test]
    public void A_success_after_tripping_fully_resets_the_backoff_index()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;

        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(10000);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        service.OverrideConfigForTesting(_config);
        service.StartIfEnabled();

        ArrangeReadableBatch();

        Action probe = null;
        var delays = new List<TimeSpan>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => { probe = action; delays.Add(delay); });

        // First trip: two failures -> backs off at the first step (15s).
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);
        service.DrainOnce();
        service.DrainOnce();
        Assert.That(delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(15) }));

        // The probe fires: resumes sampling, clears the gate.
        probe.Invoke();

        // A single successful drain resets the failure/backoff state.
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        service.DrainOnce();

        // Two more failures should back off at the FIRST step again (15s), not an advanced one.
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);
        service.DrainOnce();
        service.DrainOnce();

        Assert.That(delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15) }));
    }

    [Test]
    public void DrainOnce_while_backoff_is_active_drops_without_reading_the_native_buffer()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service); // allocate the lazy drain buffer (H2) so the first two drains actually read

        var readCount = 0;
        var batch = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "F()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            readCount++;
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce(); // failure 1
        service.DrainOnce(); // failure 2 -> trips backoff
        Assert.That(readCount, Is.EqualTo(2));

        service.DrainOnce(); // gated -- must not touch the native buffer

        Assert.That(readCount, Is.EqualTo(2));
    }

    [Test]
    public void DrainOnce_skips_Send_when_every_sample_is_filtered_as_agent_code()
    {
        // ContinuousProfilingIncludeAgentCode:false (NewConnectedService's default) filters every sample
        // whose leaf frame is agent-owned. When that empties the whole batch, OtlpProfileBuilder still
        // returns a request with zero Profiles under its ScopeProfiles -- DrainOnce must not POST that (P8).
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);

        var batch = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "NewRelic.Agent.Core.SomeAgentMethod()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        service.DrainOnce();

        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never(), "an all-filtered batch must not be sent");
    }

    [Test]
    public void A_drain_that_outruns_a_stops_bounded_wait_does_not_send_an_empty_profile()
    {
        // StopLocked's finally zeroes _activeIntervalMs, so a drain that outran that stop's bounded wait
        // reaches the build step with no period. OtlpProfileBuilder emits no profiles at all without one,
        // so continuing would POST a payload carrying nothing -- and once a restart has cleared
        // _stopSignaled, OnSendResult scores that empty POST's HTTP outcome as a real send success or
        // failure in the backoff state machine.
        //
        // The stop is triggered from inside ReadBatch: that is exactly where a real drain sits while the
        // stopper's bounded wait for it expires, and re-entering on this one thread makes the interleaving
        // deterministic. A 50ms wait bound keeps the timeout it must hit cheap.
        var transport = Mock.Create<IProfilesTransport>();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        using var service = new ContinuousProfilingService(_source, _native, transport, _scheduler, _health, TimeSpan.FromMilliseconds(50));

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(10000);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => _config.ContinuousProfilingIncludeAgentCode).Returns(false);
        service.OverrideConfigForTesting(_config);
        service.StartIfEnabled();

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);

        var readCount = 0;
        var batch = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "F()" });
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            readCount++;
            // A config-disable stop lands while this drain is in flight. Its bounded wait is waiting on
            // this very drain, so it times out and tears the session down (interval zeroed, buffer
            // released) before ReadBatch below returns a real batch to the still-running drain.
            service.OverrideConfigForTesting(disabled);
            service.ApplyConfigChange();

            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        service.DrainOnce();

        Assert.That(readCount, Is.EqualTo(1), "precondition: the drain read a real batch");
        Assert.That(service.IsActive, Is.False, "precondition: the racing stop tore the session down while this drain was in flight");
        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never(),
            "a drain left with no sampling interval must be dropped, not POSTed as an empty profile whose outcome feeds the backoff state machine");
        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/Error"), Occurs.Never(),
            "the drain must have been dropped deliberately, not thrown out of the build step -- otherwise this test would pass for the wrong reason");
    }

    [Test]
    public void Repeated_trips_without_success_follow_the_full_backoff_sequence_and_clamp_at_the_cap()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        Action probe = null;
        var delays = new List<TimeSpan>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => { probe = action; delays.Add(delay); });
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        // No intervening success: the first trip needs the 2-failure grace (starting from _backoffIndex
        // == 0); every retrip after that needs only 1, since we're already in the failing regime (each
        // round's probe is invoked to resume sampling -- EndBackoffProbe deliberately leaves the index
        // alone, so the next round's trip continues the escalation instead of restarting it).
        service.DrainOnce();
        service.DrainOnce();
        probe.Invoke();

        for (var i = 0; i < 6; i++)
        {
            service.DrainOnce();
            probe.Invoke();
        }

        Assert.That(delays, Is.EqualTo(new[]
        {
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300),
            TimeSpan.FromSeconds(300),
        }));
    }

    [Test]
    public void A_single_failure_after_a_probe_retrips_immediately_without_a_fresh_grace_period()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        Action probe = null;
        var delays = new List<TimeSpan>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => { probe = action; delays.Add(delay); });
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // first trip needs the 2-failure grace
        probe.Invoke();

        service.DrainOnce(); // a single failure here must retrip immediately -- no fresh grace

        Assert.That(delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15) }));
    }

    [Test]
    public void Disabling_and_re_enabling_while_backing_off_clears_the_stuck_gate()
    {
        // Regression test: before the fix, a probe firing while disabled left _sendBackoffActive true
        // forever -- StartLocked had nothing to clear it, so re-enabling never resumed drains.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        Action probe = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probe = action);
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff, schedules a probe

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        service.OverrideConfigForTesting(disabled);
        service.ApplyConfigChange();
        Assert.That(service.IsActive, Is.False);

        // The pending probe fires while disabled -- must not resurrect anything.
        probe.Invoke();
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once(), "the probe must not resume native sampling while disabled");

        EnableAndStart(service);
        Assert.That(service.IsActive, Is.True);

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        service.DrainOnce();

        // 2 failures before disable + 1 recovery send after re-enable: without the fix, this last drain
        // would still be gated and Send would never reach a 3rd call.
        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(3));
    }

    [Test]
    public void EndBackoffProbe_resumes_native_sampling_at_the_active_interval_and_clears_the_gate()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service, 12345);
        ArrangeReadableBatch();

        Action probe = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probe = action);
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce();

        probe.Invoke();

        Mock.Assert(() => _native.Start(12345), Occurs.Exactly(2), "once from EnableAndStart, once from the probe resume");

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        service.DrainOnce();

        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(3), "the gate must be clear for this drain to reach Send");
    }

    [Test]
    public void A_backoff_probe_whose_native_resume_throws_reschedules_itself_instead_of_wedging_CP()
    {
        // Regression test: EndBackoffProbeIfCurrent is the ONLY path that clears _sendBackoffActive. If the
        // resume's _native.Start throws (a transient P/Invoke blip), an escaping exception would leave the
        // backoff gate stuck true forever with no further probe scheduled -- native stopped, every drain a
        // no-op, IsActive false until a config change. The probe must instead catch, reschedule a fresh
        // probe under the same generation, and recover once the transient failure clears.
        var (service, transport) = NewConnectedService();
        using var _ = service;

        // The resume's native start throws once (transient), then succeeds. Arranged BEFORE EnableAndStart so
        // its own initial start is counted too, and count invocations here rather than via Mock.Assert:
        // JustMock does not register a call whose DoInstead throws, so the throwing resume would be invisible
        // to an Occurs assertion.
        var resumeShouldThrow = false;
        var startCalls = 0;
        Mock.Arrange(() => _native.Start(Arg.IsAny<int>()))
            .DoInstead(() => { startCalls++; if (resumeShouldThrow) throw new InvalidOperationException("transient P/Invoke failure"); });

        EnableAndStart(service, 12345);
        ArrangeReadableBatch();

        var probes = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probes.Add(action));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff, schedules probe[0]
        Assert.That(probes, Has.Count.EqualTo(1), "the trip must schedule the first probe");

        // The probe fires but the native resume throws: it must NOT wedge -- a fresh probe is rescheduled and
        // the backoff gate stays armed.
        resumeShouldThrow = true;
        probes[0].Invoke();

        Assert.That(probes, Has.Count.EqualTo(2), "a failed resume must reschedule a fresh probe rather than abandoning recovery");
        Assert.That(service.IsActive, Is.False, "the backoff gate must stay armed after a failed resume, not clear on a throw");

        // The transient failure clears; firing the rescheduled probe resumes sampling and clears the gate.
        resumeShouldThrow = false;
        probes[1].Invoke();

        Assert.That(service.IsActive, Is.True, "CP must recover once the transient resume failure clears");
        Assert.That(startCalls, Is.EqualTo(3), "EnableAndStart + the throwing resume + the successful retry resume");

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        service.DrainOnce();
        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(3), "the gate must be clear for this drain to reach Send after recovery");
    }

    [Test]
    public void A_backoff_trip_whose_native_stop_throws_still_schedules_the_probe_that_clears_the_gate()
    {
        // Regression test (Cluster B, MAJOR): TripBackoffAndScheduleProbeLocked sets _sendBackoffActive=true
        // BEFORE the only operations that ever clear it (the generation bump + probe schedule). If
        // _native.Stop() -- a P/Invoke that can throw SEHException/AccessViolationException -- escaped,
        // DrainOnce's catch would swallow it, no probe would be scheduled, and backoff would latch true for
        // the process lifetime: every drain a no-op, IsActive false, native possibly still sampling. The
        // Stop() must be guarded so the probe is always scheduled and CP can still recover.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        // Native Stop throws on the backoff trip. Counted manually: JustMock does not register a call whose
        // DoInstead throws, so an Occurs assertion would not see it.
        var stopCalls = 0;
        Mock.Arrange(() => _native.Stop())
            .DoInstead(() => { stopCalls++; throw new InvalidOperationException("transient P/Invoke failure in Stop"); });

        var probes = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probes.Add(action));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // 2 failures -> trips backoff; _native.Stop() throws here

        Assert.That(stopCalls, Is.EqualTo(1), "the trip must have attempted to pause native sampling");
        Assert.That(probes, Has.Count.EqualTo(1), "the probe must still be scheduled even though _native.Stop() threw -- it is the only path that clears the gate");
        Assert.That(service.BackoffStateForTesting.SendBackoffActive, Is.True, "backoff is armed after the trip");
        Assert.That(service.IsActive, Is.False, "IsActive reports false while backing off");

        // The probe fires: the native resume succeeds and clears the gate -- the recovery path that a
        // swallowed Stop() throw would have permanently prevented.
        probes[0].Invoke();

        Assert.That(service.IsActive, Is.True, "CP must recover via the probe despite the earlier Stop() throw");
        Assert.That(service.BackoffStateForTesting.SendBackoffActive, Is.False, "the probe cleared the backoff gate");

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        service.DrainOnce();
        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(3), "the gate must be clear for this drain to reach Send after recovery");
    }

    [Test]
    public void A_backoff_trip_whose_native_stop_reports_failure_logs_a_warning_and_still_schedules_the_probe()
    {
        // Cluster 3 (Minor), ledger F4: TripBackoffAndScheduleProbeLocked pauses native sampling via
        // _native.Stop() before flipping IsActive false, but ignored a non-zero (non-throwing) Stop()
        // result -- so native could still be sampling as the visible flag went false, unobserved. The fix
        // logs a Warn on a non-zero result while still setting the flag and scheduling the resume probe (a
        // failed pause must not abandon recovery). Fails against the old code, which never read the result.
        var logger = Mock.Create<ILogger>();
        Log.Initialize(logger);

        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        Mock.Arrange(() => _native.Stop()).Returns(unchecked((int)0x80004005)); // E_FAIL, non-throwing

        var probes = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probes.Add(action));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // 2 failures -> trips backoff; _native.Stop() returns non-zero here

        Mock.Assert(() => logger.Warn(Arg.IsAny<string>(), Arg.IsAny<object[]>()), Occurs.AtLeastOnce());
        Assert.Multiple(() =>
        {
            Assert.That(probes, Has.Count.EqualTo(1), "the probe must still be scheduled after a non-zero native stop -- it is the only path that clears the gate");
            Assert.That(service.BackoffStateForTesting.SendBackoffActive, Is.True, "backoff is armed after the trip");
        });
    }

    [Test]
    public void Tripping_backoff_keeps_IsActive_true_until_native_sampling_has_actually_stopped()
    {
        // Cluster 3 (Minor), pause side of the invariant "native sampling running => IsActive true": the
        // backoff trip used to set _sendBackoffActive=true (which flips IsActive false) BEFORE calling
        // _native.Stop(). That opened a window where IsActive reported false while native was still
        // sampling, letting a start_profiler command acquire the free mutual-exclusion gate and run the
        // thread profiler concurrently with live CP sampling. The trip must stop native FIRST, then flip the
        // visible flag -- mirroring StartLocked (arm _isActive before native start) and StopLocked (clear
        // _isActive only after native stop). Observe IsActive from inside the _native.Stop() call: it must
        // still be true there (native not yet stopped), which fails against the old flag-before-stop order.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        bool? isActiveDuringTripStop = null;
        Mock.Arrange(() => _native.Stop()).DoInstead(() => isActiveDuringTripStop ??= service.IsActive);

        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>())).DoNothing();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // 2 failures -> trips backoff; _native.Stop() runs here

        Assert.Multiple(() =>
        {
            Assert.That(isActiveDuringTripStop, Is.True,
                "IsActive must still report true while native sampling is being stopped -- the visible flag must not flip false until native has actually stopped");
            Assert.That(service.BackoffStateForTesting.SendBackoffActive, Is.True, "backoff is armed once the trip completes");
            Assert.That(service.IsActive, Is.False, "and IsActive reports false only after native sampling has stopped");
        });
    }

    [Test]
    public void A_reconnect_resume_whose_native_start_throws_retries_instead_of_latching_backoff()
    {
        // Regression test (Cluster B, MINOR): ResumeAfterReconnect's _native.Start (via TryResumeSamplingLocked)
        // was unguarded, unlike the identical call in EndBackoffProbeIfCurrent. A transient P/Invoke throw there
        // would leave _sendBackoffActive stuck true (this path clears it only on success), silently wedging CP.
        // The guard must catch, reschedule the reconnect resume, and recover once the transient failure clears.
        var (service, transport) = NewConnectedService();
        using var _ = service;

        var resumeShouldThrow = false;
        var startCalls = 0;
        Mock.Arrange(() => _native.Start(Arg.IsAny<int>()))
            .DoInstead(() => { startCalls++; if (resumeShouldThrow) throw new InvalidOperationException("transient P/Invoke failure in Start"); });

        EnableAndStart(service);
        ArrangeReadableBatch();

        var scheduled = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => scheduled.Add(action));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff, schedules the trip probe (scheduled[0])
        Assert.That(service.BackoffStateForTesting.SendBackoffActive, Is.True);

        // A reconnect lands while backing off; its resume's native start throws.
        resumeShouldThrow = true;
        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.eu01.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        Assert.That(service.BackoffStateForTesting.SendBackoffActive, Is.True, "a throwing reconnect resume must neither clear the gate nor latch it");
        Assert.That(scheduled, Has.Count.EqualTo(2), "the failed reconnect resume must reschedule itself (scheduled[1]) rather than abandoning recovery");

        // The transient failure clears; firing the rescheduled reconnect resume recovers CP.
        resumeShouldThrow = false;
        scheduled[1].Invoke();

        Assert.That(service.IsActive, Is.True, "CP must recover once the transient reconnect-resume failure clears");
        Assert.That(service.BackoffStateForTesting.SendBackoffActive, Is.False, "the successful reconnect resume cleared the gate");
    }

    [Test]
    public void IsActive_reports_false_while_backing_off_and_true_again_once_resumed()
    {
        // IsActive is consumed by ThreadProfilingService's mutual-exclusion guard (L6): while CP is
        // paused-and-probing after repeated send failures, native sampling is stopped, so IsActive
        // must report false so a start_profiler command isn't refused for the whole backoff window.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        Action probe = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probe = action);
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        Assert.That(service.IsActive, Is.True);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff, schedules a probe

        Assert.That(service.IsActive, Is.False, "backing off must report inactive to the thread-profiling guard");

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        probe.Invoke(); // resumes sampling

        Assert.That(service.IsActive, Is.True, "resuming after the probe must report active again");
    }

    [Test]
    public void A_probe_firing_after_dispose_does_not_resurrect_native_sampling()
    {
        // Regression test: AgentManager disposes the CP service before the container-owned Scheduler, so a
        // pending probe can fire after Dispose. It must see the post-Dispose state and stay stopped.
        var (service, transport) = NewConnectedService();
        EnableAndStart(service);
        ArrangeReadableBatch();

        Action probe = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probe = action);
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips, schedules the probe

        service.Dispose();

        probe.Invoke();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once(), "only the original EnableAndStart call; the post-Dispose probe must not resume sampling");
    }

    [Test]
    public void ApplyConfigChange_after_Dispose_does_not_resurrect_the_session()
    {
        var (service, _) = NewConnectedService();
        EnableAndStart(service);

        service.Dispose();

        // Simulate a deferred ApplyConfigChange landing after Dispose (e.g. the 15s thread-profiling
        // deferral, or a config-update event queued just before shutdown).
        service.ApplyConfigChange();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once(), "only from EnableAndStart; the post-Dispose config change must not restart native sampling");
        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once(), "the drain schedule must not be re-armed after Dispose");
        Assert.That(service.IsActive, Is.False);
        Assert.That(ContinuousProfilingContext.Instance.IsEnabled, Is.False, "the wrapper hot-path seam must stay disarmed after Dispose");
    }

    [Test]
    public void A_reconnect_while_backing_off_resumes_immediately_and_fully_resets_state()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);
        service.DrainOnce();
        service.DrainOnce(); // trips backoff

        // A reconnect arrives (e.g. a new redirect host) while still waiting out the backoff delay.
        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.eu01.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        Mock.Assert(() => transport.UpdateEndpoint("https://collector.eu01.nr-data.net/v1/profiles"), Occurs.Once());

        // Resumed immediately -- no need to wait for the scheduled probe.
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        service.DrainOnce();

        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(3), "2 failures + 1 recovery send, not gated waiting for the probe");
    }

    [Test]
    public void A_reconnect_racing_a_backoff_trip_cannot_leave_native_stopped_with_a_cleared_gate()
    {
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        // Trip backoff normally (2 failures).
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);
        service.DrainOnce();
        service.DrainOnce();
        Mock.Assert(() => _native.Stop(), Occurs.Once());

        // A reconnect arrives "concurrently" -- with the fix, this can only run before or after the
        // trip completes under the same lock, never in the middle of it.
        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        // Whatever order the lock serialized these in, native must be running again (resumed by the
        // reconnect, since it's the last state-changing event) -- not stopped with a cleared gate. Exactly
        // 2, not AtLeastOnce: EnableAndStart already called Start once, so AtLeastOnce would pass on the
        // fixture's own setup call even if the reconnect never resumed anything.
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Exactly(2), "once from EnableAndStart, once from the reconnect's resume");

        // And the drain path must still be live: a subsequent failure must be able to re-trip.
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);
        service.DrainOnce();
        service.DrainOnce();
        Mock.Assert(() => _native.Stop(), Occurs.Exactly(2)); // the original trip + this new one
    }

    [Test]
    public void A_reconnect_racing_a_still_in_grace_period_send_failure_updates_the_endpoint_but_cannot_resume_nothing()
    {
        // Regression test for the "underlying (rare) non-atomic-counter race" flagged but not fixed
        // during the 2026-07-27 opus backoff review (#6): a reconnect (-> OnAgentConnected's
        // _sendBackoffActive check -> ResumeAfterReconnect, under _lifecycleLock) landing on another
        // thread while THIS drain's Send() is still executing (Send runs deliberately outside
        // _lifecycleLock -- OnSendResult only takes it after Send returns) is the tightest realistic
        // interleaving between the two. Both failures here land inside the 2-failure grace period, so
        // _sendBackoffActive is still false at the moment each nested reconnect checks it -- the resume
        // path is correctly skipped both times -- but the reconnect's own bookkeeping (endpoint update)
        // must still land, and the concurrent failure counting must still land exactly, with nothing
        // corrupted by the interleaving.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);

        // A failing send whose completion races a reconnect landing before this drain's OnSendResult
        // acquires _lifecycleLock -- simulating the reconnect's scheduler thread interleaving between
        // Send() returning and OnSendResult running, which is exactly the window Send()'s deliberate
        // placement outside the lock leaves open.
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()))
            .Returns(() =>
            {
                EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });
                return false;
            });

        service.DrainOnce(); // 1st failure -- inside grace, no trip
        service.DrainOnce(); // 2nd failure -- grace consumed, trips backoff

        Assert.That(service.BackoffStateForTesting, Is.EqualTo((SendBackoffActive: true, ConsecutiveSendFailures: 0, BackoffIndex: 1, BackoffGeneration: 2)),
            "two grace-period failures must still trip backoff exactly as if the racing reconnects had never landed");
        Mock.Assert(() => transport.UpdateEndpoint(Arg.IsAny<string>()), Occurs.Exactly(3), "NewConnectedService's own connect plus both racing reconnects must still resolve/apply the endpoint update");
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once(), "only EnableAndStart's own Start -- neither racing reconnect saw backoff active, so neither may have resumed");
        Mock.Assert(() => _native.Stop(), Occurs.Once());
        Assert.That(service.IsActive, Is.False);
    }

    [Test]
    public void A_reconnect_landing_while_backoff_is_active_resumes_cleanly_and_the_drain_path_can_re_trip()
    {
        // Companion to the grace-period race above: once backoff IS active, a reconnect's lock-free
        // _sendBackoffActive check in OnAgentConnected does find it true, so this is the one interleaving
        // that actually drives ResumeAfterReconnect's resume path. Assert the concrete post-resume state
        // (not just "didn't throw"), then prove the drain path is genuinely usable afterward by re-tripping
        // it and asserting the new concrete state too.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);
        service.DrainOnce(); // 1st failure -- inside grace, no trip
        service.DrainOnce(); // 2nd failure -- grace consumed, trips backoff

        Assert.That(service.BackoffStateForTesting, Is.EqualTo((SendBackoffActive: true, ConsecutiveSendFailures: 0, BackoffIndex: 1, BackoffGeneration: 2)));
        Mock.Assert(() => _native.Stop(), Occurs.Once());

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        Assert.That(service.BackoffStateForTesting, Is.EqualTo((SendBackoffActive: false, ConsecutiveSendFailures: 0, BackoffIndex: 0, BackoffGeneration: 3)),
            "a reconnect landing on an active backoff round must fully reset the counters, same as a successful send");
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Exactly(2), "once from EnableAndStart, once from this resume");
        Assert.That(service.IsActive, Is.True);

        // The drain path must still be live and able to re-trip -- proof the resumed state above is
        // genuinely usable rather than stuck or corrupted.
        service.DrainOnce(); // 1st failure of the new round -- inside grace (backoffIndex reset to 0), no trip
        service.DrainOnce(); // 2nd failure -- grace consumed, re-trips

        Assert.That(service.BackoffStateForTesting, Is.EqualTo((SendBackoffActive: true, ConsecutiveSendFailures: 0, BackoffIndex: 1, BackoffGeneration: 4)),
            "the resume reset _backoffIndex to 0, so this re-trip starts the sequence over rather than continuing to escalate");
        Mock.Assert(() => _native.Stop(), Occurs.Exactly(2), "the original trip + this new one");
    }

    [Test]
    public void A_stale_probe_from_a_superseded_backoff_round_does_not_collapse_a_later_round()
    {
        // Regression test for the stale-probe bug: IScheduler can't cancel a pending one-shot, so a probe
        // from round 1 stays scheduled after a reconnect ends round 1 early. When a later round 2 trips and
        // that stale probe finally fires, it must NOT resume sampling / clear the backoff gate for round 2.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();

        var probes = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probes.Add(action));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        // Round 1 trips (2 failures) and schedules probe A.
        service.DrainOnce();
        service.DrainOnce();
        Assert.That(probes, Has.Count.EqualTo(1));

        // A reconnect resumes sampling early, ending round 1 -- probe A stays pending (it can't be cancelled).
        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        // Sends keep failing -> round 2 trips (grace reset by the reconnect) and schedules probe B.
        service.DrainOnce();
        service.DrainOnce();
        Assert.That(probes, Has.Count.EqualTo(2));

        // Start count so far: EnableAndStart (1) + the reconnect's resume (2). Round 2's trip re-stopped it.
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Exactly(2));

        // The stale probe A fires in the middle of round 2. It must be a no-op.
        probes[0].Invoke();
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Exactly(2), "the stale probe must not resume native sampling");

        // Round 2's backoff gate must still be closed: a drain stays gated, so no further send happens.
        service.DrainOnce();
        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(4), "the stale probe must not have reopened the backoff gate");

        // The current probe B does resume sampling.
        probes[1].Invoke();
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Exactly(3), "the current round's probe resumes sampling");
    }

    [Test]
    public void EndBackoffProbe_deferred_behind_thread_profiling_does_not_resume_until_TP_finishes()
    {
        // Regression test for H1 (2026-08-31 review): before the fix, a backoff probe resumed native
        // sampling unconditionally, walking straight through the mutual-exclusion handshake if a
        // thread-profiling session started while CP was backing off (IsActive reports false during
        // backoff, so ThreadProfilingService's forward guard admits the session).
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service, 12345);
        ArrangeReadableBatch();

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        service.ThreadProfilingStatus = tpStatus;

        Action probe = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probe = action);
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff, schedules the original probe

        var originalProbe = probe;
        probe = null;
        originalProbe.Invoke(); // fires while a thread-profiling session is active

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once(), "the probe must not resume native sampling while thread profiling is active");
        Assert.That(service.IsActive, Is.False, "backoff must stay armed while the resume is deferred behind thread profiling");
        Assert.That(probe, Is.Not.Null, "a retry must be scheduled instead of silently dropping the resume");

        // Thread profiling finishes; firing the rescheduled retry (not the stale original) resumes sampling.
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        probe.Invoke();

        Mock.Assert(() => _native.Start(12345), Occurs.Exactly(2), "once from EnableAndStart, once from the deferred retry's resume");
        Assert.That(service.IsActive, Is.True);

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        service.DrainOnce();

        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(3), "the gate must be clear for this drain to reach Send");
    }

    [Test]
    public void ResumeAfterReconnect_deferred_behind_thread_profiling_preserves_backoff_state_until_TP_finishes()
    {
        // Same H1 handshake, via the reconnect path instead of the backoff probe.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service, 12345);
        ArrangeReadableBatch();

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        service.ThreadProfilingStatus = tpStatus;

        // Discard the original TripBackoffAndScheduleProbeLocked probe; only the reconnect's own
        // deferred retry (scheduled below) matters to this test.
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);

        Action retry = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => retry = action);

        // A reconnect arrives while thread profiling is active -- must not resume sampling.
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Once(), "the reconnect must not resume native sampling while thread profiling is active");
        Assert.That(service.IsActive, Is.False, "backoff must stay armed while the reconnect's resume is deferred");
        Assert.That(retry, Is.Not.Null, "a retry of the reconnect resume must be scheduled");

        // Thread profiling finishes; firing the deferred retry resumes sampling and fully resets
        // backoff state, exactly as an immediate (non-deferred) reconnect resume would have.
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        retry.Invoke();

        Mock.Assert(() => _native.Start(12345), Occurs.Exactly(2), "once from EnableAndStart, once from the deferred retry's resume");
        Assert.That(service.IsActive, Is.True);

        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(true);
        service.DrainOnce();

        Mock.Assert(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Exactly(3), "2 failures + 1 recovery send, gate must be clear after the deferred resume");
    }

    [Test]
    public void A_deferred_reconnect_resume_does_not_restart_sampling_the_rounds_own_probe_already_resumed()
    {
        // The reconnect resume's gate check happens in OnAgentConnected, lock-free and (on the deferred
        // path below) minutes before the resume itself actually runs. By then the backoff round it meant to
        // end early can already have been ended by its own probe -- native sampling is running again. A
        // resume must therefore re-check the gate under the lock: starting an already-running sampler also
        // resets _lastDrainTimestamp a second time, understating the duration window of the next profile.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service, 12345);
        ArrangeReadableBatch();

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        service.ThreadProfilingStatus = tpStatus;

        var scheduled = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => scheduled.Add(action));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff and schedules this round's probe
        Assert.That(scheduled, Has.Count.EqualTo(1));

        // A reconnect arrives while a thread-profiling session is in flight, so its resume defers and
        // reschedules itself -- deliberately leaving the round, and the round's own probe, untouched.
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });
        Assert.That(scheduled, Has.Count.EqualTo(2), "the reconnect's resume must have deferred behind thread profiling and rescheduled itself");

        // Thread profiling finishes and the round's own probe wins the race: sampling resumes, gate clears.
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        scheduled[0].Invoke();
        Mock.Assert(() => _native.Start(12345), Occurs.Exactly(2), "once from EnableAndStart, once from the probe's resume");

        // The deferred reconnect retry now lands on an already-resumed session.
        scheduled[1].Invoke();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Exactly(2),
            "the reconnect resume must not start a sampler the round's probe already restarted");

        // And nothing is wedged: the drain path is live and can still trip a fresh round.
        service.DrainOnce();
        Mock.Assert(() => _native.Stop(), Occurs.Exactly(2), "the original trip plus a fresh one -- the drain path must still be live");
    }

    #endregion

    #region Task-3-format batch builder (mirrors BufferParserTests)

    private const byte StartBatch = 0x01, StartSample = 0x02, EndBatch = 0x06;

    private static void WriteShort(MemoryStream s, short v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
    private static void WriteLong(MemoryStream s, long v) { for (var i = 7; i >= 0; i--) s.WriteByte((byte)(v >> (i * 8))); }
    private static void WriteString(MemoryStream s, string v)
    {
        var bytes = Encoding.Unicode.GetBytes(v); // UTF-16LE
        WriteShort(s, (short)v.Length);
        s.Write(bytes, 0, bytes.Length);
    }

    // A v8 single-sample batch for a running thread with a known 1 ms CPU delta, so the sample is shipped (a sample
    // with no known CPU delta is valued 0 and dropped).
    private static byte[] OneSampleBatch(string thread, long osId, long tHigh, long tLow, long span, string[] framesLeafFirst)
    {
        using var s = new MemoryStream();
        s.WriteByte(StartBatch); s.WriteByte(8); WriteLong(s, 123456789L); // version + timestamp
        s.WriteByte(StartSample);
        WriteString(s, thread); WriteLong(s, osId); WriteLong(s, tHigh); WriteLong(s, tLow); WriteLong(s, span);
        s.WriteByte(0);            // isAgentWork (v3+)
        WriteLong(s, 1_000_000L);  // cpuDeltaNanos (v7+)
        s.WriteByte(1);            // runState = running (v8)
        WriteLong(s, 1L);          // threadStamp (v8)
        short next = 1;
        foreach (var f in framesLeafFirst) { WriteShort(s, (short)-next); WriteString(s, f); next++; }
        WriteShort(s, 0); // end of frames
        s.WriteByte(EndBatch);
        return s.ToArray();
    }

    #endregion

    #region Drain-window accounting and the exported period, duration and start time

    private const byte BatchStatsOp = 0x07;

    private static void WriteInt(MemoryStream s, int v) { for (var i = 3; i >= 0; i--) s.WriteByte((byte)(v >> (i * 8))); }
    // A v5 single-sample batch carrying a BatchStats record with the two v5 native data-loss counters
    // (truncatedThreads + droppedTicks) appended after the v4 fields. Mirrors the native
    // EncodeAndPublish/WriteBatchStats byte order exactly.
    private static byte[] OneSampleV5BatchWithStats(int emittedThreads, int truncatedThreads, int droppedTicks)
    {
        using var s = new MemoryStream();
        s.WriteByte(StartBatch); s.WriteByte(5); WriteLong(s, 123456789L); // version 5
        s.WriteByte(StartSample);
        WriteString(s, "worker-1"); WriteLong(s, 1); WriteLong(s, 0); WriteLong(s, 0); WriteLong(s, 0);
        s.WriteByte(1); // OnCpu (v2+)
        s.WriteByte(0); // IsAgentWork (v3+)
        WriteShort(s, -1); WriteString(s, "App.Work()"); WriteShort(s, 0); // one non-agent frame + terminator
        s.WriteByte(BatchStatsOp);
        WriteLong(s, 0L);              // microsSuspended
        WriteInt(s, emittedThreads);   // threads (emitted)
        WriteInt(s, 0);                // frames
        WriteInt(s, 0);                // skipped
        WriteInt(s, 0);                // deferredThreads (v4)
        WriteInt(s, 0);                // actualSamplePeriodMs (v4)
        WriteInt(s, truncatedThreads); // truncatedThreads (v5)
        WriteInt(s, droppedTicks);     // droppedTicks (v5)
        s.WriteByte(EndBatch);
        return s.ToArray();
    }

    // A connected, started service whose transport captures the request handed to Send. includeAgentCode
    // is true so a plain customer frame survives filtering. Interval is in ms.
    private (ContinuousProfilingService Service, System.Func<ExportProfilesRequest> Captured) NewCapturingStartedService(int intervalMs = 10000)
    {
        var transport = Mock.Create<IProfilesTransport>();
        ExportProfilesRequest captured = null;
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()))
            .Returns((ExportProfilesRequest req) => { captured = req; return true; });

        var service = new ContinuousProfilingService(_source, _native, transport, _scheduler, _health);
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(intervalMs);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => _config.ContinuousProfilingIncludeAgentCode).Returns(true);
        service.OverrideConfigForTesting(_config);

        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo });

        service.StartIfEnabled();
        return (service, () => captured);
    }

    private void ArrangeReadBatch(byte[] batch)
    {
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });
    }

    private static long UnixNanoNow() =>
        (DateTime.UtcNow.Ticks - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks) * 100L;

    // --- fix 1: _lastDrainTimestamp advances on EVERY DrainOnce early-return path ---

    [Test]
    public void DrainOnce_when_not_yet_connected_still_advances_the_drain_window_origin()
    {
        // Started (origin seeded by StartLocked) but never connected -> the drain hits the !_isConnected
        // early return. Before fix 1 the origin only advanced on a successful send, so the eventual first
        // real drain declared a duration spanning the whole (minutes-long, under backoff) preconnect window.
        using var service = new ContinuousProfilingService(_source, _native, _transport, _scheduler, _health);
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(10000);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        service.OverrideConfigForTesting(_config);
        service.StartIfEnabled();

        var before = service.LastDrainTimestampForTesting;
        Assert.That(before, Is.GreaterThan(0L), "precondition: StartLocked seeded the origin");

        service.DrainOnce();

        Mock.Assert(() => _source.ReadBatch(Arg.IsAny<byte[]>()), Occurs.Never(), "precondition: the not-connected path returns before ReadBatch");
        Assert.That(service.LastDrainTimestampForTesting, Is.GreaterThan(before),
            "a skipped preconnect interval must advance the origin, not fold into a later profile's duration");
    }

    [Test]
    public void DrainOnce_on_a_zero_byte_read_keeps_the_drain_window_origin()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns(0);
        var before = _service.LastDrainTimestampForTesting;

        _service.DrainOnce();

        Assert.That(_service.LastDrainTimestampForTesting, Is.EqualTo(before),
            "an empty poll consumed no sweep; the next sweep's window must span it");
    }

    [TestCase(10000, 5000)]
    [TestCase(1000, 500)]
    [TestCase(3, 1)]
    [TestCase(1, 1)]
    public void DrainPollIntervalMs_is_half_the_report_interval(int reportIntervalMs, int expected)
    {
        Assert.That(ContinuousProfilingService.DrainPollIntervalMs(reportIntervalMs), Is.EqualTo(expected));
    }

    [Test]
    public void DrainOnce_first_sweep_after_an_empty_poll_spans_from_session_start()
    {
        var clock = new FakeClock();
        var (service, sent) = NewRecordingService(clock: clock);
        using var _ = service;

        var batch = ProductionBatch(new WireSample { CpuDelta = 1_000_000 });
        var call = 0;
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            if (call++ == 0)
                return 0; // empty poll

            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        clock.AdvanceMs(5000);
        service.DrainOnce();
        Assert.That(sent, Is.Empty, "precondition: the empty poll sends nothing");

        clock.AdvanceMs(5000);
        service.DrainOnce();

        Assert.That(SingleProfile(sent.Single()).DurationNano, Is.EqualTo(10_000_000_000UL),
            "the sweep's window must span the empty poll back to the session start");
    }

    [Test]
    public void DrainOnce_two_ready_sweeps_ship_on_consecutive_polls_one_per_post()
    {
        var (service, sent) = NewRecordingService();
        using var _ = service;
        ArrangeReadBatches(
            ProductionBatch(new WireSample { CpuDelta = 1_000_000 }),
            ProductionBatch(new WireSample { CpuDelta = 1_000_000 }));

        service.DrainOnce();
        service.DrainOnce();

        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(sent[0].ResourceProfiles[0].ScopeProfiles[0].Profiles, Has.Count.EqualTo(1));
            Assert.That(sent[1].ResourceProfiles[0].ScopeProfiles[0].Profiles, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void BuildCommandResult_reports_report_interval_not_poll_interval()
    {
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: 10000, cpuReportIntervalMs: 10000);

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(5000), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Once());
        Assert.Multiple(() =>
        {
            Assert.That(result.SampleIntervalMs, Is.EqualTo(10000));
            Assert.That(result.CpuReportIntervalMs, Is.EqualTo(10000));
        });
    }

    [Test]
    public void DrainOnce_on_an_oversize_discard_advances_the_drain_window_origin()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) => dest.Length + 1);
        var before = _service.LastDrainTimestampForTesting;

        _service.DrainOnce();

        Assert.That(_service.LastDrainTimestampForTesting, Is.GreaterThan(before));
    }

    [Test]
    public void DrainOnce_on_a_parse_failure_advances_the_drain_window_origin()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        using var s = new MemoryStream();
        s.WriteByte(StartBatch); s.WriteByte(99); WriteLong(s, 1L); // unknown version -> parseFailed
        s.WriteByte(EndBatch);
        ArrangeReadBatch(s.ToArray());
        var before = _service.LastDrainTimestampForTesting;

        _service.DrainOnce();

        Assert.That(_service.LastDrainTimestampForTesting, Is.GreaterThan(before));
    }

    [Test]
    public void DrainOnce_on_a_zero_sample_batch_advances_the_drain_window_origin()
    {
        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        using var s = new MemoryStream();
        s.WriteByte(StartBatch); s.WriteByte(1); WriteLong(s, 1L); // valid, but no samples
        s.WriteByte(EndBatch);
        ArrangeReadBatch(s.ToArray());
        var before = _service.LastDrainTimestampForTesting;

        _service.DrainOnce();

        Mock.Assert(() => _transport.Send(Arg.IsAny<ExportProfilesRequest>()), Occurs.Never());
        Assert.That(_service.LastDrainTimestampForTesting, Is.GreaterThan(before));
    }

    [Test]
    public void DrainOnce_on_the_null_buffer_path_advances_the_drain_window_origin()
    {
        // _service is connected (SetUp) but never started, so the lazy drain buffer is null and DrainOnce
        // returns at the null-buffer guard. The origin still advances so the skip can't be folded in later.
        Assert.That(_service.IsDrainBufferAllocatedForTesting, Is.False);

        _service.DrainOnce();

        Assert.That(_service.LastDrainTimestampForTesting, Is.GreaterThan(0L));
    }

    // --- M3: assert the service's own Period / DurationNano / TimeUnixNano derivation on the sent request ---

    [Test]
    public void DrainOnce_derives_period_duration_and_start_time_on_the_exported_request()
    {
        var (service, captured) = NewCapturingStartedService(10000);
        using var _ = service;
        ArrangeReadableBatch();

        // A measurable window so the now-minus-duration sign trap is detectable: a flipped start (now +
        // duration) would land ~this far in the FUTURE. This is a deterministic magnitude, not a race probe.
        Thread.Sleep(40);

        var beforeUnixNano = UnixNanoNow();
        service.DrainOnce();
        var afterUnixNano = UnixNanoNow();

        var request = captured();
        Assert.That(request, Is.Not.Null, "the drain must have sent a request");
        var profile = request.ResourceProfiles.Single().ScopeProfiles.Single().Profiles[0];

        Assert.Multiple(() =>
        {
            // Period == the configured interval (10 s) in ns, derived from _activeIntervalMs.
            Assert.That(profile.Period, Is.EqualTo(10_000_000_000L));
            // Duration is a real, small Stopwatch span (the ~40ms since start), NOT a Unix-scale number: a
            // Stopwatch-vs-Unix-epoch mixup would blow this far past a few seconds.
            Assert.That(profile.DurationNano, Is.GreaterThan(0UL), "the window must have a positive, measured duration");
            Assert.That(profile.DurationNano, Is.LessThan(10_000_000_000UL), "duration must be a small stopwatch span, not a unix-scale value");
            // The window is [now - duration, now): start must NOT be in the future (the sign trap), and the
            // window END must sit at ~now (between the before/after wall-clock reads bracketing the drain).
            Assert.That((long)profile.TimeUnixNano, Is.LessThanOrEqualTo(afterUnixNano), "start must not be in the future (now-minus-duration sign trap)");
            var windowEnd = (long)profile.TimeUnixNano + (long)profile.DurationNano;
            Assert.That(windowEnd, Is.GreaterThanOrEqualTo(beforeUnixNano), "the window must END at ~now, not start there");
            Assert.That(windowEnd, Is.LessThanOrEqualTo(afterUnixNano));
        });
    }

    // --- Cluster 1: native data-loss counters surface as supportability metrics ---

    [Test]
    public void DrainOnce_reports_native_truncated_threads_and_dropped_ticks_as_supportability_metrics()
    {
        // A v5 batch reporting 5 threads truncated mid-batch (encode buffer full) and 3 whole ticks dropped
        // under back-pressure must surface both as supportability count metrics, mirroring the OTLP-egress
        // side's dropped-payload counter -- the native side already logged each episode at Warn.
        var (service, _) = NewCapturingStartedService(10000);
        using var _s = service;
        ArrangeReadBatch(OneSampleV5BatchWithStats(emittedThreads: 1, truncatedThreads: 5, droppedTicks: 3));

        service.DrainOnce();

        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/TruncatedThreads", 5), Occurs.Once());
        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/DroppedTicks", 3), Occurs.Once());
    }

    [Test]
    public void DrainOnce_reports_idle_skipped_threads_as_a_supportability_metric()
    {
        // A v8 batch reporting 7 idle-skipped threads must surface the count as a supportability metric.
        var (service, _) = NewCapturingStartedService(10000);
        using var _s = service;
        ArrangeReadBatch(ProductionBatch(new[] { new WireSample { CpuDelta = 1_000_000 } }, threads: 1, deferred: 0, idleSkippedThreads: 7));

        service.DrainOnce();

        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/IdleSkippedThreads", 7), Occurs.Once());
    }

    [Test]
    public void DrainOnce_does_not_report_idle_skipped_metric_when_none_were_skipped()
    {
        // The guard is strictly greater-than-zero so healthy drains stay silent.
        var (service, _) = NewCapturingStartedService(10000);
        using var _s = service;
        ArrangeReadBatch(ProductionBatch(new[] { new WireSample { CpuDelta = 1_000_000 } }, threads: 1, deferred: 0, idleSkippedThreads: 0));

        service.DrainOnce();

        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/IdleSkippedThreads", Arg.IsAny<long>()), Occurs.Never());
    }

    [Test]
    public void DrainOnce_finest_batch_stats_line_includes_idle_skipped()
    {
        string line = null;
        var logger = Mock.Create<ILogger>();
        Mock.Arrange(() => logger.IsFinestEnabled).Returns(true);
        Mock.Arrange(() => logger.Finest(Arg.Matches<string>(m => m.Contains("batch stats")), Arg.IsAny<object[]>()))
            .DoInstead((string m, object[] args) => line = string.Format(m, args));
        Log.Initialize(logger);

        var (service, _) = NewCapturingStartedService(10000);
        using var _s = service;
        ArrangeReadBatch(ProductionBatch(new[] { new WireSample { CpuDelta = 1_000_000 } }, threads: 1, deferred: 0, idleSkippedThreads: 7));

        service.DrainOnce();

        Assert.That(line, Does.Contain("idleSkipped=7"));
    }

    [Test]
    public void DrainOnce_does_not_report_loss_metrics_when_the_batch_reports_no_loss()
    {
        // A clean v5 batch (nothing truncated, nothing dropped) must not emit either loss metric -- the
        // guard is strictly greater-than-zero so healthy drains stay silent.
        var (service, _) = NewCapturingStartedService(10000);
        using var _s = service;
        ArrangeReadBatch(OneSampleV5BatchWithStats(emittedThreads: 1, truncatedThreads: 0, droppedTicks: 0));

        service.DrainOnce();

        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/TruncatedThreads", Arg.IsAny<long>()), Occurs.Never());
        Mock.Assert(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/DroppedTicks", Arg.IsAny<long>()), Occurs.Never());
    }

    #endregion

    #region profiling.delay / profiling.duration / profiling.include (local config path only)

    [Test]
    public void StartIfEnabled_with_delay_defers_the_actual_start()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDelayMs).Returns(1000);

        Action delayedStart = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(1000)))
            .DoInstead((Action action, TimeSpan delay) => delayedStart = action);

        _service.StartIfEnabled();

        // Deferred: no native start yet, but a delayed-start callback was scheduled.
        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
        Assert.That(delayedStart, Is.Not.Null);

        delayedStart.Invoke();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void StartIfEnabled_with_zero_delay_starts_immediately()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDelayMs).Returns(0);

        _service.StartIfEnabled();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void Delayed_start_is_a_noop_if_config_was_disabled_before_the_delay_elapsed()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDelayMs).Returns(1000);

        Action delayedStart = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(1000)))
            .DoInstead((Action action, TimeSpan delay) => delayedStart = action);

        _service.StartIfEnabled();

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);

        delayedStart.Invoke();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void Delayed_start_is_a_noop_if_a_command_stopped_the_cpu_bundle_before_the_delay_elapsed()
    {
        // Mirrors Duration_auto_stop_is_a_noop_if_a_command_claimed_ownership_before_it_elapsed, but for the
        // delay path's own early return (StartFromDelayElapsed) instead of the duration path's. Uses
        // StopFromCommand rather than StartFromCommand so _isActive stays false throughout -- isolating the
        // command-ownership check from the method's separate (and separately-tested) _isActive guard.
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDelayMs).Returns(1000);

        Action delayedStart = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(1000)))
            .DoInstead((Action action, TimeSpan delay) => delayedStart = action);

        _service.StartIfEnabled();

        // Operator issues a stop for the cpu bundle before the local delay timer fires -- the stale local
        // timer must not undo it.
        _service.StopFromCommand(new string[0]);

        delayedStart.Invoke();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StartIfEnabled_with_duration_schedules_an_auto_stop()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDurationMs).Returns(60000);

        Action autoStop = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(60000)))
            .DoInstead((Action action, TimeSpan delay) => autoStop = action);

        _service.StartIfEnabled();

        Assert.That(_service.IsActive, Is.True);
        Assert.That(autoStop, Is.Not.Null);

        autoStop.Invoke();

        Mock.Assert(() => _scheduler.StopExecuting(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan?>()), Occurs.Once());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StopFromDurationElapsed_from_an_earlier_stopped_session_does_not_stop_a_later_session()
    {
        // Regression for the stale-duration-timer bug: IScheduler can't cancel a pending one-shot, so a
        // duration timer armed for session A must not be able to stop a later, unrelated session B that
        // happens to be active when A's stale timer finally fires.
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDurationMs).Returns(60000);

        var autoStops = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(60000)))
            .DoInstead((Action action, TimeSpan delay) => autoStops.Add(action));

        _service.StartIfEnabled(); // session A: generation 1
        Assert.That(_service.IsActive, Is.True);

        // Stop session A (config disable), then start session B (config re-enable) -- a fresh generation.
        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);
        _service.ApplyConfigChange();
        Assert.That(_service.IsActive, Is.False);

        _service.OverrideConfigForTesting(_config);
        _service.ApplyConfigChange(); // session B: generation 2
        Assert.That(_service.IsActive, Is.True);
        Assert.That(autoStops, Has.Count.EqualTo(2), "session A and session B must each arm their own duration timer.");

        // Session A's stale duration timer fires late -- must not touch session B.
        autoStops[0].Invoke();

        Assert.That(_service.IsActive, Is.True,
            "a stale duration timer from an earlier, already-stopped session must not stop a later, unrelated session.");
    }

    [Test]
    public void StopFromDurationElapsed_still_stops_the_session_that_armed_it()
    {
        // Contrast case: the CURRENT session's own duration timer (matching generation) must still work.
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDurationMs).Returns(60000);

        var autoStops = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(60000)))
            .DoInstead((Action action, TimeSpan delay) => autoStops.Add(action));

        _service.StartIfEnabled(); // session A: generation 1

        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(disabled);
        _service.ApplyConfigChange();

        _service.OverrideConfigForTesting(_config);
        _service.ApplyConfigChange(); // session B: generation 2
        Assert.That(_service.IsActive, Is.True);

        // Session B's own duration timer fires -- must stop session B.
        autoStops[1].Invoke();

        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StartIfEnabled_with_zero_duration_runs_until_explicitly_stopped()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDurationMs).Returns(0);

        _service.StartIfEnabled();

        Mock.Assert(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<bool>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void Duration_auto_stop_is_a_noop_if_a_command_claimed_ownership_before_it_elapsed()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDurationMs).Returns(60000);

        Action autoStop = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(60000)))
            .DoInstead((Action action, TimeSpan delay) => autoStop = action);

        _service.StartIfEnabled();

        // Operator issues a start command for the same cpu bundle before the local duration timer fires --
        // ownership moves to the command, so the stale local timer must not undo it.
        _service.StartFromCommand(new[] { "cpu" }, sampleIntervalMs: null, cpuReportIntervalMs: null);

        autoStop.Invoke();

        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void StartIfEnabled_when_include_does_not_request_cpu_does_not_start()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingInclude).Returns(new[] { "heap" });

        _service.StartIfEnabled();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StartIfEnabled_when_include_requests_all_starts()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingInclude).Returns(new[] { "all" });

        _service.StartIfEnabled();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void ApplyConfigChange_fresh_enable_honors_include_and_delay()
    {
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(_config);
        _service.StartIfEnabled(); // no-op, disabled

        var enabling = Mock.Create<IConfiguration>();
        Mock.Arrange(() => enabling.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => enabling.ContinuousProfilingSamplingIntervalMs).Returns(10000);
        Mock.Arrange(() => enabling.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => enabling.ContinuousProfilingDelayMs).Returns(1000);
        Mock.Arrange(() => enabling.ContinuousProfilingInclude).Returns(new[] { "cpu" });
        _service.OverrideConfigForTesting(enabling);

        Action delayedStart = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(1000)))
            .DoInstead((Action action, TimeSpan delay) => delayedStart = action);

        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(delayedStart, Is.Not.Null);

        delayedStart.Invoke();

        Mock.Assert(() => _native.Start(10000), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    [Test]
    public void ApplyConfigChange_retune_of_active_session_does_not_rearm_duration()
    {
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDurationMs).Returns(60000);
        _service.StartIfEnabled();

        // The initial start already armed one duration timer (60000ms). A pure interval retune must not
        // arm a second one.
        var retuned = Mock.Create<IConfiguration>();
        Mock.Arrange(() => retuned.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => retuned.ContinuousProfilingSamplingIntervalMs).Returns(20000);
        Mock.Arrange(() => retuned.ApplicationNames).Returns(new[] { "MyApp" });
        _service.OverrideConfigForTesting(retuned);
        _service.ApplyConfigChange();

        Mock.Assert(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(60000)), Occurs.Once());
        Assert.That(_service.IsActive, Is.True);
    }

    #endregion

    #region PR #3860 coverage-gaps (Task 1) -- guards, failure paths

    [Test]
    public void StartFromDelayElapsed_after_dispose_is_a_noop()
    {
        // Covers StartFromDelayElapsed's own _disposed guard: the deferred delay callback is captured via
        // ExecuteOnce, then fired AFTER Dispose, bypassing anything the still-running session would have
        // otherwise done.
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDelayMs).Returns(1000);

        Action delayedStart = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(1000)))
            .DoInstead((Action action, TimeSpan delay) => delayedStart = action);

        _service.StartIfEnabled();
        Assert.That(delayedStart, Is.Not.Null);

        _service.Dispose();

        delayedStart.Invoke();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never(), "a delay timer firing after Dispose must not start native sampling");
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StopFromDurationElapsed_after_dispose_is_a_noop()
    {
        // Covers StopFromDurationElapsed's own _disposed guard.
        ArrangeEnabled(10000);
        Mock.Arrange(() => _config.ContinuousProfilingDurationMs).Returns(60000);

        Action autoStop = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), TimeSpan.FromMilliseconds(60000)))
            .DoInstead((Action action, TimeSpan delay) => autoStop = action);

        _service.StartIfEnabled();
        Assert.That(autoStop, Is.Not.Null);

        _service.Dispose();
        Mock.Assert(() => _native.Stop(), Occurs.Once(), "precondition: Dispose already stopped the active session");

        autoStop.Invoke();

        Mock.Assert(() => _native.Stop(), Occurs.Once(), "a duration timer firing after Dispose must not stop anything a second time");
    }

    [Test]
    public void ApplyConfigChange_fresh_enable_when_include_does_not_request_cpu_does_not_start()
    {
        // Covers ApplyConfigChange's OWN IncludesCpuBundleLocked check on the fresh-enable (!_isActive)
        // branch -- distinct from StartIfEnabled's copy of the same guard (already covered) and from
        // ApplyConfigChange_fresh_enable_honors_include_and_delay (which uses an include that DOES request cpu).
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(false);
        _service.OverrideConfigForTesting(_config);
        _service.StartIfEnabled(); // no-op, disabled

        var enabling = Mock.Create<IConfiguration>();
        Mock.Arrange(() => enabling.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => enabling.ContinuousProfilingSamplingIntervalMs).Returns(10000);
        Mock.Arrange(() => enabling.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => enabling.ContinuousProfilingInclude).Returns(new[] { "heap" });
        _service.OverrideConfigForTesting(enabling);

        _service.ApplyConfigChange();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never());
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void RetryCommandStart_after_dispose_is_a_noop()
    {
        // Covers RetryCommandStart's own _disposed guard: the deferred command-retry callback is captured
        // via ExecuteOnce (deferred behind a live thread-profiling session), then fired AFTER Dispose.
        ArrangeEnabled(10000);

        var tpStatus = Mock.Create<IThreadProfilingStatus>();
        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(true);
        _service.ThreadProfilingStatus = tpStatus;

        Action retry = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => retry = action);

        _service.StartFromCommand(new[] { "cpu" }, null, null);
        Assert.That(retry, Is.Not.Null);

        Mock.Arrange(() => tpStatus.IsThreadProfilingActive).Returns(false);
        _service.Dispose();

        retry.Invoke();

        Mock.Assert(() => _native.Start(Arg.IsAny<int>()), Occurs.Never(), "a deferred command retry firing after Dispose must not start native sampling");
        Assert.That(_service.IsActive, Is.False);
    }

    [Test]
    public void StopFromCommand_after_dispose_is_a_noop()
    {
        // Covers StopFromCommand's own _disposed guard.
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        _service.Dispose();
        Mock.Assert(() => _native.Stop(), Occurs.Once(), "precondition: Dispose already stopped the active session");

        var result = _service.StopFromCommand(new[] { "cpu" });

        Mock.Assert(() => _native.Stop(), Occurs.Once(), "a stop command arriving after Dispose must not stop anything a second time");
        Assert.That(result.Exceptions, Is.Empty);
    }

    [Test]
    public void StopFromCommand_with_heap_reports_not_supported_and_does_not_release_cpu_ownership()
    {
        // Mirrors StartFromCommand_with_heap_reports_not_supported_and_does_not_start_anything, but for
        // StopFromCommand's own (separate) heap/unrecognized-token classification block.
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        var result = _service.StopFromCommand(new[] { "heap" });

        Assert.Multiple(() =>
        {
            Assert.That(result.Exceptions["heap"], Is.EqualTo("not supported"));
            Assert.That(_service.IsActive, Is.True, "a heap-only stop request must not touch the running cpu bundle");
        });
        Mock.Assert(() => _native.Stop(), Occurs.Never());
    }

    [Test]
    public void StopFromCommand_with_unknown_token_reports_it_as_not_supported()
    {
        ArrangeEnabled(10000);
        _service.StartFromCommand(new[] { "cpu" }, null, null);

        var result = _service.StopFromCommand(new[] { "bogus" });

        Assert.Multiple(() =>
        {
            Assert.That(result.Exceptions["bogus"], Is.EqualTo("not supported"));
            Assert.That(_service.IsActive, Is.True, "an unrecognized-token-only stop request must not touch the running cpu bundle");
        });
        Mock.Assert(() => _native.Stop(), Occurs.Never());
    }

    [Test]
    public void StartFromCommand_when_scheduling_the_drain_throws_stops_the_half_started_session_and_reports_the_failure()
    {
        // Covers StartLocked's post-Gate catch: native sampling started successfully, but wiring the drain
        // schedule (_scheduler.ExecuteEvery) threw -- the half-started session must be unwound via
        // StopLocked and the failure must reach the command result, not just the log.
        Mock.Arrange(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()))
            .Throws(new InvalidOperationException("schedule boom"));
        ArrangeEnabled(10000);

        var result = _service.StartFromCommand(new[] { "cpu" }, null, null);

        Assert.Multiple(() =>
        {
            Assert.That(_service.IsActive, Is.False);
            Assert.That(result.Exceptions["cpu"], Is.EqualTo("schedule boom"));
        });
        Mock.Assert(() => _native.Stop(), Occurs.Once(), "StopLocked must unwind the half-started native session");
    }

    [Test]
    public void Drain_tick_logs_batch_stats_at_finest_when_enabled()
    {
        // Covers the Finest batch-stats log line, gated on Log.IsFinestEnabled, distinct from the
        // always-on TruncatedThreads/DroppedTicks supportability metrics it sits next to.
        var logger = Mock.Create<ILogger>();
        Mock.Arrange(() => logger.IsFinestEnabled).Returns(true);
        Log.Initialize(logger);

        ArrangeEnabled(10000);
        _service.StartIfEnabled();

        var batch = OneSampleV5BatchWithStats(emittedThreads: 2, truncatedThreads: 1, droppedTicks: 1);
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });

        _service.DrainOnce();

        Mock.Assert(() => logger.Finest(Arg.Matches<string>(m => m.Contains("batch stats")), Arg.IsAny<object[]>()), Occurs.Once());
    }

    [Test]
    public void A_backoff_probe_whose_native_resume_returns_nonzero_reschedules_itself_instead_of_wedging_CP()
    {
        // Mirrors A_backoff_probe_whose_native_resume_throws_reschedules_itself_instead_of_wedging_CP, but
        // for the OTHER non-throwing native failure mode: TryResumeSamplingLocked converts a non-zero
        // _native.Start(...) result into a thrown InvalidOperationException so the existing catch/reschedule
        // handling treats it identically to a P/Invoke throw, instead of clearing the backoff gate and
        // reporting a resume that never actually happened.
        var (service, transport) = NewConnectedService();
        using var _ = service;

        var resumeShouldFail = false;
        var startCalls = 0;
        Mock.Arrange(() => _native.Start(Arg.IsAny<int>()))
            .Returns((int intervalMs) => { startCalls++; return resumeShouldFail ? 1 : 0; });

        EnableAndStart(service, 12345);
        ArrangeReadableBatch();

        var probes = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probes.Add(action));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff, schedules probe[0]
        Assert.That(probes, Has.Count.EqualTo(1));

        resumeShouldFail = true;
        probes[0].Invoke();

        Assert.That(probes, Has.Count.EqualTo(2), "a non-zero native resume result must reschedule a fresh probe, exactly like a thrown exception");
        Assert.That(service.IsActive, Is.False, "the backoff gate must stay armed after a failed resume");

        resumeShouldFail = false;
        probes[1].Invoke();

        Assert.That(service.IsActive, Is.True, "CP must recover once native resume succeeds again");
        Assert.That(startCalls, Is.EqualTo(3), "EnableAndStart + the failing resume + the successful retry resume");
    }

    [Test]
    public void ResumeAfterReconnect_after_dispose_is_a_noop()
    {
        // Covers ResumeAfterReconnect's own _disposed guard. OnAgentConnected's own _disposed check (a
        // DIFFERENT guard) would otherwise mask this one, so this reaches ResumeAfterReconnect directly via
        // the retry callback it schedules on a throwing resume -- bypassing OnAgentConnected entirely.
        var (service, transport) = NewConnectedService();

        var resumeShouldThrow = false;
        var startCalls = 0;
        Mock.Arrange(() => _native.Start(Arg.IsAny<int>()))
            .DoInstead(() => { startCalls++; if (resumeShouldThrow) throw new InvalidOperationException("transient P/Invoke failure in Start"); });

        EnableAndStart(service);
        ArrangeReadableBatch();

        var scheduled = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => scheduled.Add(action));
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);

        service.DrainOnce();
        service.DrainOnce(); // trips backoff, schedules the trip probe (scheduled[0])

        resumeShouldThrow = true;
        var connectionInfo = Mock.Create<IConnectionInfo>();
        Mock.Arrange(() => connectionInfo.HttpProtocol).Returns("https");
        Mock.Arrange(() => connectionInfo.Host).Returns("collector.eu01.nr-data.net");
        Mock.Arrange(() => connectionInfo.Port).Returns(443);
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent { ConnectInfo = connectionInfo }); // reconnect resume throws -> reschedules itself

        Assert.That(scheduled, Has.Count.EqualTo(2), "precondition: the failed reconnect resume rescheduled itself before dispose runs");

        var startCallsBeforeDispose = startCalls;
        resumeShouldThrow = false;
        service.Dispose();

        // Fire the rescheduled reconnect resume directly -- this calls ResumeAfterReconnect itself, bypassing
        // OnAgentConnected's own (already-tested) _disposed guard.
        scheduled[1].Invoke();

        Assert.That(startCalls, Is.EqualTo(startCallsBeforeDispose), "a reconnect resume firing after Dispose must not touch native sampling");
    }

    [Test]
    public void SafeReportError_swallows_a_throwing_health_reporter_instead_of_surfacing_it_from_DrainOnce()
    {
        // A drain failure must never surface in the instrumented application -- including a failure
        // reporting the drain-error metric itself.
        var (service, transport) = NewConnectedService();
        using var _ = service;
        EnableAndStart(service);
        ArrangeReadableBatch();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns(false);
        Mock.Arrange(() => _health.ReportSupportabilityCountMetric("Supportability/DotNET/ContinuousProfiling/Error"))
            .Throws(new InvalidOperationException("health reporter boom"));

        Assert.DoesNotThrow(() => service.DrainOnce(), "a failed error-metric report must not escape DrainOnce and surface in the instrumented app");
    }

    [Test]
    public void DrainOnce_reports_zero_duration_when_the_drain_window_origin_is_not_behind_now()
    {
        // ElapsedNanos' defensive floor: when the drain-window origin is not strictly behind this drain's own `now`
        // (e.g. a resume re-seeded it after `now` was captured), the duration comes out as zero, not negative or
        // garbage. The test clock steps backwards between the session start (the origin) and the drain.
        var clock = new FakeClock();
        var (service, sent) = NewRecordingService(clock: clock);
        using var _ = service;
        ArrangeReadBatches(ProductionBatch(new WireSample { CpuDelta = 1_000_000 }));

        clock.AdvanceMs(-500);
        service.DrainOnce();

        var profile = SingleProfile(sent.Single());
        Assert.That(profile.DurationNano, Is.EqualTo(0UL), "a drain window whose origin is not strictly behind `now` must report zero duration, not a negative/garbage span");
    }

    [Test]
    public void A_drain_that_outlives_its_session_is_discarded_and_leaves_no_attribution_state()
    {
        // A config-disable/re-enable cycle runs REENTRANTLY from inside this drain's own ReadBatch (its stop's
        // bounded wait times out on this very drain), so the drain belongs to a session that has since ended. The
        // attribution step's session-generation check discards it: it must neither send nor leave a remembered stack
        // that the fresh session's waiting sample could be credited to.
        var (service, sent) = NewRecordingService(drainShutdownWaitTimeout: TimeSpan.FromMilliseconds(50));
        using var _ = service;
        var stale = ProductionBatch(new WireSample { Frames = new[] { "App.StaleStack()" }, CpuDelta = 5_000_000 });
        var restarted = false;
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            if (!restarted)
            {
                restarted = true;
                var disabled = Mock.Create<IConfiguration>();
                Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
                service.OverrideConfigForTesting(disabled);
                service.ApplyConfigChange(); // reentrant stop
                service.OverrideConfigForTesting(_config);
                service.ApplyConfigChange(); // reentrant restart: a new session generation
            }
            Array.Copy(stale, dest, stale.Length);
            return stale.Length;
        });

        service.DrainOnce(); // stale: its session ended while it was reading

        ArrangeReadBatches(ProductionBatch(new WireSample { Frames = new[] { "System.Threading.Monitor.Wait()" }, CpuDelta = 7_000_000, RunState = Waiting }));
        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(sent, Has.Count.EqualTo(1), "the stale drain is discarded, but the fresh session's waiting sample has nothing remembered so it still ships as itself");
            Assert.That(ShippedLeafFrames(sent.Single()), Is.EqualTo(new[] { ("System.Threading.Monitor.Wait()", 7_000_000L) }), "its own stack, never the discarded stale drain's App.StaleStack()");
        });
    }

    #endregion

    #region Production sample values -- per-thread CPU delta, previous-stack attribution

    private const byte Running = 1, Waiting = 2;

    // Stopwatch-tick fake clock driven through TimestampProviderForTesting. Starts well above zero because a
    // zero/negative drain-window origin means "unknown" to the service.
    private sealed class FakeClock
    {
        public long Now = System.Diagnostics.Stopwatch.Frequency * 1000;

        public void AdvanceMs(long ms) => Now += System.Diagnostics.Stopwatch.Frequency * ms / 1000;
    }

    // One sample as native writes it on the v8 wire.
    private sealed class WireSample
    {
        public string Thread = "worker";
        public long Tid = 1;
        public long Stamp = 1;
        public string[] Frames = { "App.Work()" };
        public long CpuDelta;
        public byte RunState = Running;
        public bool IsAgentWork;
    }

    // A v8 batch (the production wire): per-sample isAgentWork, cpuDeltaNanos, runState, threadStamp; BatchStats with
    // the v4 deferredThreads and the v8 idleSkippedThreads fields.
    private static byte[] ProductionBatch(params WireSample[] samples) => ProductionBatch(samples, threads: samples.Length, deferred: 0);

    private static byte[] ProductionBatch(IEnumerable<WireSample> samples, int threads, int deferred, int idleSkippedThreads = 0)
    {
        using var s = new MemoryStream();
        s.WriteByte(StartBatch); s.WriteByte(8); WriteLong(s, 123456789L);
        short next = 1;
        foreach (var w in samples)
        {
            s.WriteByte(StartSample);
            WriteString(s, w.Thread); WriteLong(s, w.Tid); WriteLong(s, 0); WriteLong(s, 0); WriteLong(s, 0);
            s.WriteByte(w.IsAgentWork ? (byte)1 : (byte)0);
            WriteLong(s, w.CpuDelta);
            s.WriteByte(w.RunState);
            WriteLong(s, w.Stamp);
            foreach (var frame in w.Frames) { WriteShort(s, (short)-next); WriteString(s, frame); next++; }
            WriteShort(s, 0);
        }
        s.WriteByte(BatchStatsOp);
        WriteLong(s, 0);          // microsSuspended
        WriteInt(s, threads);     // threads (emitted)
        WriteInt(s, 0);           // frames
        WriteInt(s, 0);           // skipped
        WriteInt(s, deferred);    // deferredThreads (v4)
        WriteInt(s, 0);           // actualSamplePeriodMs (v4)
        WriteInt(s, 0);           // truncatedThreads (v5)
        WriteInt(s, 0);           // droppedTicks (v5)
        WriteInt(s, idleSkippedThreads); // idleSkippedThreads (v8)
        s.WriteByte(EndBatch);
        return s.ToArray();
    }

    // A v6 batch: what a home NewRelic.Profiler.dll older than the CPU-time build sends (no cpuDeltaNanos).
    private static byte[] V6Batch(string thread, string frame)
    {
        using var s = new MemoryStream();
        s.WriteByte(StartBatch); s.WriteByte(6); WriteLong(s, 123456789L);
        s.WriteByte(StartSample);
        WriteString(s, thread); WriteLong(s, 1); WriteLong(s, 0); WriteLong(s, 0); WriteLong(s, 0);
        s.WriteByte(0); // isAgentWork
        WriteShort(s, -1); WriteString(s, frame); WriteShort(s, 0);
        s.WriteByte(EndBatch);
        return s.ToArray();
    }

    // A connected, started service recording every request handed to Send.
    private (ContinuousProfilingService Service, List<ExportProfilesRequest> Sent) NewRecordingService(bool includeAgentCode = true, int intervalMs = 10000, FakeClock clock = null, TimeSpan? drainShutdownWaitTimeout = null, Func<bool> sendResult = null)
    {
        var transport = Mock.Create<IProfilesTransport>();
        var sent = new List<ExportProfilesRequest>();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>()))
            .Returns((ExportProfilesRequest req) => { sent.Add(req); return sendResult?.Invoke() ?? true; });

        var service = new ContinuousProfilingService(_source, _native, transport, _scheduler, _health, drainShutdownWaitTimeout);
        if (clock != null)
            service.TimestampProviderForTesting = () => clock.Now;

        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(intervalMs);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => _config.ContinuousProfilingIncludeAgentCode).Returns(includeAgentCode);
        service.OverrideConfigForTesting(_config);

        PublishConnect();
        service.StartIfEnabled();
        return (service, sent);
    }

    // ReadBatch returns the batches in order, then nothing.
    private void ArrangeReadBatches(params byte[][] batches)
    {
        var call = 0;
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            if (call >= batches.Length)
                return 0;

            var batch = batches[call++];
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });
    }

    private void ArrangeEveryReadBatch(byte[] batch)
    {
        Mock.Arrange(() => _source.ReadBatch(Arg.IsAny<byte[]>())).Returns((byte[] dest) =>
        {
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });
    }

    private static OpenTelemetry.Proto.Profiles.V1Development.Profile SingleProfile(ExportProfilesRequest request) =>
        request.ResourceProfiles.Single().ScopeProfiles.Single().Profiles.Single();

    private static List<long> ShippedValues(ExportProfilesRequest request) =>
        SingleProfile(request).Samples.Select(sample => sample.Values.Single()).ToList();

    // (leaf frame, value) for every shipped sample.
    private static List<(string LeafFrame, long Value)> ShippedLeafFrames(ExportProfilesRequest request)
    {
        var d = request.Dictionary;
        return SingleProfile(request).Samples.Select(sample =>
        {
            var location = d.LocationTable[d.StackTable[sample.StackIndex].LocationIndices[0]];
            return (d.StringTable[d.FunctionTable[location.Lines[0].FunctionIndex].NameStrindex], sample.Values.Single());
        }).ToList();
    }

    private void RestartSession(ContinuousProfilingService service)
    {
        var disabled = Mock.Create<IConfiguration>();
        Mock.Arrange(() => disabled.ContinuousProfilingEnabled).Returns(false);
        service.OverrideConfigForTesting(disabled);
        service.ApplyConfigChange();
        service.OverrideConfigForTesting(_config);
        service.ApplyConfigChange();
    }

    private static ILogger InstallMockLogger()
    {
        var logger = Mock.Create<ILogger>();
        Log.Initialize(logger);
        return logger;
    }

    private static bool IsUnavailableDeltaWarn(string message) => message.Contains("CPU deltas are unavailable");

    [Test]
    public void Drain_values_are_cpu_deltas_not_interval_times_threads()
    {
        var (service, sent) = NewRecordingService(intervalMs: 10000);
        using var _ = service;
        ArrangeReadBatches(ProductionBatch(
            new WireSample { Thread = "busy", Tid = 1, Frames = new[] { "App.Busy()" }, CpuDelta = 3_000_000 },
            new WireSample { Thread = "parked", Tid = 2, Frames = new[] { "System.Threading.Monitor.Wait()" }, CpuDelta = 0, RunState = Waiting }));

        service.DrainOnce();

        var values = ShippedValues(sent.Single());
        Assert.Multiple(() =>
        {
            Assert.That(values, Is.EqualTo(new[] { 3_000_000L }), "only the busy thread's CPU ships; the parked thread is dropped");
            Assert.That(values.Sum(), Is.Not.EqualTo(10_000_000_000L * 2), "not interval x threads");
            Assert.That(SingleProfile(sent.Single()).Period, Is.EqualTo(10_000_000_000L), "profile.Period stays the configured interval");
        });
    }

    [Test]
    public void Drain_waiting_sample_is_credited_to_the_last_running_stack()
    {
        var (service, sent) = NewRecordingService();
        using var _ = service;
        ArrangeReadBatches(
            ProductionBatch(new WireSample { Frames = new[] { "App.Compute()" }, CpuDelta = 5_000_000 }),
            ProductionBatch(new WireSample { Frames = new[] { "System.Threading.Monitor.Wait()" }, CpuDelta = 7_000_000, RunState = Waiting }));

        service.DrainOnce();
        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(sent, Has.Count.EqualTo(2));
            Assert.That(ShippedLeafFrames(sent[0]), Is.EqualTo(new[] { ("App.Compute()", 5_000_000L) }));
            Assert.That(ShippedLeafFrames(sent[1]), Is.EqualTo(new[] { ("App.Compute()", 7_000_000L) }), "tick 2's CPU lands on the last running stack");
            Assert.That(sent[1].Dictionary.StringTable.Any(s => s.Contains("Monitor.Wait")), Is.False, "the waiting stack is not shipped");
        });
    }

    [Test]
    public void Drain_round_robin_deferral_has_no_ceil_scaling()
    {
        // 300 live threads, 100 capture slots -> 100 emitted + 200 deferred per batch. Each thread's
        // delta is its CPU since its last visit, which already covers its deferred ticks; scaling by
        // ceil(300/100) = 3 would triple-count it. The shipped total must equal the injected total exactly.
        var (service, sent) = NewRecordingService();
        using var _ = service;
        long injected = 0;
        var batches = new byte[3][];
        for (var batch = 0; batch < 3; batch++)
        {
            var samples = new List<WireSample>();
            for (var i = 1; i <= 100; i++)
            {
                var tid = batch * 100 + i;
                var delta = tid * 1_000L;
                injected += delta;
                samples.Add(new WireSample { Thread = "t" + tid, Tid = tid, Frames = new[] { "App.Work" + tid + "()" }, CpuDelta = delta });
            }
            batches[batch] = ProductionBatch(samples, threads: 100, deferred: 200);
        }
        ArrangeReadBatches(batches);

        for (var drain = 0; drain < 3; drain++)
            service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(sent, Has.Count.EqualTo(3));
            Assert.That(sent.Sum(r => ShippedValues(r).Sum()), Is.EqualTo(injected));
            Assert.That(sent.Sum(r => ShippedValues(r).Count), Is.EqualTo(300));
        });
    }

    [Test]
    public void Drain_first_sight_thread_is_dropped_then_counted()
    {
        // A thread first seen mid-session has no native CPU baseline (delta -1), so its first sample is
        // dropped. A reused OS thread id (new stamp) must not inherit the previous owner's remembered stack, and the
        // new thread's next sample carries its CPU.
        var (service, sent) = NewRecordingService();
        using var _ = service;
        ArrangeReadBatches(
            ProductionBatch(new WireSample { Tid = 9, Stamp = 4, Frames = new[] { "App.OldThread()" }, CpuDelta = 2_000_000 }),
            ProductionBatch(new WireSample { Tid = 9, Stamp = 5, Frames = new[] { "App.NewThread()" }, CpuDelta = -1 }),
            ProductionBatch(new WireSample { Tid = 9, Stamp = 5, Frames = new[] { "System.Threading.Monitor.Wait()" }, CpuDelta = 4_000_000, RunState = Waiting }));

        service.DrainOnce();
        service.DrainOnce();
        Assert.That(sent, Has.Count.EqualTo(1), "the first-sight sample (unknown delta) is dropped, so its drain sends nothing");

        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(sent, Has.Count.EqualTo(2));
            Assert.That(ShippedLeafFrames(sent[1]), Is.EqualTo(new[] { ("App.NewThread()", 4_000_000L) }), "credited to the new thread's own stack, not the old owner's");
        });
    }

    [Test]
    public void StopStart_clears_attribution_state()
    {
        // No remembered stack from a previous session is credited in the next one.
        var (service, sent) = NewRecordingService();
        using var _ = service;
        ArrangeReadBatches(ProductionBatch(new WireSample { Frames = new[] { "App.Compute()" }, CpuDelta = 5_000_000 }));
        service.DrainOnce();

        RestartSession(service);
        ArrangeReadBatches(
            ProductionBatch(new WireSample { Frames = new[] { "System.Threading.Monitor.Wait()" }, CpuDelta = 7_000_000, RunState = Waiting }),
            ProductionBatch(new WireSample { Frames = new[] { "App.Next()" }, CpuDelta = 2_000_000 }));
        service.DrainOnce();
        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(sent, Has.Count.EqualTo(3), "pre-restart App.Compute(), then the new session's waiting sample (nothing remembered, ships as itself) and App.Next()");
            Assert.That(ShippedLeafFrames(sent[0]), Is.EqualTo(new[] { ("App.Compute()", 5_000_000L) }));
            Assert.That(ShippedLeafFrames(sent[1]), Is.EqualTo(new[] { ("System.Threading.Monitor.Wait()", 7_000_000L) }));
            Assert.That(ShippedLeafFrames(sent[2]), Is.EqualTo(new[] { ("App.Next()", 2_000_000L) }));
        });
    }

    [Test]
    public void PauseForDisconnect_clears_attribution_state()
    {
        // A disconnect stops native sampling (its CPU baselines go with it); a stack remembered before
        // the disconnect must not absorb CPU after the reconnect.
        var (service, sent) = NewRecordingService();
        using var _ = service;
        ArrangeReadBatches(ProductionBatch(new WireSample { Frames = new[] { "App.Compute()" }, CpuDelta = 5_000_000 }));
        service.DrainOnce();

        PublishDisconnect();
        service.DrainOnce(); // pauses native for the disconnect
        PublishConnect();    // resumes

        ArrangeReadBatches(
            ProductionBatch(new WireSample { Frames = new[] { "System.Threading.Monitor.Wait()" }, CpuDelta = 7_000_000, RunState = Waiting }),
            ProductionBatch(new WireSample { Frames = new[] { "App.Next()" }, CpuDelta = 2_000_000 }));
        service.DrainOnce();
        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(sent, Has.Count.EqualTo(3), "pre-disconnect App.Compute(), then the post-reconnect waiting sample (nothing remembered, ships as itself) and App.Next()");
            Assert.That(ShippedLeafFrames(sent[0]), Is.EqualTo(new[] { ("App.Compute()", 5_000_000L) }));
            Assert.That(ShippedLeafFrames(sent[1]), Is.EqualTo(new[] { ("System.Threading.Monitor.Wait()", 7_000_000L) }));
            Assert.That(ShippedLeafFrames(sent[2]), Is.EqualTo(new[] { ("App.Next()", 2_000_000L) }));
        });
    }

    [Test]
    public void PauseForBackoff_clears_attribution_state()
    {
        // The send-failure backoff also stops native sampling (dropping its CPU baselines); a stack remembered before
        // the pause must not absorb CPU after the probe resumes.
        var sendOk = false;
        var (service, sent) = NewRecordingService(sendResult: () => sendOk);
        using var _ = service;
        var probes = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probes.Add(action));
        var running = ProductionBatch(new WireSample { Frames = new[] { "App.Compute()" }, CpuDelta = 5_000_000 });
        ArrangeReadBatches(running, running);

        service.DrainOnce();
        service.DrainOnce(); // second consecutive failure trips the backoff
        Assert.That(probes, Has.Count.EqualTo(1), "the trip must schedule the resume probe");

        sendOk = true;
        probes[0].Invoke();
        ArrangeReadBatches(
            ProductionBatch(new WireSample { Frames = new[] { "System.Threading.Monitor.Wait()" }, CpuDelta = 7_000_000, RunState = Waiting }),
            ProductionBatch(new WireSample { Frames = new[] { "App.Next()" }, CpuDelta = 2_000_000 }));
        service.DrainOnce();
        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(sent, Has.Count.EqualTo(4), "two failed sends, then the post-resume waiting sample (nothing remembered, ships as itself) and the running sample");
            Assert.That(ShippedLeafFrames(sent[2]), Is.EqualTo(new[] { ("System.Threading.Monitor.Wait()", 7_000_000L) }));
            Assert.That(ShippedLeafFrames(sent[3]), Is.EqualTo(new[] { ("App.Next()", 2_000_000L) }));
        });
    }

    [Test]
    public void AgentThread_waiting_after_agent_work_is_dropped()
    {
        // Global Constraints (a): a waiting sample takes its last running sample's IsAgentWork, so an agent thread's
        // waiting CPU is dropped with its agent work even when the waiting sample itself is not flagged.
        var (service, sent) = NewRecordingService(includeAgentCode: false);
        using var _ = service;
        ArrangeReadBatches(
            ProductionBatch(
                new WireSample { Thread = "app", Tid = 1, Frames = new[] { "App.Work()" }, CpuDelta = 1_000_000 },
                new WireSample { Thread = "agent", Tid = 5, Frames = new[] { "Agent.Harvest()" }, CpuDelta = 5_000_000, IsAgentWork = true }),
            ProductionBatch(
                new WireSample { Thread = "app", Tid = 1, Frames = new[] { "App.Work()" }, CpuDelta = 1_000_000 },
                new WireSample { Thread = "agent", Tid = 5, Frames = new[] { "System.Threading.WaitHandle.WaitOne()" }, CpuDelta = 7_000_000, RunState = Waiting, IsAgentWork = false }));

        service.DrainOnce();
        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(ShippedLeafFrames(sent[0]), Is.EqualTo(new[] { ("App.Work()", 1_000_000L) }));
            Assert.That(ShippedLeafFrames(sent[1]), Is.EqualTo(new[] { ("App.Work()", 1_000_000L) }), "the agent thread's waiting CPU is dropped");
        });
    }

    [Test]
    public void CustomerThread_waiting_inside_an_agent_frame_is_credited_to_the_customer_stack()
    {
        // Global Constraints (b): a customer thread waiting inside an agent frame is credited to its last running
        // customer stack and kept, instead of being dropped by the agent-frame rule.
        var (service, sent) = NewRecordingService(includeAgentCode: false);
        using var _ = service;
        ArrangeReadBatches(
            ProductionBatch(new WireSample { Frames = new[] { "App.HandleRequest()" }, CpuDelta = 5_000_000 }),
            ProductionBatch(new WireSample { Frames = new[] { "System.Threading.Monitor.Wait()", "NewRelic.Agent.Core.Some.AgentWork()" }, CpuDelta = 7_000_000, RunState = Waiting }));

        service.DrainOnce();
        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(sent, Has.Count.EqualTo(2));
            Assert.That(ShippedLeafFrames(sent[1]), Is.EqualTo(new[] { ("App.HandleRequest()", 7_000_000L) }));
        });
    }

    [Test]
    public void StaleProfilerVersion_warns_on_the_first_drain_and_ships_nothing()
    {
        // A stale home NewRelic.Profiler.dll (wire v6, no cpuDeltaNanos) parses every delta as unknown. The
        // batch version itself (< MinBatchVersionWithCpuDeltas) proves this up front -- no need to wait for
        // revisiting drains the way the current-version runtime-failure heuristic does.
        var logger = InstallMockLogger();
        var (service, sent) = NewRecordingService();
        using var _ = service;
        ArrangeEveryReadBatch(V6Batch("worker", "App.Work()"));

        service.DrainOnce();

        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Once());

        service.DrainOnce();
        service.DrainOnce();

        Assert.That(sent, Is.Empty);
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Once(), "warns once per session even though every drain is still all-unknown");
    }

    [Test]
    public void CurrentVersion_allDeltasUnknown_warns_after_revisiting_drains_and_ships_nothing()
    {
        // A current-version batch (wire v8) that still carries no deltas means per-thread CPU reads are
        // failing at runtime (e.g. /proc unreadable), not a stale profiler DLL -- the version check can't
        // catch this, so it falls back to the revisit-based heuristic (see UnavailableCpuDeltaTracker).
        var logger = InstallMockLogger();
        var (service, sent) = NewRecordingService();
        using var _ = service;
        ArrangeEveryReadBatch(ProductionBatch(new WireSample { Thread = "worker", Frames = new[] { "App.Work()" }, CpuDelta = -1 }));

        service.DrainOnce();
        service.DrainOnce();
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never(), "one or two all-unknown drains are normal after a start");

        for (var i = 0; i < 4; i++)
            service.DrainOnce();

        Assert.That(sent, Is.Empty);
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Once());
    }

    [Test]
    public void KnownDelta_resets_the_unavailable_delta_streak()
    {
        var logger = InstallMockLogger();
        var (service, _) = NewRecordingService();
        using var __ = service;
        var unknown = ProductionBatch(new WireSample { CpuDelta = -1 });
        ArrangeReadBatches(unknown, unknown,
            ProductionBatch(new WireSample { CpuDelta = -1 }, new WireSample { Tid = 2, CpuDelta = 0 }), // any known delta, even 0
            unknown, unknown);

        for (var i = 0; i < 5; i++)
            service.DrainOnce();

        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never());
    }

    [Test]
    public void UnavailableDeltaWarning_rearms_on_a_new_session()
    {
        var logger = InstallMockLogger();
        var (service, _) = NewRecordingService();
        using var __ = service;
        ArrangeEveryReadBatch(ProductionBatch(new WireSample { CpuDelta = -1 }));

        for (var i = 0; i < 4; i++)
            service.DrainOnce();
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Once());

        RestartSession(service);
        service.DrainOnce();
        service.DrainOnce();
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Once(), "the streak restarts with the session");

        service.DrainOnce();
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Exactly(2));
    }

    // `count` all-unknown samples on tids firstTid, firstTid + 1, ... (stamp 1), as one round-robin batch.
    private static byte[] UnknownDeltaBatch(int firstTid, int count, int deferred)
    {
        var samples = new List<WireSample>();
        for (var tid = firstTid; tid < firstTid + count; tid++)
            samples.Add(new WireSample { Thread = "t" + tid, Tid = tid, Frames = new[] { "App.Work()" }, CpuDelta = -1 });
        return ProductionBatch(samples, threads: count, deferred: deferred);
    }

    [Test]
    public void UnknownDeltas_first_round_robin_rotation_of_300_threads_does_not_warn()
    {
        // 300 threads over 100 capture slots: the first rotation visits every thread for the first time, so three drains
        // in a row are all -1 on a healthy profiler. Revisits then carry deltas. No stale-profiler Warn.
        var logger = InstallMockLogger();
        var (service, sent) = NewRecordingService();
        using var _ = service;
        var revisit = new List<WireSample>();
        for (var tid = 1; tid <= 100; tid++)
            revisit.Add(new WireSample { Thread = "t" + tid, Tid = tid, Frames = new[] { "App.Work()" }, CpuDelta = 1_000 });
        ArrangeReadBatches(
            UnknownDeltaBatch(1, 100, deferred: 200),
            UnknownDeltaBatch(101, 100, deferred: 200),
            UnknownDeltaBatch(201, 100, deferred: 200),
            ProductionBatch(revisit, threads: 100, deferred: 200));

        for (var drain = 0; drain < 4; drain++)
            service.DrainOnce();

        Assert.That(sent, Has.Count.EqualTo(1), "only the revisit drain carries CPU");
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never());
    }

    [Test]
    public void UnknownDeltas_new_threads_every_drain_does_not_warn()
    {
        // Short-lived threads: every drain samples threads never seen before (no native baseline yet), so every drain is
        // all -1 without the profiler being stale. No Warn, however long it lasts.
        var logger = InstallMockLogger();
        var (service, _) = NewRecordingService();
        using var __ = service;
        ArrangeReadBatches(Enumerable.Range(0, 8).Select(drain => UnknownDeltaBatch(1 + drain * 10, 10, deferred: 0)).ToArray());

        for (var drain = 0; drain < 8; drain++)
            service.DrainOnce();

        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never());
    }

    [Test]
    public void UnknownDeltas_stale_profiler_with_300_threads_warns_once_after_the_first_rotation()
    {
        // A profiler that never produces deltas still warns when the round-robin comes back around: drains 1-3 only see
        // new threads, drains 4 and 5 revisit them.
        var logger = InstallMockLogger();
        var (service, sent) = NewRecordingService();
        using var _ = service;
        var rotation = new[] { UnknownDeltaBatch(1, 100, 200), UnknownDeltaBatch(101, 100, 200), UnknownDeltaBatch(201, 100, 200) };
        ArrangeReadBatches(rotation.Concat(rotation).ToArray());

        for (var drain = 0; drain < 4; drain++)
            service.DrainOnce();
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never(), "one revisiting drain is not enough");

        service.DrainOnce();
        service.DrainOnce();

        Assert.That(sent, Is.Empty);
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.Matches<object[]>(a => a.Length == 1 && (int)a[0] == 5)), Occurs.Once(),
            "warned once, at the second revisiting drain, reporting every all-unknown drain of the run");
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Once());
    }

    [Test]
    public void UnknownDeltas_more_threads_than_the_seen_cap_still_warns()
    {
        // 5000 threads in one drain exceed the 4096-key cap on remembered threads; the keys kept still detect the
        // revisits, so a stale profiler is caught at the third drain as usual.
        var logger = InstallMockLogger();
        var (service, _) = NewRecordingService();
        using var __ = service;
        ArrangeEveryReadBatch(UnknownDeltaBatch(1, 5000, deferred: 0));

        service.DrainOnce();
        service.DrainOnce();
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never());

        service.DrainOnce();
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Once());
    }

    [Test]
    public void UnknownDeltas_disconnect_pause_mid_first_rotation_forgets_seen_threads_and_does_not_warn()
    {
        // 300 threads over 100 capture slots, disconnected after two of the three first-rotation drains. The pause stops
        // native (its CPU baselines go with it), so after the reconnect every thread is a first visit again: the
        // threads remembered from before the pause must not turn the restarted rotation into "revisits".
        var logger = InstallMockLogger();
        var (service, sent) = NewRecordingService();
        using var _ = service;
        ArrangeReadBatches(UnknownDeltaBatch(1, 100, deferred: 200), UnknownDeltaBatch(101, 100, deferred: 200));
        service.DrainOnce();
        service.DrainOnce();

        PublishDisconnect();
        service.DrainOnce(); // pauses native for the disconnect
        PublishConnect();    // resumes

        var rotation = new[] { UnknownDeltaBatch(1, 100, 200), UnknownDeltaBatch(101, 100, 200), UnknownDeltaBatch(201, 100, 200) };
        ArrangeReadBatches(rotation.Concat(rotation).ToArray());
        for (var drain = 0; drain < 3; drain++)
            service.DrainOnce();
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never(), "the restarted first rotation only has first visits");

        // A profiler that never produces deltas is still caught once the restarted rotation comes back around.
        service.DrainOnce();
        service.DrainOnce();

        Assert.That(sent, Is.Empty);
        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Once());
    }

    [Test]
    public void UnknownDeltas_backoff_pause_then_resume_first_rotation_does_not_warn()
    {
        // The send-failure backoff also stops native (dropping its CPU baselines), so it forgets the remembered
        // unavailable-delta threads too. A known-delta drain is what trips it (failed sends), and that drain has
        // already cleared the tracking, so this guards the post-resume first rotation rather than the reset itself.
        var logger = InstallMockLogger();
        var sendOk = false;
        var (service, _) = NewRecordingService(sendResult: () => sendOk);
        using var __ = service;
        var probes = new List<Action>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>()))
            .DoInstead((Action action, TimeSpan delay) => probes.Add(action));
        var running = ProductionBatch(new WireSample { Frames = new[] { "App.Compute()" }, CpuDelta = 5_000_000 });
        ArrangeReadBatches(running, running);
        service.DrainOnce();
        service.DrainOnce(); // second consecutive failure trips the backoff
        Assert.That(probes, Has.Count.EqualTo(1), "the trip must schedule the resume probe");

        sendOk = true;
        probes[0].Invoke();
        ArrangeReadBatches(UnknownDeltaBatch(1, 100, deferred: 200), UnknownDeltaBatch(101, 100, deferred: 200), UnknownDeltaBatch(201, 100, deferred: 200));
        for (var drain = 0; drain < 3; drain++)
            service.DrainOnce();

        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never());
    }

    [Test]
    public void UnknownDeltas_stop_mid_first_rotation_forgets_seen_threads()
    {
        // Stopping the session drops the tracking with the rest of the per-session state (as it does the attributor).
        var logger = InstallMockLogger();
        var (service, _) = NewRecordingService();
        using var __ = service;
        ArrangeReadBatches(UnknownDeltaBatch(1, 100, deferred: 200), UnknownDeltaBatch(101, 100, deferred: 200));
        service.DrainOnce();
        service.DrainOnce();

        RestartSession(service);
        var rotation = new[] { UnknownDeltaBatch(1, 100, 200), UnknownDeltaBatch(101, 100, 200), UnknownDeltaBatch(201, 100, 200) };
        ArrangeReadBatches(rotation);
        for (var drain = 0; drain < 3; drain++)
            service.DrainOnce();

        Mock.Assert(() => logger.Warn(Arg.Matches<string>(m => IsUnavailableDeltaWarn(m)), Arg.IsAny<object[]>()), Occurs.Never());
    }

    // A plain (non-mock) sample source: a callback inside a mocked ReadBatch would hold JustMock's cross-thread
    // DoInstead lock and serialize another thread's mock calls (e.g. a concurrent stop's StopExecuting) behind it.
    private sealed class CallbackSampleSource : ISampleSource
    {
        private readonly Func<byte[], int> _read;

        public CallbackSampleSource(Func<byte[], int> read) => _read = read;

        public int ReadBatch(byte[] destination) => _read(destination);
    }

    [Test]
    public void A_drain_whose_session_starts_stopping_after_its_read_is_discarded_before_attribution()
    {
        // A stop on another thread signals _stopSignaled and then waits for this in-flight drain. The drain still has a
        // sampling interval (the stop's finally hasn't run), so it reaches the attribution step, whose _stopSignaled
        // check discards it.
        var transport = Mock.Create<IProfilesTransport>();
        var sent = new List<ExportProfilesRequest>();
        Mock.Arrange(() => transport.Send(Arg.IsAny<ExportProfilesRequest>())).Returns((ExportProfilesRequest req) => { sent.Add(req); return true; });

        var stopWaitingForDrain = new ManualResetEventSlim(false);
        Thread stopThread = null;
        ContinuousProfilingService service = null;
        var batch = ProductionBatch(new WireSample { CpuDelta = 5_000_000 });
        var source = new CallbackSampleSource(dest =>
        {
            stopThread = new Thread(() => service.Dispose()) { IsBackground = true };
            stopThread.Start();
            stopWaitingForDrain.Wait(TimeSpan.FromSeconds(5));
            Array.Copy(batch, dest, batch.Length);
            return batch.Length;
        });
        service = new ContinuousProfilingService(source, _native, transport, _scheduler, _health, TimeSpan.FromSeconds(10));
        service.EnteredPrimaryDrainWaitForTesting = () => stopWaitingForDrain.Set();
        Mock.Arrange(() => _config.ContinuousProfilingEnabled).Returns(true);
        Mock.Arrange(() => _config.ContinuousProfilingSamplingIntervalMs).Returns(10000);
        Mock.Arrange(() => _config.ApplicationNames).Returns(new[] { "MyApp" });
        Mock.Arrange(() => _config.ContinuousProfilingIncludeAgentCode).Returns(true);
        service.OverrideConfigForTesting(_config);
        PublishConnect();
        service.StartIfEnabled();

        service.DrainOnce();

        Assert.Multiple(() =>
        {
            Assert.That(stopWaitingForDrain.IsSet, Is.True, "the stop must have been waiting on this drain");
            Assert.That(stopThread.Join(TimeSpan.FromSeconds(5)), Is.True, "the stop completes once the drain finishes");
            Assert.That(sent, Is.Empty, "a drain whose session is stopping must not send");
        });
    }

    #endregion
}
