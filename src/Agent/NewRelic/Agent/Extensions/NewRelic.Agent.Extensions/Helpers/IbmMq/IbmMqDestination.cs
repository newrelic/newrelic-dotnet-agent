// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Agent.Extensions.Helpers.IbmMq;

public readonly struct IbmMqDestination
{
    public static readonly IbmMqDestination TemporaryQueue = new IbmMqDestination(MessageBrokerDestinationType.TempQueue, null);
    public static readonly IbmMqDestination TemporaryTopic = new IbmMqDestination(MessageBrokerDestinationType.TempTopic, null);

    public MessageBrokerDestinationType Type { get; }

    public string Name { get; }

    // ForBrokerTransaction does not map temporary types, so a temporary type is named .../Temp. Map it to the plain type.
    public MessageBrokerDestinationType TransactionDestinationType => Type switch
    {
        MessageBrokerDestinationType.TempQueue => MessageBrokerDestinationType.Queue,
        MessageBrokerDestinationType.TempTopic => MessageBrokerDestinationType.Topic,
        _ => Type
    };

    public bool IsRelationshipEligible =>
        Type == MessageBrokerDestinationType.Queue && Name != null && Name.IndexOf('/') < 0;

    private IbmMqDestination(MessageBrokerDestinationType type, string name)
    {
        Type = type;
        Name = name;
    }

    public static IbmMqDestination ForQueue(string rawName)
    {
        var name = IbmMqHelper.TrimValue(rawName);
        return IbmMqHelper.IsDynamicQueueName(name)
            ? TemporaryQueue
            : new IbmMqDestination(MessageBrokerDestinationType.Queue, name);
    }

    public static IbmMqDestination ForTopic(string rawName)
    {
        return new IbmMqDestination(MessageBrokerDestinationType.Topic, IbmMqHelper.TrimValue(rawName));
    }

    public static IbmMqDestination ForTopic(string rawObjectName, string rawTopicString)
    {
        return new IbmMqDestination(MessageBrokerDestinationType.Topic, IbmMqHelper.TrimValue(rawObjectName) ?? IbmMqHelper.TrimValue(rawTopicString));
    }
}
