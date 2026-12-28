// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Helpers;
using NewRelic.Reflection;

namespace NewRelic.Providers.Wrapper.RabbitMq;

/// <summary>
/// Wrapper-side glue for the push-consumer queue map. Every method catches its own failures.
/// The first failure in any method sets one shared flag that stops all capture.
/// </summary>
public static class RabbitMqConsumerTracking
{
    private const string EventingBasicConsumerTypeName = "RabbitMQ.Client.Events.EventingBasicConsumer";

    private static readonly ConcurrentDictionary<Type, Func<object, object>> _consumersGetters = new();
    private static readonly ConcurrentDictionary<Type, bool> _isEventingConsumer = new();
    private static readonly ConcurrentDictionary<Type, Func<object, object>> _closeReasonGetters = new();
    private static readonly Func<Type, Func<object, object>> _buildConsumersGetter = BuildConsumersGetter;
    private static readonly Func<Type, bool> _checkEventingConsumer = CheckEventingConsumer;
    private static readonly Func<Type, Func<object, object>> _buildCloseReasonGetter = BuildCloseReasonGetter;
    private static readonly Func<object, bool> _isChannelOpen = ReadIsOpen;

    private static volatile bool _isDisabled;
    private static volatile bool _hasWarnedMissingConsumersField;
    private static volatile bool _isCloseReasonMissing;
    private static volatile bool _hasWarnedMissingCloseReason;

    public static bool IsDisabled => _isDisabled;

    public static void SetPending(object channel, string queue, IAgent agent)
    {
        if (_isDisabled)
        {
            return;
        }

        try
        {
            RabbitMqConsumerQueueMap.SetPending(channel, queue);
        }
        catch (Exception exception)
        {
            Disable(exception, agent);
        }
    }

    public static bool TryTakePending(object channel, IAgent agent, out string queue)
    {
        queue = null;
        if (_isDisabled)
        {
            return false;
        }

        try
        {
            return RabbitMqConsumerQueueMap.TakePending(channel, out queue);
        }
        catch (Exception exception)
        {
            queue = null;
            Disable(exception, agent);
            return false;
        }
    }

    public static void StoreConsumer(object channel, string consumerTag, string queue, string clusterName, string virtualHost, IAgent agent, Type channelBaseType)
    {
        if (_isDisabled)
        {
            return;
        }

        try
        {
            var getter = _consumersGetters.GetOrAdd(channelBaseType, _buildConsumersGetter);
            if (getter == null)
            {
                WarnMissingConsumersField(agent);
                return;
            }

            var dictionary = (IDictionary)getter(channel);
            object consumer;
            lock (dictionary)
            {
                consumer = dictionary[consumerTag];
            }

            if (consumer == null || !_isEventingConsumer.GetOrAdd(consumer.GetType(), _checkEventingConsumer))
            {
                return;
            }

            RabbitMqConsumerQueueMap.Store(consumer, channel, consumerTag, queue, clusterName, virtualHost);
        }
        catch (Exception exception)
        {
            Disable(exception, agent);
        }
    }

    public static void Remove(object consumer, string consumerTag, IAgent agent)
    {
        if (_isDisabled)
        {
            return;
        }

        try
        {
            RabbitMqConsumerQueueMap.Remove(consumer, consumerTag);
        }
        catch (Exception exception)
        {
            Disable(exception, agent);
        }
    }

    public static void RemoveAll(object consumer, IAgent agent)
    {
        if (_isDisabled)
        {
            return;
        }

        try
        {
            RabbitMqConsumerQueueMap.RemoveAll(consumer);
        }
        catch (Exception exception)
        {
            Disable(exception, agent);
        }
    }

    public static bool TryGetEntry(object consumer, string consumerTag, IAgent agent, out string queue, out string clusterName, out string virtualHost)
    {
        queue = null;
        clusterName = null;
        virtualHost = null;
        if (_isDisabled)
        {
            return false;
        }

        try
        {
            var found = RabbitMqConsumerQueueMap.TryGetEntry(consumer, consumerTag, _isChannelOpen, out queue, out clusterName, out virtualHost);
            if (_isCloseReasonMissing)
            {
                WarnMissingCloseReason(agent);
            }

            return found;
        }
        catch (Exception exception)
        {
            queue = null;
            clusterName = null;
            virtualHost = null;
            Disable(exception, agent);
            return false;
        }
    }

    // m_consumers is the field name on 3.5.2 to 6.0.0, _consumers on 6.1.0 to 6.8.1. A missing name is normal here.
    private static Func<object, object> BuildConsumersGetter(Type channelBaseType)
    {
        try
        {
            return VisibilityBypasser.Instance.GenerateFieldReadAccessor<object>(channelBaseType, "m_consumers");
        }
        catch (KeyNotFoundException)
        {
        }

        try
        {
            return VisibilityBypasser.Instance.GenerateFieldReadAccessor<object>(channelBaseType, "_consumers");
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static bool CheckEventingConsumer(Type consumerType)
    {
        for (var type = consumerType; type != null; type = type.BaseType)
        {
            if (type.FullName == EventingBasicConsumerTypeName)
            {
                return true;
            }
        }

        return false;
    }

    private static Func<object, object> BuildCloseReasonGetter(Type channelType)
    {
        try
        {
            return VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(channelType, "CloseReason");
        }
        catch (Exception)
        {
            _isCloseReasonMissing = true;
            return null;
        }
    }

    // IsOpen is CloseReason == null; reading CloseReason avoids boxing a bool. An unreadable channel counts as closed.
    private static bool ReadIsOpen(object channel)
    {
        try
        {
            var getter = _closeReasonGetters.GetOrAdd(channel.GetType(), _buildCloseReasonGetter);
            return getter != null && getter(channel) == null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void WarnMissingConsumersField(IAgent agent)
    {
        if (_hasWarnedMissingConsumersField)
        {
            return;
        }

        _hasWarnedMissingConsumersField = true;
        agent.Logger.Warn("Unable to find the RabbitMQ consumers dictionary due to differences in the expected types. Push consumer queue names will not be available.");
    }

    private static void WarnMissingCloseReason(IAgent agent)
    {
        if (_hasWarnedMissingCloseReason)
        {
            return;
        }

        _hasWarnedMissingCloseReason = true;
        agent.Logger.Warn("Unable to read the RabbitMQ channel CloseReason due to differences in the expected types. Push consumer queue, cluster name, and vhost attributes will not be available.");
    }

    public static void Disable(Exception exception, IAgent agent)
    {
        if (_isDisabled)
        {
            return;
        }

        _isDisabled = true;
        agent.Logger.Warn(exception, "Unable to track RabbitMQ push consumers due to differences in the expected types. Push consumer queue, cluster name, and vhost attributes will not be available.");
    }
}
