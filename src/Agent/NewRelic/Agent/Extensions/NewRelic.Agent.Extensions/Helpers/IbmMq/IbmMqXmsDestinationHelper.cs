// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;

namespace NewRelic.Agent.Extensions.Helpers.IbmMq;

public static class IbmMqXmsDestinationHelper
{
    private const string DestinationTypeName = "IBM.XMS.Client.Impl.XmsDestinationImpl";
    private const string TemporaryQueueTypeName = "IBM.XMS.Client.Impl.XmsTemporaryQueueImpl";
    private const string TemporaryTopicTypeName = "IBM.XMS.Client.Impl.XmsTemporaryTopicImpl";
    private const string TopicTypeName = "IBM.XMS.Admin.Objects.MQTopic";

    private const int UnknownKind = 0;
    private const int QueueKind = 1;
    private const int TemporaryQueueKind = 2;
    private const int TemporaryTopicKind = 3;
    private const int TopicKind = 4;

    private static readonly ConcurrentDictionary<Type, int> _kinds = new ConcurrentDictionary<Type, int>();
    private static readonly Func<Type, int> _kindFactory = ClassifyType;
    private static readonly IbmMqMemberAccessor<string> _nameAccessor = new IbmMqMemberAccessor<string>(DestinationTypeName, "Name", IbmMqMemberKind.Property);

    public static IbmMqDestination GetDestination(object xmsDestination)
    {
        if (xmsDestination == null)
        {
            return IbmMqDestination.ForQueue(null);
        }

        switch (_kinds.GetOrAdd(xmsDestination.GetType(), _kindFactory))
        {
            case TemporaryQueueKind:
                return IbmMqDestination.TemporaryQueue;
            case TemporaryTopicKind:
                return IbmMqDestination.TemporaryTopic;
            case TopicKind:
                _nameAccessor.TryGet(xmsDestination, out var topicName);
                return IbmMqDestination.ForTopic(topicName);
            case QueueKind:
                _nameAccessor.TryGet(xmsDestination, out var queueName);
                return IbmMqDestination.ForQueue(queueName);
            default:
                return IbmMqDestination.ForQueue(null);
        }
    }

    private static int ClassifyType(Type runtimeType)
    {
        for (var type = runtimeType; type != null; type = type.BaseType)
        {
            switch (type.FullName)
            {
                case TemporaryQueueTypeName:
                    return TemporaryQueueKind;
                case TemporaryTopicTypeName:
                    return TemporaryTopicKind;
                case TopicTypeName:
                    return TopicKind;
                case DestinationTypeName:
                    return QueueKind;
            }
        }

        return UnknownKind;
    }
}
