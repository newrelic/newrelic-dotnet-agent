// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;
using NewRelic.IntegrationTests.Models;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.AgentFeatures;

/// <summary>
/// The one CP test that validates the <b>actual OTLP bytes on the wire</b>, not just the agent's own
/// debug-log dump. It runs against <see cref="AspNetCoreWebApiWithCollectorFixture"/> (a MockNewRelic-backed
/// fixture), so the profiles endpoint (resolved by the agent's <c>ProfilesEndpointResolver</c>)
/// resolves to the mock collector's own host+port with <c>/v1/profiles</c> appended. The mock's
/// <c>OtlpProfilesController</c> independently gzip-decodes and protobuf-parses each POST as a real
/// <c>ExportProfilesServiceRequest</c> and records a structural summary this test reads back.
///
/// Continuous profiling is enabled by config so a session starts at agent init; the web api's
/// <c>BurnCpu</c> action does several seconds of synchronous, inline CPU work on the request thread so the
/// sampler reliably captures on-CPU stacks and a non-empty profile is built, POSTed, received, and parsed.
/// The mock must be read back inside <c>exerciseApplication</c> -- <see cref="MockNewRelicFixture.Initialize"/>
/// shuts the collector process down as soon as it returns, so a <c>[Fact]</c> calling the collector would hit
/// a torn-down port.
/// </summary>
public abstract class ContinuousProfilingOtlpReceiverTestsBase<TFixture> : NewRelicIntegrationTest<TFixture> where TFixture : AspNetCoreWebApiWithCollectorFixture
{
    private const int SamplingIntervalMs = 1000;

    // Lower bound for the share of the process's CPU use in the profiled window that the received profiles must
    // account for. Values are summed only after a profile posted following the end of the 8 s single-thread CPU
    // burn has been received and the sum has stopped changing; observed shares over repeated local runs were
    // 98-102% (the window is dominated by the burn). 0.4 leaves wide room for slower or busier machines while still
    // failing on all-zero or mostly-zero values.
    private const double MinWindowCpuFraction = 0.4;

    private readonly AspNetCoreWebApiWithCollectorFixture _fixture;
    private List<ProfilesSummaryDto> _receivedProfiles = new List<ProfilesSummaryDto>();
    private int _placeholderLineCount;
    private int _encodedLineCount;
    private CpuValueBound _cpuValueBound = new CpuValueBound(0, 0, 0, 0, 0, 0);

    private static readonly string SessionStartedLogLineRegex =
        AgentLogBase.InfoLogLinePrefixRegex + @"\[ContinuousProfiling\] Session started; sampling every (\d+) ms, draining every (\d+) ms\.";

    private static readonly string BuiltProfileLogLineRegex =
        AgentLogBase.DebugLogLinePrefixRegex + @"\[ContinuousProfiling\] Posting profile \((\w+)\); (\d+) bytes to (\S+)\.";

    protected ContinuousProfilingOtlpReceiverTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;

        _fixture.AddActions(
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(_fixture.DestinationNewRelicConfigFilePath);
                configModifier.SetLogLevel("finest");

                _fixture.EnvironmentVariables["NEW_RELIC_PROFILING_ENABLED"] = "true";
                _fixture.EnvironmentVariables["NEW_RELIC_PROFILING_SAMPLING_INTERVAL_MS"] = SamplingIntervalMs.ToString();
            },
            exerciseApplication: () =>
            {
                // Session starts at agent init; confirm before generating sampleable work.
                _fixture.AgentLog.WaitForLogLine(SessionStartedLogLineRegex, TimeSpan.FromMinutes(1));

                // Start of the profiled window: the process's total CPU time right as the session is confirmed
                // started, so the window's CPU use (end minus this) is what the profiles should account for.
                var windowStartCpuSeconds = _fixture.RemoteApplication.GetTotalProcessorTime()?.TotalSeconds;

                // Synchronous 8s of on-CPU work on the request thread spans several sampling intervals so a
                // non-empty profile is built and POSTed to the mock's /v1/profiles endpoint.
                _fixture.BurnCpu(8);

                // Profiles posted while the burn was still running hold only part of its CPU time. Count the
                // posts so far and require one more, so the profile that carries the tail of the burn has been
                // posted before the received values are summed.
                var postedAtBurnEnd = _fixture.AgentLog.TryGetLogLines(BuiltProfileLogLineRegex).Count();

                // A drain must build a non-empty ("built") profile after the burn before the mock can receive
                // the profile covering the whole burn.
                _fixture.AgentLog.WaitForLogLines(BuiltProfileLogLineRegex, TimeSpan.FromMinutes(2), postedAtBurnEnd + 1);

                // Poll the mock collector until it has independently parsed a CONTENT-valid profile -- one
                // that carries real decoded frames and resource identity, not just non-zero counts -- and the
                // summed CPU values have stopped changing (the post-burn profile has been received and no
                // further one is arriving). Must happen here, before Initialize() tears the collector process
                // down.
                _receivedProfiles = WaitForContentValidProfile(TimeSpan.FromMinutes(1));

                // This test runs at Finest WITHOUT NEW_RELIC_PROFILING_LOG_PAYLOAD, so the payload line must carry
                // the placeholder and never an encoded payload. Counted only now that a send has certainly happened;
                // TryGetLogLines (non-throwing) so a missing placeholder fails just the fact's own assertion.
                _placeholderLineCount = _fixture.AgentLog.TryGetLogLines(ContinuousProfilingPayloadLog.PlaceholderLogLineRegex).Count();
                _encodedLineCount = _fixture.AgentLog.TryGetLogLines(ContinuousProfilingPayloadLog.LogLineRegex).Count();

                // Read while the SUT process is still running (MockNewRelicFixture tears it down as soon as
                // exerciseApplication returns) -- the process's own total CPU time (all threads/cores, whole
                // process life) is a hard upper bound on the sum of every cpu:nanoseconds value any profile for
                // this process could legitimately report, and its growth since the session started is what the
                // profiles must at least partly account for.
                var processCpuSeconds = _fixture.RemoteApplication.GetTotalProcessorTime()?.TotalSeconds;

                // Computed here (not in the fact) so the numbers reach the test output while the logger is still active.
                _cpuValueBound = ComputeCpuValueBound(_receivedProfiles, windowStartCpuSeconds, processCpuSeconds);
                _fixture.TestLogger?.WriteLine("AssertProfileValuesTrackProcessCpuTime: " + _cpuValueBound.Describe());
            }
        );

        _fixture.Initialize();
    }

    // Returns once a content-valid profile has been received AND the summed cpu:nanoseconds values are unchanged
    // across two consecutive polls, or the timeout elapses (returning whatever was last received).
    private List<ProfilesSummaryDto> WaitForContentValidProfile(TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        var latest = new List<ProfilesSummaryDto>();
        long? previousSum = null;
        while (stopwatch.Elapsed < timeout)
        {
            latest = _fixture.GetCollectedOtlpProfiles(100).ToList();
            var sum = latest.Sum(p => p.CpuNanosecondsValueSum);
            if (latest.Any(p => p.ContentValid) && previousSum == sum)
            {
                return latest;
            }

            previousSum = sum;
            Thread.Sleep(TimeSpan.FromSeconds(2));
        }

        return latest;
    }

    // Single [Fact]: AspNetCoreWebApiWithCollectorFixture/MockNewRelicFixture tears the mock collector's
    // process and test-output context down as soon as the ctor's exerciseApplication returns (see
    // MockNewRelicFixture.Initialize()), so it supports only one [Fact] per test class -- a second test
    // method's construction re-enters Initialize() against an already-torn-down process/logger and throws
    // "There is no currently active test." (matches the documented constraint in
    // ContinuousProfilerAgentCommandTests). All three assertion groups (M4's structural, content, and
    // entity.guid checks) are combined here rather than split across [Fact]s.
    [Fact]
    public void MockCollectorReceivesValidOtlpProfileWithRealContentAndEntityIdentity()
    {
        var validProfile = _receivedProfiles.FirstOrDefault(p => p.StructurallyValid);
        var contentProfile = _receivedProfiles.FirstOrDefault(p => p.ContentValid);
        var withEntityGuid = _receivedProfiles.FirstOrDefault(p => p.ContentValid && p.HasEntityGuid);

        NrAssert.Multiple(
            () => Assert.NotEmpty(_receivedProfiles),
            () => Assert.NotNull(validProfile),
            () => Assert.True(validProfile != null && validProfile.ResourceProfileCount > 0, "Received profile had no ResourceProfiles."),
            () => Assert.True(validProfile != null && validProfile.ScopeProfileCount > 0, "Received profile had no ScopeProfiles."),
            () => Assert.True(validProfile != null && validProfile.ProfileCount > 0, "Received profile had no Profiles."),
            () => Assert.True(validProfile != null && validProfile.SampleCount > 0, "Received profile had no Samples."),
            () => Assert.True(validProfile != null && validProfile.StringTableSize > 1, "Received profile had a trivial (reserved-only) string table."),

            // M4: assert on DECODED CONTENT, not just counts. A sample that is captured, encoded, shipped, and
            // empty or wrong (empty stacks, placeholder-only frame names, or attached to the wrong/absent
            // entity) passes every count-only assertion green -- this pins the actual bytes.
            () => Assert.NotNull(contentProfile),
            // Non-empty frames: guards N samples with empty stacks passing SampleCount > 0.
            () => Assert.True(contentProfile != null && contentProfile.MaxFramesInAnySample > 0,
                "No sample carried any frames (all stacks empty)."),
            () => Assert.True(contentProfile != null && contentProfile.SamplesWithFramesCount > 0,
                "No sample had a non-empty stack."),
            // Real names, not placeholders: guards a string table of only "UnknownClass.UnknownMethod(...)".
            () => Assert.True(contentProfile != null && contentProfile.HasRealFrameName,
                $"No sample carried a real (non-placeholder) resolved frame name. Example seen: '{contentProfile?.ExampleRealFrameName}'."),
            // Resource identity: guards wrong-entity attachment or an ingest-side resource drop.
            () => Assert.True(contentProfile != null && contentProfile.HasServiceName,
                "Received profile had no service.name resource attribute."),
            () => Assert.True(contentProfile != null && !string.IsNullOrEmpty(contentProfile.ServiceName),
                "Received profile's service.name was empty."),
            () => Assert.Contains("host", contentProfile?.ResourceAttributeKeys ?? new List<string>()),

            // entity.guid is only known post-connect; the mock collector returns one on connect, so at least
            // one profile built after connect must carry it.
            () => Assert.NotNull(withEntityGuid),
            () => Assert.True(withEntityGuid != null && !string.IsNullOrEmpty(withEntityGuid.EntityGuid),
                "No content-valid profile carried a non-empty entity.guid resource attribute."),

            // Payload logging is opt-in: with the switch off, the Finest line is the placeholder, not a payload.
            () => Assert.True(_placeholderLineCount > 0, "No placeholder payload line was logged with payload logging off."),
            () => Assert.Equal(0, _encodedLineCount),

            // Sample values are measured per-thread CPU time: their sum can never exceed the SUT process's own
            // total CPU consumption (summed across every thread and core, for its whole life), and -- because the
            // app burns CPU for seconds inside the profiled window -- must also be non-zero and a meaningful
            // share of the CPU the process used in that window.
            () => AssertProfileValuesTrackProcessCpuTime()
        );
    }

    // Guards the CPU-time value semantics with a bound on each side: the sum of cpu:nanoseconds sample values over
    // every received profile must be
    //  - at most the SUT process's own measured total CPU time (all threads, whole process life) x a small
    //    tolerance. The old (thread-time) behavior counted a full sampling interval per thread on every tick rather
    //    than the CPU actually consumed since the thread's last visit, which overshoots this bound by roughly the
    //    thread-to-core ratio regardless of core count -- unlike a wall-time x cores bound, this one does not loosen
    //    as cores increase, so it catches that regression on any box. The tolerance is 10%: profile windows are
    //    snapshotted independently of the process CPU-time read, so a little slack covers the timing edge between
    //    "last sample captured" and "process CPU time read", not a correctness fudge.
    //  - greater than zero, and at least MinWindowCpuFraction of the CPU the process used between the session
    //    starting and the end of the exercise. This catches values that are all (or nearly all) zero, which the
    //    upper bound alone cannot. The fraction is deliberately far below the observed share (see the constant):
    //    only samples drained and received by the time the mock is read back are counted, and that share varies
    //    with drain timing and machine load.
    // Not a [Fact] of its own because the mock collector tears down after the ctor (see the comment above the [Fact]).
    private void AssertProfileValuesTrackProcessCpuTime()
    {
        Assert.True(_cpuValueBound.ProfileRequests > 0, "No received profile carried a cpu:nanoseconds sample type.");
        Assert.True(_cpuValueBound.ProcessCpuSeconds.HasValue, "Could not read the SUT process's total CPU time.");
        Assert.True(_cpuValueBound.WindowStartCpuSeconds.HasValue, "Could not read the SUT process's CPU time at the start of the profiled window.");
        Assert.True(_cpuValueBound.TotalCpuSeconds <= _cpuValueBound.LimitCpuSeconds, _cpuValueBound.Describe());
        Assert.True(_cpuValueBound.TotalCpuSeconds > 0, _cpuValueBound.Describe());
        Assert.True(_cpuValueBound.TotalCpuSeconds >= _cpuValueBound.MinCpuSeconds, _cpuValueBound.Describe());
    }

    private static CpuValueBound ComputeCpuValueBound(List<ProfilesSummaryDto> receivedProfiles, double? windowStartCpuSeconds, double? processCpuSeconds)
    {
        var cpuProfiles = receivedProfiles.Where(p => p.CpuNanosecondsProfileCount > 0).ToList();
        var totalSeconds = cpuProfiles.Sum(p => (double)p.CpuNanosecondsValueSum) / 1e9;
        var limitSeconds = (processCpuSeconds ?? 0) * 1.1;
        var windowSeconds = processCpuSeconds.HasValue && windowStartCpuSeconds.HasValue ? processCpuSeconds.Value - windowStartCpuSeconds.Value : 0;
        return new CpuValueBound(cpuProfiles.Count, totalSeconds, windowStartCpuSeconds, processCpuSeconds, limitSeconds, windowSeconds);
    }

    private sealed class CpuValueBound
    {
        public CpuValueBound(int profileRequests, double totalCpuSeconds, double? windowStartCpuSeconds, double? processCpuSeconds, double limitCpuSeconds, double windowCpuSeconds)
        {
            ProfileRequests = profileRequests;
            TotalCpuSeconds = totalCpuSeconds;
            WindowStartCpuSeconds = windowStartCpuSeconds;
            ProcessCpuSeconds = processCpuSeconds;
            LimitCpuSeconds = limitCpuSeconds;
            WindowCpuSeconds = windowCpuSeconds;
        }

        public int ProfileRequests { get; }
        public double TotalCpuSeconds { get; }
        public double? WindowStartCpuSeconds { get; }
        public double? ProcessCpuSeconds { get; }
        public double LimitCpuSeconds { get; }
        public double WindowCpuSeconds { get; }
        public double MinCpuSeconds => WindowCpuSeconds * MinWindowCpuFraction;
        public double ObservedWindowFraction => WindowCpuSeconds > 0 ? TotalCpuSeconds / WindowCpuSeconds : 0;

        public string Describe() =>
            $"CPU sample values summed to {TotalCpuSeconds:F3} cpu-seconds over {ProfileRequests} profile request(s); " +
            $"the SUT process's own total CPU time was {ProcessCpuSeconds?.ToString("F3") ?? "<unreadable>"} cpu-seconds " +
            $"(x 1.1 tolerance allows at most {LimitCpuSeconds:F3}); its CPU time when the profiling session started was " +
            $"{WindowStartCpuSeconds?.ToString("F3") ?? "<unreadable>"}, so the profiled window used {WindowCpuSeconds:F3} cpu-seconds, " +
            $"of which the samples cover {ObservedWindowFraction:P1}; the samples must cover at least {MinWindowCpuFraction:P1} " +
            $"(>= {MinCpuSeconds:F3} cpu-seconds) and be greater than zero.";
    }
}

public class ContinuousProfilingOtlpReceiverTestsCoreOldest : ContinuousProfilingOtlpReceiverTestsBase<AspNetCoreWebApiWithCollectorFixtureCoreOldest>
{
    public ContinuousProfilingOtlpReceiverTestsCoreOldest(AspNetCoreWebApiWithCollectorFixtureCoreOldest fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class ContinuousProfilingOtlpReceiverTestsCoreLatest : ContinuousProfilingOtlpReceiverTestsBase<AspNetCoreWebApiWithCollectorFixtureCoreLatest>
{
    public ContinuousProfilingOtlpReceiverTestsCoreLatest(AspNetCoreWebApiWithCollectorFixtureCoreLatest fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}