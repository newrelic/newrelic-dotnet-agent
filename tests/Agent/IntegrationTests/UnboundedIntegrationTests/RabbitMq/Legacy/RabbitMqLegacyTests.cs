// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System;
using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using NewRelic.Testing.Assertions;
using Xunit;


namespace NewRelic.Agent.UnboundedIntegrationTests.RabbitMq.Legacy;

public abstract class RabbitMqLegacyTestsBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : ConsoleDynamicMethodFixture
{
    // With the setting off nothing is captured, so one cycle is enough.
    private const int DirectCycles = 1;

    private readonly ConsoleDynamicMethodFixture _fixture;

    private readonly string _sendReceiveQueue = $"integrationTestQueue-{Guid.NewGuid()}";
    private readonly string _purgeQueue = $"integrationPurgeTestQueue-{Guid.NewGuid()}";
    private readonly string _testExchangeName = $"integrationTestExchange-{Guid.NewGuid()}";
    // The topic name has to contain a '.' character.  See https://www.rabbitmq.com/tutorials/tutorial-five-dotnet.html
    private readonly string _sendReceiveTopic = "SendReceiveTopic.Topic";

    private readonly string _directExchange = $"integrationDirectExchange-{Guid.NewGuid()}";
    private readonly string _directQueue = $"integrationDirectQueue-{Guid.NewGuid()}";
    private readonly string _directRoutingKey = $"integrationDirectKey-{Guid.NewGuid()}";
    private readonly string _emptyQueue = $"integrationEmptyQueue-{Guid.NewGuid()}";
    // Never declared on the broker.
    private readonly string _missingQueue = $"integrationMissingQueue-{Guid.NewGuid()}";

    private readonly string _metricScopeBase = "OtherTransaction/Custom/MultiFunctionApplicationHelpers.NetStandardLibraries.RabbitMQ.RabbitMQLegacyExerciser";

    protected RabbitMqLegacyTestsBase(TFixture fixture, ITestOutputHelper output)  : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;


        _fixture.AddCommand($"RabbitMQLegacyExerciser SendReceive {_sendReceiveQueue} TestMessage");
        _fixture.AddCommand($"RabbitMQLegacyExerciser SendReceiveTempQueue TempQueueTestMessage");
        _fixture.AddCommand($"RabbitMQLegacyExerciser QueuePurge {_purgeQueue}");
        _fixture.AddCommand($"RabbitMQLegacyExerciser SendReceiveTopic {_testExchangeName} {_sendReceiveTopic} TopicTestMessage");
        _fixture.AddCommand($"RabbitMQLegacyExerciser SendReceiveDirectExchangeWithEventingConsumer {_directExchange} {_directQueue} {_directRoutingKey} DirectMessage {DirectCycles}");
        _fixture.AddCommand($"RabbitMQLegacyExerciser BasicGetEmptyQueue {_emptyQueue}");
        _fixture.AddCommand($"RabbitMQLegacyExerciser BasicGetMissingQueueCaught {_missingQueue}");
        // This is needed to avoid a hang on shutdown in the test app
        _fixture.AddCommand("RabbitMQLegacyExerciser Shutdown");

        // AddActions() executes the applied actions after actions defined by the base.
        // In this case the base defines an exerciseApplication action we want to wait after.
        _fixture.AddActions
        (
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(fixture.DestinationNewRelicConfigFilePath);
                configModifier.ForceTransactionTraces();
                configModifier.SetRootSamplerAlwaysOn()
                    .ConfigureFasterSpanEventsHarvestCycle(15)
                    .ConfigureFasterMetricsHarvestCycle(15)
                    .ConfigureFasterErrorTracesHarvestCycle(15);
            },
            exerciseApplication: () =>
            {
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.MetricDataLogLineRegex, TimeSpan.FromMinutes(2));
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.ErrorTraceDataLogLineRegex, TimeSpan.FromMinutes(2));
            }
        );

        _fixture.Initialize();
    }

    [Fact]
    public void Test()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Produce/Named/{_sendReceiveQueue}", CallCountAllHarvests = 1},
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Produce/Named/{_sendReceiveQueue}", CallCountAllHarvests = 1, metricScope = $"{_metricScopeBase}/SendReceive"},

            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Consume/Named/{_sendReceiveQueue}", CallCountAllHarvests = 1},
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Consume/Named/{_sendReceiveQueue}", CallCountAllHarvests = 1, metricScope = $"{_metricScopeBase}/SendReceive"},

            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Produce/Named/{_purgeQueue}", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Produce/Named/{_purgeQueue}", CallCountAllHarvests = 1, metricScope = $"{_metricScopeBase}/QueuePurge" },

            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Purge/Named/{_purgeQueue}", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Purge/Named/{_purgeQueue}", CallCountAllHarvests = 1, metricScope = $"{_metricScopeBase}/QueuePurge" },

            new Assertions.ExpectedMetric { metricName = @"MessageBroker/RabbitMQ/Queue/Produce/Temp", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"MessageBroker/RabbitMQ/Queue/Produce/Temp", CallCountAllHarvests = 1, metricScope = $"{_metricScopeBase}/SendReceiveTempQueue"},

            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Topic/Produce/Named/{_sendReceiveTopic}", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Topic/Produce/Named/{_sendReceiveTopic}", CallCountAllHarvests = 1, metricScope = $"{_metricScopeBase}/SendReceiveTopic" },

            new Assertions.ExpectedMetric { metricName = @"MessageBroker/RabbitMQ/Queue/Consume/Temp", CallCountAllHarvests = 2 },
            new Assertions.ExpectedMetric { metricName = @"MessageBroker/RabbitMQ/Queue/Consume/Temp", CallCountAllHarvests = 1, metricScope = $"{_metricScopeBase}/SendReceiveTempQueue"},
            new Assertions.ExpectedMetric { metricName = @"MessageBroker/RabbitMQ/Queue/Consume/Temp", CallCountAllHarvests = 1, metricScope = $"{_metricScopeBase}/SendReceiveTopic" },

            // One publish per cycle and one after the loop; one delivery per cycle, named by routing key.
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Produce/Named/{_directRoutingKey}", CallCountAllHarvests = DirectCycles + 1 },
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Consume/Named/{_directRoutingKey}", CallCountAllHarvests = DirectCycles },
            new Assertions.ExpectedMetric { metricName = $"MessageBroker/RabbitMQ/Queue/Consume/Named/{_emptyQueue}", CallCountAllHarvests = 1 },

            new Assertions.ExpectedMetric { metricName = "Supportability/MessageBroker/RabbitMQ/ClusterMetrics/DotNet/disabled", CallCountAllHarvests = 1 },
        };

        var unexpectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = "^MessageBroker/RabbitMQ/Cluster/", IsRegexName = true },
            new Assertions.ExpectedMetric { metricName = "Supportability/MessageBroker/RabbitMQ/ClusterMetrics/DotNet/enabled" },
        };

        var sendReceiveTransactionEvent = _fixture.AgentLog.TryGetTransactionEvent($"{_metricScopeBase}/SendReceive");
        var sendReceiveTempQueueTransactionEvent = _fixture.AgentLog.TryGetTransactionEvent($"{_metricScopeBase}/SendReceiveTempQueue");
        var queuePurgeTransactionEvent = _fixture.AgentLog.TryGetTransactionEvent($"{_metricScopeBase}/QueuePurge");
        var sendReceiveTopicTransactionEvent = _fixture.AgentLog.TryGetTransactionEvent($"{_metricScopeBase}/SendReceiveTopic");

        var expectedTransactionTraceSegments = new List<string>
        {
            $"MessageBroker/RabbitMQ/Queue/Consume/Named/{_sendReceiveQueue}"
        };

        var transactionSample = _fixture.AgentLog.TryGetTransactionSample($"{_metricScopeBase}/SendReceive");

        var queueProduceSpanEvents = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Produce/Named/{_sendReceiveQueue}");
        var queueConsumeSpanEvents = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Consume/Named/{_sendReceiveQueue}");
        var purgeProduceSpanEvents = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Produce/Named/{_purgeQueue}");
        var tempProduceSpanEvents = _fixture.AgentLog.TryGetSpanEvent(@"MessageBroker/RabbitMQ/Queue/Produce/Temp");
        var tempConsumeSpanEvents = _fixture.AgentLog.TryGetSpanEvent(@"MessageBroker/RabbitMQ/Queue/Consume/Temp");
        var topicProduceSpanEvents = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Topic/Produce/Named/{_sendReceiveTopic}");
        var directProduceSpan = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Produce/Named/{_directRoutingKey}");
        var pushConsumeSpans = _fixture.AgentLog.GetSpanEvents()
            .Where(span => span?.IntrinsicAttributes?["name"]?.ToString() == $"MessageBroker/RabbitMQ/Queue/Consume/Named/{_directRoutingKey}")
            .ToList();
        var emptyGetSpan = _fixture.AgentLog.TryGetSpanEvent($"MessageBroker/RabbitMQ/Queue/Consume/Named/{_emptyQueue}");

        var errorTrace = _fixture.AgentLog.TryGetErrorTrace($"{_metricScopeBase}/BasicGetMissingQueueCaught");

        var unexpectedClusterAttributes = new[] { "rabbitmq.cluster.name", "rabbitmq.vhost.name", "rabbitmq.exchange.name", "rabbitmq.destination.routing_key" };

        var expectedProduceAgentAttributes = new List<string>
        {
            "server.address",
            "server.port",
            "messaging.system",
            "messaging.destination.name",
            "message.routingKey",
            "messaging.rabbitmq.destination.routing_key"
        };

        var expectedTempProduceAgentAttributes = new List<string>
        {
            "server.address",
            "server.port",
            "messaging.system",
            "message.routingKey",
            "messaging.rabbitmq.destination.routing_key"
        };

        var expectedConsumeAgentAttributes = new List<string>
        {
            "server.address",
            "server.port",
            "messaging.system",
            "messaging.destination.name",
            "message.queueName",
            "messaging.destination_publish.name",
        };

        var expectedTempConsumeAgentAttributes = new List<string>
        {
            "server.address",
            "server.port",
            "messaging.system",
        };

        var expectedIntrisicAttributes = new List<string> { "span.kind", };

        Assertions.MetricsExist(expectedMetrics, metrics);
        Assertions.MetricsDoNotExist(unexpectedMetrics, metrics);

        var setOffSpans = new List<Tests.TestSerializationHelpers.Models.SpanEvent> { queueProduceSpanEvents, queueConsumeSpanEvents, directProduceSpan, emptyGetSpan,
            tempProduceSpanEvents, tempConsumeSpanEvents, purgeProduceSpanEvents, topicProduceSpanEvents };
        setOffSpans.AddRange(pushConsumeSpans);

        NrAssert.Multiple(
            () => Assert.NotEmpty(pushConsumeSpans),
            () => Assert.All(pushConsumeSpans, span => Assert.Equal(_directRoutingKey, (string)span.AgentAttributes["message.queueName"])),
            () => Assert.All(pushConsumeSpans, span => Assert.Equal(_directRoutingKey, (string)span.AgentAttributes["messaging.destination.name"])),
            () => Assert.All(pushConsumeSpans, span => Assert.Equal("rabbitmq", (string)span.AgentAttributes["messaging.system"])),
            () => Assert.True(directProduceSpan != null, "directProduceSpan should not be null"),
            () => Assert.Equal(_directRoutingKey, (string)directProduceSpan?.AgentAttributes["messaging.destination.name"]),
            () => Assert.True(emptyGetSpan != null, "emptyGetSpan should not be null"),
            () => Assert.Equal(_emptyQueue, (string)emptyGetSpan?.AgentAttributes["message.queueName"]),
            () => Assert.All(setOffSpans, span => Assertions.SpanEventDoesNotHaveAttributes(unexpectedClusterAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Agent, span)),
            () => Assertions.SpanEventDoesNotHaveAttributes(new[] { "message.queueName" },
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Agent, tempConsumeSpanEvents),
            () => Assert.True(errorTrace != null, "errorTrace should not be null"),
            () => Assert.Contains("OperationInterruptedException", errorTrace?.ExceptionClassName ?? string.Empty)
        );

        NrAssert.Multiple(
            () => Assert.True(sendReceiveTransactionEvent != null, "sendReceiveTransactionEvent should not be null"),
            () => Assert.True(sendReceiveTempQueueTransactionEvent != null, "sendReceiveTempQueueTransactionEvent should not be null"),
            () => Assert.True(queuePurgeTransactionEvent != null, "queuePurgeTransactionEvent should not be null"),
            () => Assert.True(sendReceiveTopicTransactionEvent != null, "sendReceiveTopicTransactionEvent should not be null"),
            () => Assert.True(transactionSample != null, "transactionSample should not be null"),
            () => Assertions.TransactionTraceSegmentsExist(expectedTransactionTraceSegments, transactionSample),

            () => Assertions.SpanEventHasAttributes(expectedProduceAgentAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Agent, queueProduceSpanEvents),
            () => Assertions.SpanEventHasAttributes(expectedIntrisicAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Intrinsic, queueProduceSpanEvents),

            () => Assertions.SpanEventHasAttributes(expectedConsumeAgentAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Agent, queueConsumeSpanEvents),
            () => Assertions.SpanEventHasAttributes(expectedIntrisicAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Intrinsic, queueConsumeSpanEvents),

            () => Assertions.SpanEventHasAttributes(expectedProduceAgentAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Agent, purgeProduceSpanEvents),
            () => Assertions.SpanEventHasAttributes(expectedIntrisicAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Intrinsic, purgeProduceSpanEvents),

            () => Assertions.SpanEventHasAttributes(expectedTempProduceAgentAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Agent, tempProduceSpanEvents),
            () => Assertions.SpanEventHasAttributes(expectedIntrisicAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Intrinsic, tempProduceSpanEvents),

            () => Assertions.SpanEventHasAttributes(expectedTempConsumeAgentAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Agent, tempConsumeSpanEvents),
            () => Assertions.SpanEventHasAttributes(expectedIntrisicAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Intrinsic, tempConsumeSpanEvents),

            () => Assertions.SpanEventHasAttributes(expectedProduceAgentAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Agent, topicProduceSpanEvents),
            () => Assertions.SpanEventHasAttributes(expectedIntrisicAttributes,
                Tests.TestSerializationHelpers.Models.SpanEventAttributeType.Intrinsic, topicProduceSpanEvents)
        );
    }
}

[Trait("Platform", "WindowsOnly")]
public class RabbitMqLegacyTestsFWLatest : RabbitMqLegacyTestsBase<ConsoleDynamicMethodFixtureFWLatest>
{
    public RabbitMqLegacyTestsFWLatest(ConsoleDynamicMethodFixtureFWLatest fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RabbitMqLegacyTestsFW48 : RabbitMqLegacyTestsBase<ConsoleDynamicMethodFixtureFW48>
{
    public RabbitMqLegacyTestsFW48(ConsoleDynamicMethodFixtureFW48 fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RabbitMqLegacyTestsFW471 : RabbitMqLegacyTestsBase<ConsoleDynamicMethodFixtureFW471>
{
    public RabbitMqLegacyTestsFW471(ConsoleDynamicMethodFixtureFW471 fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RabbitMqLegacyTestsFW462 : RabbitMqLegacyTestsBase<ConsoleDynamicMethodFixtureFW462>
{
    public RabbitMqLegacyTestsFW462(ConsoleDynamicMethodFixtureFW462 fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RabbitMqLegacyTestsCoreOldest : RabbitMqLegacyTestsBase<ConsoleDynamicMethodFixtureCoreOldest>
{
    public RabbitMqLegacyTestsCoreOldest(ConsoleDynamicMethodFixtureCoreOldest fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
