// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NewRelic.Agent.Api;

namespace NewRelic.Agent.Extensions.Helpers;

public static class RabbitMqClusterMetricsHelper
{
    private const string Prefix = "MessageBroker/RabbitMQ/Cluster/";
    private const string ReservedQueuePrefix = "amq.";

    public static string BuildProduceExchangeMetricName(string cluster, string vhost, string exchange)
    {
        if (!HasValidScope(cluster, vhost) || string.IsNullOrEmpty(exchange) || ContainsSlash(exchange))
        {
            return null;
        }

        return string.Concat(Prefix, cluster, "/VHost/", vhost, "/Produce/Exchange/", exchange);
    }

    public static string BuildProduceQueueMetricName(string cluster, string vhost, string routingKey)
    {
        if (!HasValidScope(cluster, vhost) || !IsUsableQueueName(routingKey))
        {
            return null;
        }

        return string.Concat(Prefix, cluster, "/VHost/", vhost, "/Produce/Queue/", routingKey);
    }

    public static string BuildConsumeQueueMetricName(string cluster, string vhost, string queue)
    {
        if (!HasValidScope(cluster, vhost) || !IsUsableQueueName(queue))
        {
            return null;
        }

        return string.Concat(Prefix, cluster, "/VHost/", vhost, "/Consume/Queue/", queue);
    }

    public static void RecordProduce(IAgent agent, string cluster, string vhost, string exchange, string routingKey)
    {
        if (!agent.Configuration.RabbitMqClusterMetricsEnabled)
        {
            return;
        }

        var name = string.IsNullOrEmpty(exchange)
            ? BuildProduceQueueMetricName(cluster, vhost, routingKey)
            : BuildProduceExchangeMetricName(cluster, vhost, exchange);

        if (name != null)
        {
            agent.RecordCountMetric(name);
        }
    }

    public static void RecordConsume(IAgent agent, string cluster, string vhost, string queue)
    {
        if (!agent.Configuration.RabbitMqClusterMetricsEnabled)
        {
            return;
        }

        var name = BuildConsumeQueueMetricName(cluster, vhost, queue);
        if (name != null)
        {
            agent.RecordCountMetric(name);
        }
    }

    private static bool HasValidScope(string cluster, string vhost)
    {
        return !string.IsNullOrEmpty(cluster) && !string.IsNullOrEmpty(vhost) && !ContainsSlash(cluster);
    }

    private static bool IsUsableQueueName(string name)
    {
        return !string.IsNullOrEmpty(name) && !ContainsSlash(name) && !name.StartsWith(ReservedQueuePrefix, StringComparison.Ordinal);
    }

    private static bool ContainsSlash(string value)
    {
        return value.IndexOf('/') >= 0;
    }
}
