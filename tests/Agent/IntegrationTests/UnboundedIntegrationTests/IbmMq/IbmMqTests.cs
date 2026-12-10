// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using NewRelic.Agent.Tests.TestSerializationHelpers.Models;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.UnboundedIntegrationTests.IbmMq;

public abstract class IbmMqTestsBase<TFixture> : NewRelicIntegrationTest<TFixture> where TFixture : ConsoleDynamicMethodFixture
{
    private const string Queue = "DEV.QUEUE.1";
    private const string Topic = "DEV.BASE.TOPIC";
    private const string AliasAsOpened = "DEV.ALIAS.1";
    private const string AliasTarget = "DEV.ALIAS.TARGET";
    private const string ScopeBase = "OtherTransaction/Custom/MultiFunctionApplicationHelpers.NetStandardLibraries.IbmMq.IbmMqExerciser";

    private readonly ConsoleDynamicMethodFixture _fixture;

    protected IbmMqTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;

        _fixture.AddCommand("IbmMqExerciser Connect");
        _fixture.AddCommand($"IbmMqExerciser Drain {Queue}");
        _fixture.AddCommand($"IbmMqExerciser Put {Queue} m1");
        _fixture.AddCommand($"IbmMqExerciser Put1 {Queue} m2");
        _fixture.AddCommand($"IbmMqExerciser Browse {Queue}");
        _fixture.AddCommand($"IbmMqExerciser Get {Queue}");
        _fixture.AddCommand($"IbmMqExerciser Get {Queue}");
        _fixture.AddCommand($"IbmMqExerciser GetEmpty {Queue}");
        _fixture.AddCommand("IbmMqExerciser PutToDynamicQueue SYSTEM.DEFAULT.MODEL.QUEUE m3");
        _fixture.AddCommand($"IbmMqExerciser PublishAndReceive {Topic} m4");
        _fixture.AddCommand($"IbmMqExerciser PutToAlias {AliasAsOpened} m5");
        _fixture.AddCommand($"IbmMqExerciser Drain {AliasTarget}");
        _fixture.AddCommand("IbmMqExerciser Disconnect");

        _fixture.AddActions
        (
            setupConfiguration: () =>
            {
                new NewRelicConfigModifier(fixture.DestinationNewRelicConfigFilePath)
                    .ForceTransactionTraces()
                    .ConfigureFasterMetricsHarvestCycle(15)
                    .ConfigureFasterSpanEventsHarvestCycle(20)
                    .SetLogLevel("Finest");

                CommonUtils.ModifyOrCreateXmlAttributesInNewRelicConfig(fixture.DestinationNewRelicConfigFilePath,
                    new[] { "configuration", "ibmmq" },
                    new[]
                    {
                        new KeyValuePair<string, string>("queueManagerMetricsEnabled", "true"),
                        new KeyValuePair<string, string>("insertDistributedTraceHeaders", "true")
                    });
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
    public void QueueTopicAndTempMetrics()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Produce/Named/{Queue}", CallCountAllHarvests = 2 },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Produce/Named/{Queue}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/Put" },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Produce/Named/{Queue}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/Put1" },

            new() { metricName = $"MessageBroker/IBMMQ/Queue/Consume/Named/{Queue}", CallCountAllHarvests = 3 },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Consume/Named/{Queue}", CallCountAllHarvests = 2, metricScope = $"{ScopeBase}/Get" },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Consume/Named/{Queue}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/GetEmpty" },

            new() { metricName = $"MessageBroker/IBMMQ/Queue/Peek/Named/{Queue}", CallCountAllHarvests = 1 },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Peek/Named/{Queue}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/Browse" },

            new() { metricName = "MessageBroker/IBMMQ/Queue/Produce/Temp", CallCountAllHarvests = 1 },
            new() { metricName = "MessageBroker/IBMMQ/Queue/Produce/Temp", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/PutToDynamicQueue" },
            new() { metricName = "MessageBroker/IBMMQ/Queue/Consume/Temp", CallCountAllHarvests = 1 },
            new() { metricName = "MessageBroker/IBMMQ/Queue/Consume/Temp", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/PutToDynamicQueue" },

            new() { metricName = $"MessageBroker/IBMMQ/Topic/Produce/Named/{Topic}", CallCountAllHarvests = 1 },
            new() { metricName = $"MessageBroker/IBMMQ/Topic/Produce/Named/{Topic}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/PublishAndReceive" },
            new() { metricName = $"MessageBroker/IBMMQ/Topic/Consume/Named/{Topic}", CallCountAllHarvests = 1 },
            new() { metricName = $"MessageBroker/IBMMQ/Topic/Consume/Named/{Topic}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/PublishAndReceive" }
        };

        Assertions.MetricsExist(expectedMetrics, metrics);
    }

    [Fact]
    public void QueueManagerRelationshipMetrics()
    {
        var unscoped = _fixture.AgentLog.GetMetrics().Where(m => m.MetricSpec.Scope == null).ToList();

        var produce = CountsByName(unscoped, @"^MessageBroker/IBMMQ/QueueManager/[^/]+/Produce/Queue/DEV\.QUEUE\.1$");
        var consume = CountsByName(unscoped, @"^MessageBroker/IBMMQ/QueueManager/[^/]+/Consume/Queue/DEV\.QUEUE\.1$");
        var unwanted = unscoped
            .Select(m => m.MetricSpec.Name)
            .Where(name => name.StartsWith("MessageBroker/IBMMQ/QueueManager/", StringComparison.Ordinal)
                           && (name.Contains("/Temp") || name.Contains("AMQ.") || name.Contains(Topic)))
            .Distinct()
            .ToList();

        NrAssert.Multiple(
            () => Assert.True(produce.Count == 1, $"Expected one produce relationship metric, found: {string.Join(", ", produce.Keys)}"),
            () => Assert.True(produce.Values.All(count => count == 2), "The produce relationship metric count should be 2."),
            () => Assert.True(consume.Count == 1, $"Expected one consume relationship metric, found: {string.Join(", ", consume.Keys)}"),
            () => Assert.True(consume.Values.All(count => count == 2), "The consume relationship metric count should be 2."),
            () => Assert.True(unwanted.Count == 0, $"Unexpected relationship metrics: {string.Join(", ", unwanted)}")
        );
    }

    [Fact]
    public void SupportabilityMetrics()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new() { metricName = "Supportability/MessageBroker/IBMMQ/QueueManagerMetrics/DotNet/enabled" }
        };
        var unexpectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new() { metricName = "Supportability/MessageBroker/IBMMQ/QueueManagerMetrics/DotNet/disabled" },
            new() { metricName = "Supportability/MessageBroker/IBMMQ/QueueManagerId/DotNet/ReadFailed" }
        };

        NrAssert.Multiple(
            () => Assertions.MetricsExist(expectedMetrics, metrics),
            () => Assertions.MetricsDoNotExist(unexpectedMetrics, metrics)
        );
    }

    [Fact]
    public void GetEmptyAndBrowseHaveNoErrors()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();
        var errorEvents = _fixture.AgentLog.GetErrorEvents().ToList();

        var errorsForOperation = errorEvents
            .Where(e => e.IntrinsicAttributes != null
                        && e.IntrinsicAttributes.TryGetValue("transactionName", out var name)
                        && name is string transactionName
                        && (transactionName.EndsWith("/GetEmpty", StringComparison.Ordinal) || transactionName.EndsWith("/Browse", StringComparison.Ordinal)))
            .ToList();

        var unexpectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new() { metricName = @"^Errors/.*/(GetEmpty|Browse)$", IsRegexName = true }
        };

        NrAssert.Multiple(
            () => Assert.True(errorsForOperation.Count == 0, "GetEmpty and Browse should not produce error events."),
            () => Assertions.MetricsDoNotExist(unexpectedMetrics, metrics)
        );
    }

    [Fact]
    public void ProduceSpanHasMessagingAttributes()
    {
        var produceSpan = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/IBMMQ/Queue/Produce/Named/{Queue}");
        var tempProduceSpan = _fixture.AgentLog.TryGetSpanEvent("MessageBroker/IBMMQ/Queue/Produce/Temp");
        var tempConsumeSpan = _fixture.AgentLog.TryGetSpanEvent("MessageBroker/IBMMQ/Queue/Consume/Temp");

        Assert.NotNull(produceSpan);
        var attributes = produceSpan.GetByType(SpanEventAttributeType.Agent);
        var queueManagerId = attributes.TryGetValue("messaging.ibmmq.queue_manager.id", out var id) ? id as string : null;

        NrAssert.Multiple(
            () => Assert.Equal("ibmmq", attributes["messaging.system"] as string),
            () => Assert.Equal(Queue, attributes["messaging.destination.name"] as string),
            () => Assert.False(string.IsNullOrEmpty(queueManagerId), "messaging.ibmmq.queue_manager.id should not be empty."),
            () => Assert.Equal(queueManagerId?.TrimEnd(), queueManagerId),
            () => Assert.Equal("DOTNETQM", attributes["messaging.ibmmq.queue_manager.name"] as string),
            () => Assert.NotNull(tempProduceSpan),
            () => Assertions.SpanEventDoesNotHaveAttributes(new[] { "messaging.destination.name" }, SpanEventAttributeType.Agent, tempProduceSpan),
            () => Assert.NotNull(tempConsumeSpan),
            () => Assertions.SpanEventDoesNotHaveAttributes(new[] { "messaging.destination.name" }, SpanEventAttributeType.Agent, tempConsumeSpan)
        );
    }

    // Two Get transactions take messages with inserted headers. The browse, the empty get, and the transactions that put before they get accept none.
    [Fact]
    public void GetTransactionsAcceptInsertedHeaders()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        Assertions.MetricsExist(new List<Assertions.ExpectedMetric>
        {
            new() { metricName = "Supportability/TraceContext/Accept/Success", CallCountAllHarvests = 2 }
        }, metrics);
    }

    // The classic client reports the alias name as opened, not the target queue name.
    [Fact]
    public void AliasQueueIsNamedAsOpened()
    {
        var unscoped = _fixture.AgentLog.GetMetrics().Where(m => m.MetricSpec.Scope == null).ToList();
        var asOpened = CountsByName(unscoped, $"^MessageBroker/IBMMQ/Queue/Produce/Named/{Regex.Escape(AliasAsOpened)}$");
        var target = CountsByName(unscoped, $"^MessageBroker/IBMMQ/Queue/Produce/Named/{Regex.Escape(AliasTarget)}$");

        NrAssert.Multiple(
            () => Assert.True(asOpened.Count == 1 && asOpened.Values.Single() == 1, $"Expected one produce metric for {AliasAsOpened} with count 1. Found: {asOpened.Count}"),
            () => Assert.True(target.Count == 0, $"Expected no produce metric for {AliasTarget}. Found: {target.Count}")
        );
    }

    private static Dictionary<string, ulong> CountsByName(IEnumerable<Metric> metrics, string namePattern)
    {
        var counts = new Dictionary<string, ulong>();
        foreach (var metric in metrics.Where(m => Regex.IsMatch(m.MetricSpec.Name, namePattern)))
        {
            counts.TryGetValue(metric.MetricSpec.Name, out var current);
            counts[metric.MetricSpec.Name] = current + metric.Values.CallCount;
        }

        return counts;
    }
}

[Trait("Platform", "WindowsOnly")]
public class IbmMqTestsFW462 : IbmMqTestsBase<ConsoleDynamicMethodFixtureFW462>
{
    public IbmMqTestsFW462(ConsoleDynamicMethodFixtureFW462 fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class IbmMqTestsFW471 : IbmMqTestsBase<ConsoleDynamicMethodFixtureFW471>
{
    public IbmMqTestsFW471(ConsoleDynamicMethodFixtureFW471 fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class IbmMqTestsFW48 : IbmMqTestsBase<ConsoleDynamicMethodFixtureFW48>
{
    public IbmMqTestsFW48(ConsoleDynamicMethodFixtureFW48 fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

public class IbmMqTestsCoreOldest : IbmMqTestsBase<ConsoleDynamicMethodFixtureCoreOldest>
{
    public IbmMqTestsCoreOldest(ConsoleDynamicMethodFixtureCoreOldest fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

public class IbmMqTestsCoreLatest : IbmMqTestsBase<ConsoleDynamicMethodFixtureCoreLatest>
{
    public IbmMqTestsCoreLatest(ConsoleDynamicMethodFixtureCoreLatest fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}
