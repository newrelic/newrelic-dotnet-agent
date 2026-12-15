// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Api.Experimental;
using NewRelic.Agent.Core.Attributes;
using NewRelic.Agent.Core.Metrics;

namespace NewRelic.Agent.Core.Segments;

public class RabbitMqSegmentData : MessageBrokerSegmentData, IRabbitMqSegmentData
{
    public string QueueName { get; set; }

    public string ExchangeName { get; set; }

    public string ClusterName { get; set; }

    public string VirtualHostName { get; set; }

    public string SemanticConventionsDestinationName { get; set; }

    public string RabbitMqRoutingKey { get; set; }

    public RabbitMqSegmentData(string vendor, string destination,
        MetricNames.MessageBrokerDestinationType destinationType, MetricNames.MessageBrokerAction action,
        string messagingSystemName = null, string cloudAccountId = null, string cloudRegion = null,
        string serverAddress = null, int? serverPort = null, string routingKey = null)
        : base(vendor, destination, destinationType, action, messagingSystemName, cloudAccountId, cloudRegion, serverAddress, serverPort, routingKey)
    {
    }

    public override void SetSpanTypeSpecificAttributes(SpanAttributeValueCollection attribVals)
    {
        base.SetSpanTypeSpecificAttributes(attribVals);

        if (Action == MetricNames.MessageBrokerAction.Produce)
        {
            SetAttribute(AttribDefs.RabbitMqClusterName, attribVals, ClusterName);
            SetAttribute(AttribDefs.RabbitMqVhostName, attribVals, VirtualHostName);
            SetAttribute(AttribDefs.RabbitMqExchangeName, attribVals, ExchangeName);
            SetAttribute(AttribDefs.RabbitMqDestinationRoutingKey, attribVals, RabbitMqRoutingKey);
        }
        else if (Action == MetricNames.MessageBrokerAction.Consume && !string.IsNullOrEmpty(QueueName))
        {
            // Cluster and vhost identify the queue, so they are only sent when the queue name is known.
            SetAttribute(AttribDefs.RabbitMqClusterName, attribVals, ClusterName);
            SetAttribute(AttribDefs.RabbitMqVhostName, attribVals, VirtualHostName);
        }
    }

    protected override string GetConsumeQueueName()
    {
        return string.IsNullOrEmpty(QueueName) ? base.GetConsumeQueueName() : QueueName;
    }

    protected override string GetMessagingDestinationName()
    {
        var isProduceOrConsume = Action == MetricNames.MessageBrokerAction.Produce || Action == MetricNames.MessageBrokerAction.Consume;
        return isProduceOrConsume && !string.IsNullOrEmpty(SemanticConventionsDestinationName)
            ? SemanticConventionsDestinationName
            : base.GetMessagingDestinationName();
    }

    private static void SetAttribute(AttributeDefinition<string, string> attribute, SpanAttributeValueCollection attribVals, string value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            attribute.TrySetValue(attribVals, value);
        }
    }
}
