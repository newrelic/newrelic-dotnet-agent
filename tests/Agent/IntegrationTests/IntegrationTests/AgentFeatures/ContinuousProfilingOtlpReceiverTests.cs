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

    private readonly AspNetCoreWebApiWithCollectorFixture _fixture;
    private List<ProfilesSummaryDto> _receivedProfiles = new List<ProfilesSummaryDto>();
    private int _placeholderLineCount;
    private int _encodedLineCount;
    private CpuValueBound _cpuValueBound = new CpuValueBound(0, 0, 0, 0);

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

                // Synchronous 8s of on-CPU work on the request thread spans several sampling intervals so a
                // non-empty profile is built and POSTed to the mock's /v1/profiles endpoint.
                _fixture.BurnCpu(8);

                // A drain must build a non-empty ("built") profile before the mock can receive one.
                _fixture.AgentLog.WaitForLogLine(BuiltProfileLogLineRegex, TimeSpan.FromMinutes(2));

                // Poll the mock collector until it has independently parsed a CONTENT-valid profile -- one
                // that carries real decoded frames and resource identity, not just non-zero counts. Must
                // happen here, before Initialize() tears the collector process down.
                _receivedProfiles = WaitForContentValidProfile(TimeSpan.FromMinutes(1));

                // This test runs at Finest WITHOUT NEW_RELIC_PROFILING_LOG_PAYLOAD, so the payload line must carry
                // the placeholder and never an encoded payload. Counted only now that a send has certainly happened;
                // TryGetLogLines (non-throwing) so a missing placeholder fails just the fact's own assertion.
                _placeholderLineCount = _fixture.AgentLog.TryGetLogLines(ContinuousProfilingPayloadLog.PlaceholderLogLineRegex).Count();
                _encodedLineCount = _fixture.AgentLog.TryGetLogLines(ContinuousProfilingPayloadLog.LogLineRegex).Count();

                // Computed here (not in the fact) so the numbers reach the test output while the logger is still active.
                _cpuValueBound = ComputeCpuValueBound(_receivedProfiles);
                _fixture.TestLogger?.WriteLine("AssertProfileValuesNeverExceedWallTimeTimesCores: " + _cpuValueBound.Describe());
            }
        );

        _fixture.Initialize();
    }

    private List<ProfilesSummaryDto> WaitForContentValidProfile(TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        var latest = new List<ProfilesSummaryDto>();
        while (stopwatch.Elapsed < timeout)
        {
            latest = _fixture.GetCollectedOtlpProfiles(100).ToList();
            if (latest.Any(p => p.ContentValid))
            {
                return latest;
            }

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

            // Sample values are per-thread CPU time, so they can never sum to more than wall time x cores.
            () => AssertProfileValuesNeverExceedWallTimeTimesCores()
        );
    }

    // Guards the CPU-time value semantics: over every received profile, the sum of cpu:nanoseconds sample values must not
    // exceed (profile window + one interval) x cores x 1e9 x 1.1. Values that count a sampling tick as one full interval per
    // thread (the old behavior) exceed this whenever threads outnumber cores. Not a [Fact] of its own because the mock
    // collector tears down after the ctor (see the comment above the [Fact]); the app runs on the test host, so
    // Environment.ProcessorCount is the app's core count. The window comes from the profiles' own time fields.
    private void AssertProfileValuesNeverExceedWallTimeTimesCores()
    {
        Assert.True(_cpuValueBound.ProfileRequests > 0, "No received profile carried a cpu:nanoseconds sample type.");
        Assert.True(_cpuValueBound.TotalCpuSeconds <= _cpuValueBound.LimitCpuSeconds, _cpuValueBound.Describe());
    }

    private static CpuValueBound ComputeCpuValueBound(List<ProfilesSummaryDto> receivedProfiles)
    {
        var cpuProfiles = receivedProfiles.Where(p => p.CpuNanosecondsProfileCount > 0).ToList();
        if (cpuProfiles.Count == 0)
        {
            return new CpuValueBound(0, 0, 0, 0);
        }

        var firstStart = cpuProfiles.Min(p => p.FirstProfileStartUnixNano);
        var lastStart = cpuProfiles.Max(p => p.LastProfileStartUnixNano);
        var lastEnd = cpuProfiles.Max(p => p.LastProfileEndUnixNano);
        var intervalNanos = SamplingIntervalMs * 1e6;

        // (last profile time - first profile time + one interval), widened to the profiles' end time when a profile
        // covers a longer span than that.
        var windowSeconds = Math.Max((double)(lastStart - firstStart) + intervalNanos, (double)lastEnd - firstStart) / 1e9;
        var limitSeconds = windowSeconds * Environment.ProcessorCount * 1.1;
        var totalSeconds = cpuProfiles.Sum(p => (double)p.CpuNanosecondsValueSum) / 1e9;
        return new CpuValueBound(cpuProfiles.Count, totalSeconds, windowSeconds, limitSeconds);
    }

    private sealed class CpuValueBound
    {
        public CpuValueBound(int profileRequests, double totalCpuSeconds, double windowSeconds, double limitCpuSeconds)
        {
            ProfileRequests = profileRequests;
            TotalCpuSeconds = totalCpuSeconds;
            WindowSeconds = windowSeconds;
            LimitCpuSeconds = limitCpuSeconds;
        }

        public int ProfileRequests { get; }
        public double TotalCpuSeconds { get; }
        public double WindowSeconds { get; }
        public double LimitCpuSeconds { get; }

        public string Describe() =>
            $"CPU sample values summed to {TotalCpuSeconds:F3} cpu-seconds over {ProfileRequests} profile request(s); wall window {WindowSeconds:F3}s x " +
            $"{Environment.ProcessorCount} cores x 1.1 allows at most {LimitCpuSeconds:F3} cpu-seconds.";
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