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

public abstract class IbmMqXmsTestsBase<TFixture> : NewRelicIntegrationTest<TFixture> where TFixture : ConsoleDynamicMethodFixture
{
    private const string Queue = "DEV.QUEUE.3";
    private const string Topic = "dev/";
    private const string ScopeBase = "OtherTransaction/Custom/MultiFunctionApplicationHelpers.NetStandardLibraries.IbmMq.IbmMqXmsExerciser";
    private const string NamedPushTransaction = "OtherTransaction/Message/IBMMQ/Queue/Named/" + Queue;
    private const string TempPushTransaction = "OtherTransaction/Message/IBMMQ/Queue/Temp";

    private readonly ConsoleDynamicMethodFixture _fixture;

    protected IbmMqXmsTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;

        _fixture.AddCommand("IbmMqXmsExerciser Connect");
        _fixture.AddCommand($"IbmMqXmsExerciser Drain {Queue}");
        _fixture.AddCommand($"IbmMqXmsExerciser Send {Queue} x1");
        _fixture.AddCommand($"IbmMqXmsExerciser Receive {Queue}");
        _fixture.AddCommand($"IbmMqXmsExerciser ReceiveNoWait {Queue}");
        _fixture.AddCommand("IbmMqXmsExerciser SendToTemporaryQueue x2");
        _fixture.AddCommand($"IbmMqXmsExerciser PublishAndReceive {Topic} x3");
        _fixture.AddCommand($"IbmMqXmsExerciser StartListener {Queue}");
        _fixture.AddCommand($"IbmMqXmsExerciser SendForListener queue://DOTNETQM/{Queue}?persistence=1 x4");

        _fixture.AddActions
        (
            setupConfiguration: () =>
            {
                new NewRelicConfigModifier(fixture.DestinationNewRelicConfigFilePath)
                    .ForceTransactionTraces()
                    .ConfigureFasterMetricsHarvestCycle(15)
                    .ConfigureFasterSpanEventsHarvestCycle(20)
                    .SetLogLevel("Finest")
                    .SetIbmMqQueueManagerMetricsEnabled(true)
                    .SetIbmMqInsertDistributedTraceHeaders(true);
            },
            exerciseApplication: () =>
            {
                // The listener runs on an XMS thread, so wait for each push transaction before the next step.
                WaitForTransaction(NamedPushTransaction);
                _fixture.SendCommand("IbmMqXmsExerciser SendToTemporaryQueueListener x5");
                WaitForTransaction(TempPushTransaction);
                _fixture.SendCommand("IbmMqXmsExerciser StopListener");
                _fixture.SendCommand("IbmMqXmsExerciser Disconnect");

                // Two metric harvests, so the commands cannot straddle the only harvest read.
                _fixture.AgentLog.WaitForLogLines(AgentLogBase.MetricDataLogLineRegex, TimeSpan.FromMinutes(2), 2);
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.SpanEventDataLogLineRegex, TimeSpan.FromMinutes(1));
            }
        );

        _fixture.Initialize();
    }

    private void WaitForTransaction(string transactionName)
    {
        _fixture.AgentLog.WaitForLogLine(
            AgentLogBase.FinestLogLinePrefixRegex + @"Transaction \S+ \(" + Regex.Escape(transactionName) + @"\) transform completed\.",
            TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void QueueTopicAndTempMetrics()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Produce/Named/{Queue}", CallCountAllHarvests = 2 },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Produce/Named/{Queue}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/Send" },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Produce/Named/{Queue}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/SendForListener" },

            new() { metricName = $"MessageBroker/IBMMQ/Queue/Consume/Named/{Queue}", CallCountAllHarvests = 3 },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Consume/Named/{Queue}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/Receive" },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Consume/Named/{Queue}", CallCountAllHarvests = 1, metricScope = $"{ScopeBase}/ReceiveNoWait" },
            new() { metricName = $"MessageBroker/IBMMQ/Queue/Consume/Named/{Queue}", CallCountAllHarvests = 1, metricScope = NamedPushTransaction },

            new() { metricName = "MessageBroker/IBMMQ/Queue/Produce/Temp", CallCountAllHarvests = 2 },
            new() { metricName = "MessageBroker/IBMMQ/Queue/Consume/Temp", CallCountAllHarvests = 2 },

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

        var produce = CountsByName(unscoped, @"^MessageBroker/IBMMQ/QueueManager/[^/]+/Produce/Queue/DEV\.QUEUE\.3$");
        var consume = CountsByName(unscoped, @"^MessageBroker/IBMMQ/QueueManager/[^/]+/Consume/Queue/DEV\.QUEUE\.3$");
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
    public void ListenerTransactionsAreNamedForTheDestination()
    {
        var transactionNames = _fixture.AgentLog.GetTransactionEvents()
            .Select(e => e.IntrinsicAttributes?["name"]?.ToString())
            .Where(name => name != null)
            .ToList();

        NrAssert.Multiple(
            () => Assert.True(transactionNames.Count(name => name == NamedPushTransaction) == 1, $"Expected one {NamedPushTransaction} transaction."),
            () => Assert.True(transactionNames.Count(name => name == TempPushTransaction) == 1, $"Expected one {TempPushTransaction} transaction."),
            () => Assert.True(transactionNames.All(name => !name.Contains("TempQueue")), "No transaction name should contain TempQueue.")
        );
    }

    [Fact]
    public void ListenerTransactionAcceptsInsertedHeaders()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();
        var events = _fixture.AgentLog.GetTransactionEvents().ToList();

        var sendTraceId = TraceIdOf(events, $"{ScopeBase}/SendForListener");
        var pushTraceId = TraceIdOf(events, NamedPushTransaction);

        NrAssert.Multiple(
            () => Assertions.MetricsExist(new List<Assertions.ExpectedMetric> { new() { metricName = "Supportability/TraceContext/Accept/Success" } }, metrics),
            () => Assert.False(string.IsNullOrEmpty(sendTraceId), "The SendForListener transaction has no trace ID."),
            () => Assert.Equal(sendTraceId, pushTraceId)
        );
    }

    [Fact]
    public void ReceiveNoWaitHasNoErrors()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();
        var errorEvents = _fixture.AgentLog.GetErrorEvents().ToList();

        var errorsForOperation = errorEvents
            .Where(e => e.IntrinsicAttributes != null
                        && e.IntrinsicAttributes.TryGetValue("transactionName", out var name)
                        && name is string transactionName
                        && transactionName.EndsWith("/ReceiveNoWait", StringComparison.Ordinal))
            .ToList();

        var unexpectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new() { metricName = @"^Errors/.*/ReceiveNoWait$", IsRegexName = true }
        };

        NrAssert.Multiple(
            () => Assert.True(errorsForOperation.Count == 0, "ReceiveNoWait should not produce error events."),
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

    private static string TraceIdOf(IEnumerable<TransactionEvent> events, string transactionName)
    {
        return events
            .FirstOrDefault(e => e.IntrinsicAttributes?["name"]?.ToString() == transactionName)
            ?.IntrinsicAttributes?["traceId"]?.ToString();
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
public class IbmMqXmsTestsFW462 : IbmMqXmsTestsBase<ConsoleDynamicMethodFixtureFW462>
{
    public IbmMqXmsTestsFW462(ConsoleDynamicMethodFixtureFW462 fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class IbmMqXmsTestsFW471 : IbmMqXmsTestsBase<ConsoleDynamicMethodFixtureFW471>
{
    public IbmMqXmsTestsFW471(ConsoleDynamicMethodFixtureFW471 fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class IbmMqXmsTestsFW48 : IbmMqXmsTestsBase<ConsoleDynamicMethodFixtureFW48>
{
    public IbmMqXmsTestsFW48(ConsoleDynamicMethodFixtureFW48 fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

public class IbmMqXmsTestsCoreOldest : IbmMqXmsTestsBase<ConsoleDynamicMethodFixtureCoreOldest>
{
    public IbmMqXmsTestsCoreOldest(ConsoleDynamicMethodFixtureCoreOldest fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}

public class IbmMqXmsTestsCoreLatest : IbmMqXmsTestsBase<ConsoleDynamicMethodFixtureCoreLatest>
{
    public IbmMqXmsTestsCoreLatest(ConsoleDynamicMethodFixtureCoreLatest fixture, ITestOutputHelper output) : base(fixture, output)
    {
    }
}
