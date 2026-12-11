// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Providers.Wrapper;
using NUnit.Framework;

namespace Agent.Extensions.Tests.Helpers.IbmMq;

[TestFixture]
public class IbmMqDestinationTests
{
    [Test]
    public void ForQueue_TrimsTrailingSpaces()
    {
        var destination = IbmMqDestination.ForQueue("ORDERS.IN" + new string(' ', 39));

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.Queue));
            Assert.That(destination.Name, Is.EqualTo("ORDERS.IN"));
            Assert.That(destination.IsRelationshipEligible, Is.True);
        });
    }

    [Test]
    public void ForQueue_DynamicName_IsTempQueueWithNoName()
    {
        var destination = IbmMqDestination.ForQueue("AMQ.5F2A1C0020000801" + new string(' ', 28));

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.TempQueue));
            Assert.That(destination.Name, Is.Null);
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void ForQueue_EmptyName_HasNoName()
    {
        var destination = IbmMqDestination.ForQueue("   ");

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.Queue));
            Assert.That(destination.Name, Is.Null);
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void ForQueue_NameWithSlash_IsNotEligible()
    {
        var destination = IbmMqDestination.ForQueue("A/B");

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.Queue));
            Assert.That(destination.Name, Is.EqualTo("A/B"));
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void ForTopic_IsNeverEligible()
    {
        var named = IbmMqDestination.ForTopic("DEV.BASE.TOPIC");
        var empty = IbmMqDestination.ForTopic("");

        Assert.Multiple(() =>
        {
            Assert.That(named.Type, Is.EqualTo(MessageBrokerDestinationType.Topic));
            Assert.That(named.Name, Is.EqualTo("DEV.BASE.TOPIC"));
            Assert.That(named.IsRelationshipEligible, Is.False);
            Assert.That(empty.Type, Is.EqualTo(MessageBrokerDestinationType.Topic));
            Assert.That(empty.Name, Is.Null);
            Assert.That(empty.IsRelationshipEligible, Is.False);
        });
    }

    [TestCase("DEV.BASE.TOPIC", "dev/orders", "DEV.BASE.TOPIC")]
    [TestCase("DEV.BASE.TOPIC   ", null, "DEV.BASE.TOPIC")]
    [TestCase("", "dev/orders   ", "dev/orders")]
    [TestCase(null, "dev/orders", "dev/orders")]
    [TestCase("   ", "   ", null)]
    [TestCase(null, null, null)]
    public void ForTopic_WithTopicString_UsesTheObjectNameThenTheTopicString(string objectName, string topicString, string expectedName)
    {
        var destination = IbmMqDestination.ForTopic(objectName, topicString);

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.Topic));
            Assert.That(destination.Name, Is.EqualTo(expectedName));
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void TransactionDestinationType_MapsTemporaryTypesToThePlainType()
    {
        Assert.Multiple(() =>
        {
            Assert.That(IbmMqDestination.TemporaryQueue.TransactionDestinationType, Is.EqualTo(MessageBrokerDestinationType.Queue));
            Assert.That(IbmMqDestination.TemporaryTopic.TransactionDestinationType, Is.EqualTo(MessageBrokerDestinationType.Topic));
        });
    }

    [Test]
    public void TransactionDestinationType_LeavesNamedTypesUnchanged()
    {
        Assert.Multiple(() =>
        {
            Assert.That(IbmMqDestination.ForQueue("ORDERS.IN").TransactionDestinationType, Is.EqualTo(MessageBrokerDestinationType.Queue));
            Assert.That(IbmMqDestination.ForTopic("DEV.BASE.TOPIC").TransactionDestinationType, Is.EqualTo(MessageBrokerDestinationType.Topic));
        });
    }

    [Test]
    public void TemporaryQueueAndTopic_HaveNoName()
    {
        Assert.Multiple(() =>
        {
            Assert.That(IbmMqDestination.TemporaryQueue.Type, Is.EqualTo(MessageBrokerDestinationType.TempQueue));
            Assert.That(IbmMqDestination.TemporaryQueue.Name, Is.Null);
            Assert.That(IbmMqDestination.TemporaryQueue.IsRelationshipEligible, Is.False);
            Assert.That(IbmMqDestination.TemporaryTopic.Type, Is.EqualTo(MessageBrokerDestinationType.TempTopic));
            Assert.That(IbmMqDestination.TemporaryTopic.Name, Is.Null);
            Assert.That(IbmMqDestination.TemporaryTopic.IsRelationshipEligible, Is.False);
        });
    }
}
