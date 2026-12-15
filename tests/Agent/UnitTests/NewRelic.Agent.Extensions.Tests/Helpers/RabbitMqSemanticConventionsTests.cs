// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Extensions.Helpers;
using NUnit.Framework;

namespace Agent.Extensions.Tests.Helpers;

[TestFixture]
public class RabbitMqSemanticConventionsTests
{
    [TestCase("ex", "rk", "ex:rk")]
    [TestCase("ex", "", "ex")]
    [TestCase("ex", null, "ex")]
    [TestCase("", "rk", "rk")]
    [TestCase(null, "rk", "rk")]
    [TestCase("", "", "amq.default")]
    [TestCase(null, null, "amq.default")]
    [TestCase("a:b", "rk", "a:b:rk")]
    public void GetProduceDestinationName_FollowsTheSendSpanRule(string exchange, string routingKey, string expected)
    {
        Assert.That(RabbitMqSemanticConventions.GetProduceDestinationName(exchange, routingKey), Is.EqualTo(expected));
    }

    [TestCase("ex", "rk", "q", "ex:rk:q")]
    [TestCase("orders", "new", "new", "orders:new")]
    [TestCase("", "orders", "orders", "orders")]
    [TestCase("logs", "", "q1", "logs:q1")]
    [TestCase("", "rk", "", "rk")]
    [TestCase("ex", "rk", "", "ex:rk")]
    [TestCase(null, null, "q", "q")]
    [TestCase(null, null, "amq.gen-abc", "amq.gen-abc")]
    [TestCase("ex", "", "", "ex")]
    [TestCase("", "", "", null)]
    [TestCase(null, null, null, null)]
    public void GetConsumeDestinationName_LeavesOutEmptyValuesAndDuplicates(string exchange, string routingKey, string queue, string expected)
    {
        Assert.That(RabbitMqSemanticConventions.GetConsumeDestinationName(exchange, routingKey, queue), Is.EqualTo(expected));
    }
}
