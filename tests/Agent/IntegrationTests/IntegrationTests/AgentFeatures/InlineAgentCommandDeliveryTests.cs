// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System;
using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;
using NewRelic.IntegrationTests.Models;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.AgentFeatures;

/// <summary>
/// Shared log patterns and helpers for the NR-644344 inline agent command delivery tests. The agent reads commands from
/// metric_data responses; start_continuous_profiling is the probe command (its "Session started" line appears once).
/// </summary>
internal static class InlineAgentCommandDeliveryLogs
{
    public static readonly string SessionStarted =
        AgentLogBase.InfoLogLinePrefixRegex + @"\[ContinuousProfiling\] Session started; sampling every (\d+) ms, draining every (\d+) ms\.";

    // Logged after a successful agent_command_results response, so the mock has already recorded the call.
    public static readonly string ResultsAnswered =
        AgentLogBase.DebugLogLinePrefixRegex + @"Request\(.{36}\): Invocation of ""agent_command_results"" yielded response : ";

    public static readonly string SkippedAsDuplicate =
        AgentLogBase.FinestLogLinePrefixRegex + @"Skipping command start_continuous_profiling \(id (\d+)\) that was already executed";

    public static List<string> GetCollectorMethods(IEnumerable<CollectedRequest> requests)
    {
        return requests
            .Select(r => r.Querystring.FirstOrDefault(qs => qs.Key == "method").Value)
            .ToList();
    }
}

/// <summary>
/// The mock collector delivers the same command id on two metric_data responses (as a cached command would be). The agent must
/// run the command once and send one agent_command_results for it.
/// </summary>
public class InlineAgentCommandDuplicateDeliveryTests : NewRelicIntegrationTest<AspNetCoreWebApiWithCollectorFixtureCoreLatest>
{
    private readonly AspNetCoreWebApiWithCollectorFixtureCoreLatest _fixture;
    private bool _duplicateSkipped;
    private int _skippedCommandId;
    private List<AgentCommandResultsCall> _resultsCalls;

    public InlineAgentCommandDuplicateDeliveryTests(AspNetCoreWebApiWithCollectorFixtureCoreLatest fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;

        _fixture.AddActions(
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(_fixture.DestinationNewRelicConfigFilePath);
                configModifier.SetLogLevel("finest");
                configModifier.ConfigureFasterMetricsHarvestCycle(10);
            },
            exerciseApplication: () =>
            {
                _fixture.Get();

                _fixture.TriggerStartContinuousProfiler(include: "cpu");
                _fixture.AgentLog.WaitForLogLine(InlineAgentCommandDeliveryLogs.ResultsAnswered, TimeSpan.FromMinutes(2));

                // The next metric_data response carries the same command again; the agent logs the skip when it sees it.
                _fixture.RedeliverLastCommands();
                _duplicateSkipped = _fixture.AgentLog.TryWaitForLogLine(InlineAgentCommandDeliveryLogs.SkippedAsDuplicate, TimeSpan.FromMinutes(1));
                var skipMatch = _fixture.AgentLog.TryGetLogLine(InlineAgentCommandDeliveryLogs.SkippedAsDuplicate);
                _skippedCommandId = skipMatch != null ? int.Parse(skipMatch.Groups[1].Value) : 0;

                // Must be read here: the mock collector shuts down as soon as exerciseApplication returns.
                _resultsCalls = _fixture.GetCommandResultsCalls().ToList();
            }
        );

        _fixture.Initialize();
    }

    [Fact]
    public void DuplicateDeliveryRunsCommandOnceAndSendsOneResult()
    {
        var sessionStartedCount = _fixture.AgentLog.TryGetLogLines(InlineAgentCommandDeliveryLogs.SessionStarted).Count();

        NrAssert.Multiple(
            () => Assert.True(_duplicateSkipped, "The agent did not log skipping the redelivered command."),
            () => Assert.Equal(1, sessionStartedCount),
            () => Assert.Single(_resultsCalls),
            () => Assert.Equal(new[] { _skippedCommandId }, _resultsCalls.First().CommandIds),
            () => Assert.Equal(200, _resultsCalls.First().StatusCode)
        );
    }
}

/// <summary>
/// The first agent_command_results call gets HTTP 503. The agent must keep the result and send it again after a later
/// metric_data, without running the command again.
/// </summary>
public class InlineAgentCommandResultRetryTests : NewRelicIntegrationTest<AspNetCoreWebApiWithCollectorFixtureCoreLatest>
{
    private readonly AspNetCoreWebApiWithCollectorFixtureCoreLatest _fixture;
    private List<AgentCommandResultsCall> _resultsCalls;
    private bool _retryAnswered;
    private bool _metricDataBetweenAttempts;

    public InlineAgentCommandResultRetryTests(AspNetCoreWebApiWithCollectorFixtureCoreLatest fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;

        _fixture.AddActions(
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(_fixture.DestinationNewRelicConfigFilePath);
                configModifier.SetLogLevel("finest");
                configModifier.ConfigureFasterMetricsHarvestCycle(10);
            },
            exerciseApplication: () =>
            {
                _fixture.Get();

                _fixture.FailNextCommandResults(1);
                _fixture.TriggerStartContinuousProfiler(include: "cpu");

                // Only the second (retried) send is answered with 200, so this line means the retry has reached the mock.
                _retryAnswered = _fixture.AgentLog.TryWaitForLogLine(InlineAgentCommandDeliveryLogs.ResultsAnswered, TimeSpan.FromMinutes(2));

                // Must be read here: the mock collector shuts down as soon as exerciseApplication returns.
                _resultsCalls = _fixture.GetCommandResultsCalls().ToList();

                var methods = InlineAgentCommandDeliveryLogs.GetCollectorMethods(_fixture.GetCollectedRequests());
                var first = methods.IndexOf("agent_command_results");
                var second = methods.LastIndexOf("agent_command_results");
                _metricDataBetweenAttempts = first >= 0 && second > first && methods.Skip(first + 1).Take(second - first - 1).Contains("metric_data");
            }
        );

        _fixture.Initialize();
    }

    [Fact]
    public void FailedResultIsSentAgainAfterNextMetricDataWithoutRerunningCommand()
    {
        var sessionStartedCount = _fixture.AgentLog.TryGetLogLines(InlineAgentCommandDeliveryLogs.SessionStarted).Count();

        NrAssert.Multiple(
            () => Assert.True(_retryAnswered, "The agent did not resend the failed command result."),
            () => Assert.Equal(1, sessionStartedCount),
            () => Assert.Equal(2, _resultsCalls.Count),
            () => Assert.Equal(new[] { 503, 200 }, _resultsCalls.Select(c => c.StatusCode).ToArray()),
            () => Assert.Single(_resultsCalls.First().CommandIds),
            () => Assert.Equal(_resultsCalls.First().CommandIds, _resultsCalls.Last().CommandIds),
            () => Assert.True(_metricDataBetweenAttempts, "The retry was not sent after a later metric_data.")
        );
    }
}
