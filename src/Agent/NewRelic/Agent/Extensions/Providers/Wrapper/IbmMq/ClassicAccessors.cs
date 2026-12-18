// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using NewRelic.Agent.Extensions.Helpers.IbmMq;

namespace NewRelic.Providers.Wrapper.IbmMq;

internal static class ClassicAccessors
{
    private const string TopicTypeFullName = "IBM.WMQ.MQTopic";

    private static readonly ConcurrentDictionary<Type, bool> _topicTypes = new ConcurrentDictionary<Type, bool>();
    private static readonly Func<Type, bool> _topicTypeFactory = IsTopicType;

    public static readonly IbmMqMemberAccessor<string> Name = new("IBM.WMQ.MQManagedObject", "name", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<string> ObjectName = new("IBM.WMQ.MQManagedObject", "objectName", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<object> QueueManager = new("IBM.WMQ.MQManagedObject", "qMgr", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<object> Hconn = new("IBM.WMQ.MQQueueManager", "hConn", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<int> GetOptions = new("IBM.WMQ.MQGetMessageOptions", "Options", IbmMqMemberKind.Property);
    public static readonly IbmMqMemberAccessor<int> ReasonCode = new("IBM.WMQ.MQException", "reason", IbmMqMemberKind.Field);

    public static bool IsTopic(object destination)
    {
        return destination != null && _topicTypes.GetOrAdd(destination.GetType(), _topicTypeFactory);
    }

    public static IbmMqDestination GetDestination(object destination)
    {
        if (IsTopic(destination))
        {
            ObjectName.TryGet(destination, out var topicName);
            return IbmMqDestination.ForTopic(topicName);
        }

        Name.TryGet(destination, out var name);
        if (IbmMqHelper.TrimValue(name) == null)
        {
            ObjectName.TryGet(destination, out name);
        }

        return IbmMqDestination.ForQueue(name);
    }

    public static object GetHconn(object queueManager)
    {
        return Hconn.TryGet(queueManager, out var hconn) ? hconn : null;
    }

    private static bool IsTopicType(Type type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (current.FullName == TopicTypeFullName)
            {
                return true;
            }
        }

        return false;
    }
}
