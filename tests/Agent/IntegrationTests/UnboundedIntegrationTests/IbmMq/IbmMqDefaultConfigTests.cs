// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using NewRelic.Agent.Tests.TestSerializationHelpers.Models;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.UnboundedIntegrationTests.IbmMq;

public abstract class IbmMqDefaultConfigTestsBase<TFixture> : NewRelicIntegrationTest<TFixture> where TFixture : ConsoleDynamicMethodFixture
{
    private const string Queue = "DEV.QUEUE.2";

    private readonly ConsoleDynamicMethodFixture _fixture;

    protected IbmMqDefaultConfigTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;

        _fixture.AddCommand("IbmMqExerciser Connect");
        _fixture.AddCommand($"IbmMqExerciser Drain {Queue}");
        _fixture.AddCommand($"IbmMqExerciser Put {Queue} d1");
        _fixture.AddCommand($"IbmMqExerciser Get {Queue}");
        _fixture.AddCommand("IbmMqExerciser Disconnect");
        _fixture.AddCommand("IbmMqXmsExerciser Connect");
        _fixture.AddCommand($"IbmMqXmsExerciser Drain {Queue}");
        _fixture.AddCommand($"IbmMqXmsExerciser Send {Queue} x1");
        _fixture.AddCommand($"IbmMqXmsExerciser Receive {Queue}");
        _fixture.AddCommand("IbmMqXmsExerciser Disconnect");

        // No ibmmq configuration element: this test checks the defaults.
        _fixture.AddActions
        (
            setupConfiguration: () =>
            {
                new NewRelicConfigModifier(fixture.DestinationNewRelicConfigFilePath)
                    .ForceTransactionTraces()
                    .ConfigureFasterMetricsHarvestCycle(15)
                    .ConfigureFasterSpanEventsHarvestCycle(20)
                    .SetLogLevel("Finest");
            },
            exerciseApplication: () =>
            {
                // Two metric harvests, so the commands cannot straddle the only harvest read.
                _fixture.AgentLog.WaitForLogLines(AgentLogBase.MetricDataLogLineRegex, TimeSpan.FromMinutes(2), 2);
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.SpanEventDataLogLineRegex, TimeSpan.FromMinutes(1));
            }
        );

        _fixture.Initialize();
    }

    [Fact]
    public void DefaultsSendNoQueueManagerData()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();
        var spans = _fixture.AgentLog.GetSpanEvents().ToList();

        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Produce/Named/{Queue}", CallCountAllHarvests = 2 },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Consume/Named/{Queue}", CallCountAllHarvests = 2 },
            new() { metricName = "Supportability/MessageBroker/IBMMQ/QueueManagerMetrics/DotNet/disabled" }
        };

        var unexpectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new() { metricName = "^MessageBroker/IBMMQ/QueueManager/", IsRegexName = true },
            new() { metricName = "Supportability/MessageBroker/IBMMQ/QueueManagerMetrics/DotNet/enabled" },
            new() { metricName = "Supportability/MessageBroker/IBMMQ/QueueManagerId/DotNet/ReadFailed" },
            new() { metricName = "Supportability/TraceContext/Accept/Success" }
        };

        var ibmMqAttributes = spans
            .SelectMany(span => new[] { SpanEventAttributeType.Intrinsic, SpanEventAttributeType.Agent, SpanEventAttributeType.User }
                .SelectMany(type => span.GetByType(type).Keys))
            .Where(key => key.StartsWith("messaging.ibmmq.", StringComparison.Ordinal))
            .Distinct()
            .ToList();

        NrAssert.Multiple(
            () => Assertions.MetricsExist(expectedMetrics, metrics),
            () => Assertions.MetricsDoNotExist(unexpectedMetrics, metrics),
            () => Assert.True(ibmMqAttributes.Count == 0, $"Unexpected span attributes: {string.Join(", ", ibmMqAttributes)}")
        );
    }
}

[Trait("Platform", "WindowsOnly")]
public class IbmMqDefaultConfigTestsFW48 : IbmMqDefaultConfigTestsBase<ConsoleDynamicMethodFixtureFW48>
{
    public IbmMqDefaultConfigTestsFW48(ConsoleDynamicMethodFixtureFW48 fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

public class IbmMqDefaultConfigTestsCoreLatest : IbmMqDefaultConfigTestsBase<ConsoleDynamicMethodFixtureCoreLatest>
{
    public IbmMqDefaultConfigTestsCoreLatest(ConsoleDynamicMethodFixtureCoreLatest fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}
