// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using IBM.XMS.Admin.Objects;
using IBM.XMS.Client.Impl;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Providers.Wrapper;
using NUnit.Framework;

namespace Agent.Extensions.Tests.Helpers.IbmMq;

[TestFixture]
public class IbmMqXmsDestinationHelperTests
{
    [Test]
    public void GetDestination_ReturnsNamedQueue_ForAQueue()
    {
        var destination = IbmMqXmsDestinationHelper.GetDestination(new XmsDestinationImpl { Name = "DEV.QUEUE.1  " });

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.Queue));
            Assert.That(destination.Name, Is.EqualTo("DEV.QUEUE.1"));
            Assert.That(destination.IsRelationshipEligible, Is.True);
        });
    }

    [Test]
    public void GetDestination_ReturnsTempQueue_ForATemporaryQueue()
    {
        var destination = IbmMqXmsDestinationHelper.GetDestination(new XmsTemporaryQueueImpl { Name = "AMQ.X" });

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.TempQueue));
            Assert.That(destination.Name, Is.Null);
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void GetDestination_ReturnsTempTopic_ForATemporaryTopic()
    {
        var destination = IbmMqXmsDestinationHelper.GetDestination(new XmsTemporaryTopicImpl());

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.TempTopic));
            Assert.That(destination.Name, Is.Null);
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void GetDestination_ReturnsNamedTopic_ForATopic()
    {
        var destination = IbmMqXmsDestinationHelper.GetDestination(new MQTopic { Name = "dev/" });

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.Topic));
            Assert.That(destination.Name, Is.EqualTo("dev/"));
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void GetDestination_ReturnsTempQueue_ForADynamicName()
    {
        var destination = IbmMqXmsDestinationHelper.GetDestination(new XmsDestinationImpl { Name = "AMQ.5F3A" });

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.TempQueue));
            Assert.That(destination.Name, Is.Null);
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void GetDestination_ReturnsQueueWithNoName_ForNull()
    {
        var destination = IbmMqXmsDestinationHelper.GetDestination(null);

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.Queue));
            Assert.That(destination.Name, Is.Null);
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }

    [Test]
    public void GetDestination_ReturnsQueueWithNoName_ForAnUnknownType()
    {
        var destination = IbmMqXmsDestinationHelper.GetDestination(new object());

        Assert.Multiple(() =>
        {
            Assert.That(destination.Type, Is.EqualTo(MessageBrokerDestinationType.Queue));
            Assert.That(destination.Name, Is.Null);
            Assert.That(destination.IsRelationshipEligible, Is.False);
        });
    }
}
