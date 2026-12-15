// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using NewRelic.Agent.Api;
using NewRelic.Agent.Configuration;
using NewRelic.Agent.Extensions.Helpers;
using NUnit.Framework;
using Telerik.JustMock;

namespace Agent.Extensions.Tests.Helpers;

[TestFixture]
public class RabbitMqClusterMetricsHelperTests
{
    private const string P = "MessageBroker/RabbitMQ/Cluster/rabbit@node1";

    private IAgent _agent;
    private IConfiguration _configuration;
    private List<string> _recorded;

    [SetUp]
    public void SetUp()
    {
        _recorded = new List<string>();
        _configuration = Mock.Create<IConfiguration>();
        Mock.Arrange(() => _configuration.RabbitMqClusterMetricsEnabled).Returns(true);
        _agent = Mock.Create<IAgent>();
        Mock.Arrange(() => _agent.Configuration).Returns(_configuration);
        Mock.Arrange(() => _agent.RecordCountMetric(Arg.IsAny<string>(), Arg.IsAny<long>()))
            .DoInstead((string name, long count) => _recorded.Add(count == 1 ? name : $"{name} (count {count})"));
    }

    [TestCase("rabbit@node1", "/", "orders", P + "/VHost///Produce/Exchange/orders")]
    [TestCase("rabbit@node1", "team/a", "orders", P + "/VHost/team/a/Produce/Exchange/orders")]
    [TestCase("rabbit@node1", "/", "amq.topic", P + "/VHost///Produce/Exchange/amq.topic")]
    [TestCase("rabbit@node1", "/", "a/b", null)]
    [TestCase("rabbit@node1", "/", "", null)]
    [TestCase("rabbit@node1", "/", null, null)]
    [TestCase("a/b", "/", "orders", null)]
    [TestCase("", "/", "orders", null)]
    [TestCase(null, "/", "orders", null)]
    [TestCase("rabbit@node1", "", "orders", null)]
    [TestCase("rabbit@node1", null, "orders", null)]
    public void BuildProduceExchangeMetricName_ReturnsNameOrNull(string cluster, string vhost, string exchange, string expected)
    {
        Assert.That(RabbitMqClusterMetricsHelper.BuildProduceExchangeMetricName(cluster, vhost, exchange), Is.EqualTo(expected));
    }

    [TestCase("rabbit@node1", "/", "orders", P + "/VHost///Produce/Queue/orders")]
    [TestCase("rabbit@node1", "team/a", "orders", P + "/VHost/team/a/Produce/Queue/orders")]
    [TestCase("rabbit@node1", "/", "", null)]
    [TestCase("rabbit@node1", "/", null, null)]
    [TestCase("rabbit@node1", "/", "a/b", null)]
    [TestCase("rabbit@node1", "/", "amq.gen-abc", null)]
    [TestCase("rabbit@node1", "/", "amq.rabbitmq.reply-to", null)]
    [TestCase(null, "/", "orders", null)]
    [TestCase("rabbit@node1", null, "orders", null)]
    public void BuildProduceQueueMetricName_ReturnsNameOrNull(string cluster, string vhost, string routingKey, string expected)
    {
        Assert.That(RabbitMqClusterMetricsHelper.BuildProduceQueueMetricName(cluster, vhost, routingKey), Is.EqualTo(expected));
    }

    [TestCase("rabbit@node1", "/", "orders", P + "/VHost///Consume/Queue/orders")]
    [TestCase("rabbit@node1", "team/a", "orders", P + "/VHost/team/a/Consume/Queue/orders")]
    [TestCase("rabbit@node1", "/", "", null)]
    [TestCase("rabbit@node1", "/", null, null)]
    [TestCase("rabbit@node1", "/", "a/b", null)]
    [TestCase("rabbit@node1", "/", "amq.gen-abc", null)]
    [TestCase("a/b", "/", "orders", null)]
    [TestCase("", "/", "orders", null)]
    [TestCase("rabbit@node1", "", "orders", null)]
    public void BuildConsumeQueueMetricName_ReturnsNameOrNull(string cluster, string vhost, string queue, string expected)
    {
        Assert.That(RabbitMqClusterMetricsHelper.BuildConsumeQueueMetricName(cluster, vhost, queue), Is.EqualTo(expected));
    }

    [Test]
    public void RecordProduce_RecordsNothing_WhenSettingOff()
    {
        Mock.Arrange(() => _configuration.RabbitMqClusterMetricsEnabled).Returns(false);

        RabbitMqClusterMetricsHelper.RecordProduce(_agent, "rabbit@node1", "/", "orders", "rk");

        Assert.That(_recorded, Is.Empty);
    }

    [TestCase("rk")]
    [TestCase("a/b")]
    [TestCase("")]
    public void RecordProduce_RecordsOnlyTheExchangeMetric_WhenExchangeNamed(string routingKey)
    {
        RabbitMqClusterMetricsHelper.RecordProduce(_agent, "rabbit@node1", "/", "orders", routingKey);

        Assert.That(_recorded, Is.EqualTo(new[] { P + "/VHost///Produce/Exchange/orders" }));
    }

    [TestCase("")]
    [TestCase(null)]
    public void RecordProduce_RecordsTheQueueMetric_WhenExchangeEmptyOrNull(string exchange)
    {
        RabbitMqClusterMetricsHelper.RecordProduce(_agent, "rabbit@node1", "/", exchange, "orders");

        Assert.That(_recorded, Is.EqualTo(new[] { P + "/VHost///Produce/Queue/orders" }));
    }

    [Test]
    public void RecordProduce_RecordsNothing_WhenNameIsNull()
    {
        RabbitMqClusterMetricsHelper.RecordProduce(_agent, "rabbit@node1", "/", "", "amq.gen-abc");
        RabbitMqClusterMetricsHelper.RecordProduce(_agent, "rabbit@node1", "/", "a/b", "rk");

        Assert.That(_recorded, Is.Empty);
    }

    [Test]
    public void RecordConsume_RecordsNothing_WhenSettingOff()
    {
        Mock.Arrange(() => _configuration.RabbitMqClusterMetricsEnabled).Returns(false);

        RabbitMqClusterMetricsHelper.RecordConsume(_agent, "rabbit@node1", "/", "orders");

        Assert.That(_recorded, Is.Empty);
    }

    [Test]
    public void RecordConsume_RecordsTheConsumeMetric()
    {
        RabbitMqClusterMetricsHelper.RecordConsume(_agent, "rabbit@node1", "/", "orders");

        Assert.That(_recorded, Is.EqualTo(new[] { P + "/VHost///Consume/Queue/orders" }));
    }

    [Test]
    public void RecordConsume_RecordsNothing_WhenQueueEmpty()
    {
        RabbitMqClusterMetricsHelper.RecordConsume(_agent, "rabbit@node1", "/", "");

        Assert.That(_recorded, Is.Empty);
    }
}
