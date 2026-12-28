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

namespace NewRelic.Agent.UnboundedIntegrationTests.RabbitMq.Legacy;

public abstract class RabbitMqLegacyClusterMetricsTestsBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : ConsoleDynamicMethodFixture
{
    private const int DirectCycles = 10;

    private readonly ConsoleDynamicMethodFixture _fixture;

    private readonly string _sendReceiveQueue = $"integrationClusterQueue-{Guid.NewGuid()}";

    private readonly string _directExchange = $"integrationClusterDirectExchange-{Guid.NewGuid()}";
    private readonly string _directQueue = $"integrationClusterDirectQueue-{Guid.NewGuid()}";
    private readonly string _directRoutingKey = $"integrationClusterDirectKey-{Guid.NewGuid()}";
    private readonly string _emptyQueue = $"integrationClusterEmptyQueue-{Guid.NewGuid()}";

    private readonly string _explicitExchange = $"integrationClusterExplicitExchange-{Guid.NewGuid()}";
    private readonly string _explicitQueue = $"integrationClusterExplicitQueue-{Guid.NewGuid()}";
    private readonly string _explicitRoutingKey = $"integrationClusterExplicitKey-{Guid.NewGuid()}";

    private readonly string _twoChannelExchange = $"integrationClusterTwoChannelExchange-{Guid.NewGuid()}";
    private readonly string _twoChannelQueueOne = $"integrationClusterTwoChannelQueueOne-{Guid.NewGuid()}";
    private readonly string _twoChannelQueueTwo = $"integrationClusterTwoChannelQueueTwo-{Guid.NewGuid()}";

    protected RabbitMqLegacyClusterMetricsTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;

        _fixture.AddCommand($"RabbitMQLegacyExerciser SendReceive {_sendReceiveQueue} TestMessage");
        _fixture.AddCommand("RabbitMQLegacyExerciser SendReceiveTempQueue TempQueueTestMessage");
        _fixture.AddCommand($"RabbitMQLegacyExerciser SendReceiveDirectExchangeWithEventingConsumer {_directExchange} {_directQueue} {_directRoutingKey} DirectMessage {DirectCycles}");
        _fixture.AddCommand($"RabbitMQLegacyExerciser SendReceiveWithExplicitConsumerTag {_explicitExchange} {_explicitQueue} {_explicitRoutingKey} ExplicitTagMessage");
        _fixture.AddCommand($"RabbitMQLegacyExerciser BasicGetEmptyQueue {_emptyQueue}");
        _fixture.AddCommand($"RabbitMQLegacyExerciser OneConsumerOnTwoChannels {_twoChannelExchange} {_twoChannelQueueOne} {_twoChannelQueueTwo} TwoChannelMessage");
        // This is needed to avoid a hang on shutdown in the test app
        _fixture.AddCommand("RabbitMQLegacyExerciser Shutdown");

        _fixture.AddActions
        (
            setupConfiguration: () =>
            {
                new NewRelicConfigModifier(fixture.DestinationNewRelicConfigFilePath)
                    .ForceTransactionTraces()
                    .SetRabbitMqClusterMetricsEnabled(true)
                    .SetRootSamplerAlwaysOn()
                    .ConfigureFasterMetricsHarvestCycle(15)
                    .ConfigureFasterSpanEventsHarvestCycle(15);
            },
            exerciseApplication: () =>
            {
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.MetricDataLogLineRegex, TimeSpan.FromMinutes(2));
            }
        );

        _fixture.Initialize();
    }

    [Fact]
    public void Test()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        var clusterPattern = new Regex($"^MessageBroker/RabbitMQ/Cluster/([^/]+)/VHost///Produce/Queue/{Regex.Escape(_sendReceiveQueue)}$");
        var cluster = metrics
            .Where(metric => metric.MetricSpec.Scope == null)
            .Select(metric => clusterPattern.Match(metric.MetricSpec.Name))
            .Where(match => match.Success)
            .Select(match => match.Groups[1].Value)
            .FirstOrDefault();
        // Every later name depends on the cluster, so a miss stops here, with the nearest metric names for diagnosis.
        var queueMetricNames = string.Join(", ", metrics.Select(metric => metric.MetricSpec.Name).Where(name => name.Contains(_sendReceiveQueue)).Distinct());
        Assert.False(string.IsNullOrEmpty(cluster), $"The cluster name could not be derived from the Produce/Queue metric. Metrics for the queue: {queueMetricNames}");

        var prefix = $"MessageBroker/RabbitMQ/Cluster/{cluster}/VHost///";

        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = $"{prefix}Produce/Queue/{_sendReceiveQueue}", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = $"{prefix}Consume/Queue/{_sendReceiveQueue}", CallCountAllHarvests = 1 },

            // One publish per cycle and one after the loop; one push delivery per cycle.
            new Assertions.ExpectedMetric { metricName = $"{prefix}Produce/Exchange/{_directExchange}", CallCountAllHarvests = DirectCycles + 1 },
            new Assertions.ExpectedMetric { metricName = $"{prefix}Consume/Queue/{_directQueue}", CallCountAllHarvests = DirectCycles },

            // One consumer object served both channels.
            new Assertions.ExpectedMetric { metricName = $"{prefix}Produce/Exchange/{_twoChannelExchange}", CallCountAllHarvests = 2 },
            new Assertions.ExpectedMetric { metricName = $"{prefix}Consume/Queue/{_twoChannelQueueOne}", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = $"{prefix}Consume/Queue/{_twoChannelQueueTwo}", CallCountAllHarvests = 1 },

            // The app passed its own consumer tag.
            new Assertions.ExpectedMetric { metricName = $"{prefix}Produce/Exchange/{_explicitExchange}", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = $"{prefix}Consume/Queue/{_explicitQueue}", CallCountAllHarvests = 1 },

            new Assertions.ExpectedMetric { metricName = "Supportability/MessageBroker/RabbitMQ/ClusterMetrics/DotNet/enabled", CallCountAllHarvests = 1 },
        };

        // These patterns match any cluster and virtual host, so a wrong value cannot hide a metric.
        const string anyPrefix = "^MessageBroker/RabbitMQ/Cluster/.+/VHost/.*/";
        var unexpectedMetrics = new List<Assertions.ExpectedMetric>
        {
            // A named exchange is not the default exchange.
            new Assertions.ExpectedMetric { metricName = $"{anyPrefix}Produce/Queue/{Regex.Escape(_directRoutingKey)}$", IsRegexName = true },
            // An empty BasicGet is not a consume.
            new Assertions.ExpectedMetric { metricName = $"{anyPrefix}Consume/Queue/{Regex.Escape(_emptyQueue)}$", IsRegexName = true },
            // Temp queues are not reported.
            new Assertions.ExpectedMetric { metricName = $"{anyPrefix}(Produce|Consume)/Queue/amq\\.", IsRegexName = true },
            new Assertions.ExpectedMetric { metricName = "Supportability/MessageBroker/RabbitMQ/ClusterMetrics/DotNet/disabled" },
        };

        Assertions.MetricsExist(expectedMetrics, metrics);
        Assertions.MetricsDoNotExist(unexpectedMetrics, metrics);

        var defaultProduceSpan = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Produce/Named/{_sendReceiveQueue}");
        var directProduceSpan = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Produce/Named/{_directRoutingKey}");
        var pullConsumeSpan = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Consume/Named/{_sendReceiveQueue}");
        var pushConsumeSpans = GetSpans($"MessageBroker/RabbitMQ/Queue/Consume/Named/{_directRoutingKey}");
        var explicitConsumeSpans = GetSpans($"MessageBroker/RabbitMQ/Queue/Consume/Named/{_explicitRoutingKey}");
        var emptyGetSpan = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Consume/Named/{_emptyQueue}");
        var tempProduceSpan = _fixture.AgentLog.TryGetSpanEvent("MessageBroker/RabbitMQ/Queue/Produce/Temp");
        var tempConsumeSpan = _fixture.AgentLog.TryGetSpanEvent("MessageBroker/RabbitMQ/Queue/Consume/Temp");
        var tempQueue = Attribute(tempConsumeSpan, "message.queueName");
        // The exerciser binds each two-channel queue with the routing key "{queue}-key", and the span name uses the routing key.
        var twoChannelSpansOne = GetSpans($"MessageBroker/RabbitMQ/Queue/Consume/Named/{_twoChannelQueueOne}-key");
        var twoChannelSpansTwo = GetSpans($"MessageBroker/RabbitMQ/Queue/Consume/Named/{_twoChannelQueueTwo}-key");

        NrAssert.Multiple(
            () => Assert.True(defaultProduceSpan != null, "defaultProduceSpan should not be null"),
            () => AssertClusterAndVhost(cluster, defaultProduceSpan),
            () => Assert.Equal(_sendReceiveQueue, Attribute(defaultProduceSpan, "rabbitmq.destination.routing_key")),
            () => Assert.Equal(_sendReceiveQueue, Attribute(defaultProduceSpan, "messaging.destination.name")),
            () => Assert.Equal(_sendReceiveQueue, Attribute(defaultProduceSpan, "messaging.rabbitmq.destination.routing_key")),
            () => Assert.Null(Attribute(defaultProduceSpan, "rabbitmq.exchange.name")),

            () => Assert.True(directProduceSpan != null, "directProduceSpan should not be null"),
            () => AssertClusterAndVhost(cluster, directProduceSpan),
            () => Assert.Equal(_directExchange, Attribute(directProduceSpan, "rabbitmq.exchange.name")),
            () => Assert.Equal(_directRoutingKey, Attribute(directProduceSpan, "rabbitmq.destination.routing_key")),
            () => Assert.Equal($"{_directExchange}:{_directRoutingKey}", Attribute(directProduceSpan, "messaging.destination.name")),

            () => Assert.True(pullConsumeSpan != null, "pullConsumeSpan should not be null"),
            () => AssertClusterAndVhost(cluster, pullConsumeSpan),
            () => Assert.Equal(_sendReceiveQueue, Attribute(pullConsumeSpan, "message.queueName")),
            () => Assert.Equal(_sendReceiveQueue, Attribute(pullConsumeSpan, "messaging.destination.name")),
            () => Assert.Null(Attribute(pullConsumeSpan, "rabbitmq.exchange.name")),
            () => Assert.Null(Attribute(pullConsumeSpan, "rabbitmq.destination.routing_key")),

            () => Assert.NotEmpty(pushConsumeSpans),
            () => Assert.All(pushConsumeSpans, span => AssertClusterAndVhost(cluster, span)),
            () => Assert.All(pushConsumeSpans, span => Assert.Equal(_directQueue, Attribute(span, "message.queueName"))),
            () => Assert.All(pushConsumeSpans, span => Assert.Equal($"{_directExchange}:{_directRoutingKey}:{_directQueue}", Attribute(span, "messaging.destination.name"))),
            () => Assert.All(pushConsumeSpans, span => Assert.Null(Attribute(span, "rabbitmq.exchange.name"))),
            () => Assert.All(pushConsumeSpans, span => Assert.Null(Attribute(span, "rabbitmq.destination.routing_key"))),

            () => Assert.NotEmpty(explicitConsumeSpans),
            () => Assert.All(explicitConsumeSpans, span => AssertClusterAndVhost(cluster, span)),
            () => Assert.All(explicitConsumeSpans, span => Assert.Equal(_explicitQueue, Attribute(span, "message.queueName"))),
            () => Assert.All(explicitConsumeSpans, span => Assert.Equal($"{_explicitExchange}:{_explicitRoutingKey}:{_explicitQueue}", Attribute(span, "messaging.destination.name"))),
            () => Assert.All(explicitConsumeSpans, span => Assert.Null(Attribute(span, "rabbitmq.exchange.name"))),
            () => Assert.All(explicitConsumeSpans, span => Assert.Null(Attribute(span, "rabbitmq.destination.routing_key"))),

            () => Assert.True(emptyGetSpan != null, "emptyGetSpan should not be null"),
            () => AssertClusterAndVhost(cluster, emptyGetSpan),
            () => Assert.Equal(_emptyQueue, Attribute(emptyGetSpan, "message.queueName")),
            () => Assert.Equal(_emptyQueue, Attribute(emptyGetSpan, "messaging.destination.name")),
            () => Assert.Null(Attribute(emptyGetSpan, "rabbitmq.destination.routing_key")),

            () => Assert.True(tempProduceSpan != null, "tempProduceSpan should not be null"),
            () => AssertClusterAndVhost(cluster, tempProduceSpan),
            () => Assert.Null(Attribute(tempProduceSpan, "rabbitmq.exchange.name")),
            () => Assert.Equal(tempQueue, Attribute(tempProduceSpan, "rabbitmq.destination.routing_key")),

            () => Assert.True(tempConsumeSpan != null, "tempConsumeSpan should not be null"),
            () => AssertClusterAndVhost(cluster, tempConsumeSpan),
            () => Assert.StartsWith("amq.", tempQueue),
            () => Assert.Equal(tempQueue, Attribute(tempConsumeSpan, "messaging.destination.name")),
            () => Assert.Null(Attribute(tempConsumeSpan, "rabbitmq.destination.routing_key")),

            () => Assert.NotEmpty(twoChannelSpansOne),
            () => Assert.All(twoChannelSpansOne, span => AssertClusterAndVhost(cluster, span)),
            () => Assert.All(twoChannelSpansOne, span => Assert.Equal(_twoChannelQueueOne, Attribute(span, "message.queueName"))),
            () => Assert.NotEmpty(twoChannelSpansTwo),
            () => Assert.All(twoChannelSpansTwo, span => AssertClusterAndVhost(cluster, span)),
            () => Assert.All(twoChannelSpansTwo, span => Assert.Equal(_twoChannelQueueTwo, Attribute(span, "message.queueName")))
        );
    }

    private List<SpanEvent> GetSpans(string name)
    {
        return _fixture.AgentLog.GetSpanEvents()
            .Where(span => span?.IntrinsicAttributes?["type"]?.ToString() == "Span" && span.IntrinsicAttributes["name"]?.ToString() == name)
            .ToList();
    }

    private static string Attribute(SpanEvent span, string name)
    {
        return span?.AgentAttributes?.TryGetValue(name, out var value) == true ? value?.ToString() : null;
    }

    private static void AssertClusterAndVhost(string cluster, SpanEvent span)
    {
        Assert.Equal(cluster, Attribute(span, "rabbitmq.cluster.name"));
        Assert.Equal("/", Attribute(span, "rabbitmq.vhost.name"));
    }
}

[Trait("Platform", "WindowsOnly")]
public class RabbitMqLegacyClusterMetricsTestsFWLatest : RabbitMqLegacyClusterMetricsTestsBase<ConsoleDynamicMethodFixtureFWLatest>
{
    public RabbitMqLegacyClusterMetricsTestsFWLatest(ConsoleDynamicMethodFixtureFWLatest fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RabbitMqLegacyClusterMetricsTestsFW48 : RabbitMqLegacyClusterMetricsTestsBase<ConsoleDynamicMethodFixtureFW48>
{
    public RabbitMqLegacyClusterMetricsTestsFW48(ConsoleDynamicMethodFixtureFW48 fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RabbitMqLegacyClusterMetricsTestsFW462 : RabbitMqLegacyClusterMetricsTestsBase<ConsoleDynamicMethodFixtureFW462>
{
    public RabbitMqLegacyClusterMetricsTestsFW462(ConsoleDynamicMethodFixtureFW462 fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RabbitMqLegacyClusterMetricsTestsCoreOldest : RabbitMqLegacyClusterMetricsTestsBase<ConsoleDynamicMethodFixtureCoreOldest>
{
    public RabbitMqLegacyClusterMetricsTestsCoreOldest(ConsoleDynamicMethodFixtureCoreOldest fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
