// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.Agent.Extensions.Helpers;

public static class RabbitMqSemanticConventions
{
    public const string DefaultExchangeName = "amq.default";

    public static string GetProduceDestinationName(string exchange, string routingKey)
    {
        var hasExchange = !string.IsNullOrEmpty(exchange);
        var hasRoutingKey = !string.IsNullOrEmpty(routingKey);

        if (hasExchange && hasRoutingKey)
        {
            return string.Concat(exchange, ":", routingKey);
        }

        if (hasExchange)
        {
            return exchange;
        }

        return hasRoutingKey ? routingKey : DefaultExchangeName;
    }

    public static string GetConsumeDestinationName(string exchange, string routingKey, string queue)
    {
        // A routing key equal to the queue name is the same value, so keep only the queue.
        if (string.Equals(routingKey, queue, StringComparison.Ordinal))
        {
            routingKey = null;
        }

        var name = string.Empty;
        name = Append(name, exchange);
        name = Append(name, routingKey);
        name = Append(name, queue);

        return name.Length == 0 ? null : name;
    }

    private static string Append(string name, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return name;
        }

        return name.Length == 0 ? value : string.Concat(name, ":", value);
    }
}
