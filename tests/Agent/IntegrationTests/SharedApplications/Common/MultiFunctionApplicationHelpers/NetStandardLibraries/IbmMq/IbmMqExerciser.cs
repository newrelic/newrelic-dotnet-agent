// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

#if !NET481
// IBMMQDotnetClient 9.3.x marks the classic API obsolete; this app tests that API on purpose.
#pragma warning disable CS0618
using System.Collections;
using System.Runtime.CompilerServices;
using IBM.WMQ;
using NewRelic.Agent.IntegrationTests.Shared;
using NewRelic.Agent.IntegrationTests.Shared.ReflectionHelpers;
using NewRelic.Api.Agent;

namespace MultiFunctionApplicationHelpers.NetStandardLibraries.IbmMq;

/// <summary>
/// Exercises the IBM MQ classic .NET API (amqmdnetstd from the IBMMQDotnetClient package, or amqmdnet from the net48 redist).
/// Connection settings come from IbmMqConfiguration.
/// </summary>
[Library]
public class IbmMqExerciser
{
    private const string DynamicQueuePrefix = "AMQ.*";
    private const int WaitIntervalMilliseconds = 5000;
    private const int MessageExpiryTenthsOfSecond = 6000;
    private const int CorrelationIdLength = 24;

    // Unique per process: every put, get, browse, and drain uses it, so runs that share a queue do not take each other's messages.
    private static readonly byte[] _correlationId = CreateCorrelationId();

    private static MQQueueManager _queueManager;

    [LibraryMethod]
    public void Connect()
    {
        var properties = new Hashtable
        {
            { MQC.TRANSPORT_PROPERTY, MQC.TRANSPORT_MQSERIES_MANAGED },
            { MQC.HOST_NAME_PROPERTY, IbmMqConfiguration.Host },
            { MQC.PORT_PROPERTY, IbmMqConfiguration.Port },
            { MQC.CHANNEL_PROPERTY, IbmMqConfiguration.Channel },
            { MQC.USER_ID_PROPERTY, IbmMqConfiguration.User },
            { MQC.PASSWORD_PROPERTY, IbmMqConfiguration.Password },
            // Without MQCSP the client truncates passwords longer than 12 characters.
            { MQC.USE_MQCSP_AUTHENTICATION_PROPERTY, true }
        };

        _queueManager = new MQQueueManager(IbmMqConfiguration.QueueManagerName, properties);
        ConsoleMFLogger.Info($"Connected to queue manager {IbmMqConfiguration.QueueManagerName}");
    }

    [LibraryMethod]
    public void Disconnect()
    {
        _queueManager?.Disconnect();
        _queueManager = null;
        ConsoleMFLogger.Info("Disconnected from queue manager");
    }

    /// <summary>
    /// Gets this process's messages until reason 2033 (no message available), outside a transaction, so a test starts clean.
    /// </summary>
    [LibraryMethod]
    public void Drain(string queueName)
    {
        var count = 0;
        var queue = _queueManager.AccessQueue(queueName, MQC.MQOO_INPUT_AS_Q_DEF | MQC.MQOO_FAIL_IF_QUIESCING);
        try
        {
            var options = CreateGetOptions(MQC.MQGMO_NO_WAIT);
            while (true)
            {
                queue.Get(CreateReceiveMessage(), options);
                count++;
            }
        }
        catch (MQException ex) when (ex.ReasonCode == MQC.MQRC_NO_MSG_AVAILABLE)
        {
            ConsoleMFLogger.Info($"Drained {count} messages from {queueName}");
        }
        finally
        {
            queue.Close();
        }
    }

    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void Put(string queueName, string message)
    {
        var queue = _queueManager.AccessQueue(queueName, MQC.MQOO_OUTPUT | MQC.MQOO_FAIL_IF_QUIESCING);
        try
        {
            queue.Put(CreateMessage(message), new MQPutMessageOptions());
        }
        finally
        {
            queue.Close();
        }

        ConsoleMFLogger.Info($"Put a message to {queueName}");
    }

    /// <summary>
    /// MQPUT1: open, put, and close in one call on the queue manager.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void Put1(string queueName, string message)
    {
        _queueManager.Put(queueName, CreateMessage(message));
        ConsoleMFLogger.Info($"Put1 a message to {queueName}");
    }

    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void Get(string queueName)
    {
        var queue = _queueManager.AccessQueue(queueName, MQC.MQOO_INPUT_AS_Q_DEF | MQC.MQOO_FAIL_IF_QUIESCING);
        try
        {
            var received = CreateReceiveMessage();
            queue.Get(received, CreateGetOptions(MQC.MQGMO_NO_WAIT));
            ConsoleMFLogger.Info($"Got '{received.ReadString(received.MessageLength)}' from {queueName}");
        }
        finally
        {
            queue.Close();
        }
    }

    /// <summary>
    /// One get on an empty queue. The expected reason 2033 is caught, so the transaction has no error.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void GetEmpty(string queueName)
    {
        var queue = _queueManager.AccessQueue(queueName, MQC.MQOO_INPUT_AS_Q_DEF | MQC.MQOO_FAIL_IF_QUIESCING);
        try
        {
            queue.Get(CreateReceiveMessage(), CreateGetOptions(MQC.MQGMO_NO_WAIT));
            ConsoleMFLogger.Info($"GetEmpty from {queueName}: unexpected message");
        }
        catch (MQException ex) when (ex.ReasonCode == MQC.MQRC_NO_MSG_AVAILABLE)
        {
            ConsoleMFLogger.Info($"GetEmpty from {queueName}: no message (reason {ex.ReasonCode})");
        }
        finally
        {
            queue.Close();
        }
    }

    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void Browse(string queueName)
    {
        var queue = _queueManager.AccessQueue(queueName, MQC.MQOO_BROWSE | MQC.MQOO_FAIL_IF_QUIESCING);
        try
        {
            var received = CreateReceiveMessage();
            queue.Get(received, CreateGetOptions(MQC.MQGMO_BROWSE_FIRST | MQC.MQGMO_NO_WAIT));
            ConsoleMFLogger.Info($"Browsed '{received.ReadString(received.MessageLength)}' from {queueName}");
        }
        finally
        {
            queue.Close();
        }
    }

    /// <summary>
    /// Opens a dynamic queue from the model queue (the client names it AMQ.*), then puts and gets on it.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void PutToDynamicQueue(string modelQueueName, string message)
    {
        var queue = _queueManager.AccessQueue(modelQueueName, MQC.MQOO_INPUT_AS_Q_DEF | MQC.MQOO_OUTPUT | MQC.MQOO_FAIL_IF_QUIESCING, null, DynamicQueuePrefix, null);
        try
        {
            queue.Put(CreateMessage(message), new MQPutMessageOptions());

            var received = CreateReceiveMessage();
            queue.Get(received, CreateGetOptions(MQC.MQGMO_NO_WAIT));
            ConsoleMFLogger.Info($"Model {modelQueueName} opened as {queue.Name.Trim()}; got '{received.ReadString(received.MessageLength)}'");
        }
        finally
        {
            queue.Close();
        }
    }

    /// <summary>
    /// Opens a managed non-durable subscription on the topic object, publishes with MQTopic.Put, and receives with MQTopic.Get.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void PublishAndReceive(string topicObjectName, string message)
    {
        var subscriber = _queueManager.AccessTopic(null, topicObjectName, MQC.MQTOPIC_OPEN_AS_SUBSCRIPTION,
            MQC.MQSO_CREATE | MQC.MQSO_NON_DURABLE | MQC.MQSO_MANAGED | MQC.MQSO_FAIL_IF_QUIESCING);
        try
        {
            var publisher = _queueManager.AccessTopic(null, topicObjectName, MQC.MQTOPIC_OPEN_AS_PUBLICATION,
                MQC.MQOO_OUTPUT | MQC.MQOO_FAIL_IF_QUIESCING);
            try
            {
                publisher.Put(CreateMessage(message), new MQPutMessageOptions());
            }
            finally
            {
                publisher.Close();
            }

            // The managed non-durable subscription queue is private to this call, so the get needs no correlation match.
            var received = new MQMessage();
            subscriber.Get(received, new MQGetMessageOptions { Options = MQC.MQGMO_WAIT | MQC.MQGMO_FAIL_IF_QUIESCING, WaitInterval = WaitIntervalMilliseconds });
            ConsoleMFLogger.Info($"Published and received '{received.ReadString(received.MessageLength)}' on {topicObjectName}");
        }
        finally
        {
            subscriber.Close();
        }
    }

    /// <summary>
    /// Puts to an alias queue, then logs the name the client reports for the opened queue.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void PutToAlias(string aliasName, string message)
    {
        var queue = _queueManager.AccessQueue(aliasName, MQC.MQOO_OUTPUT | MQC.MQOO_FAIL_IF_QUIESCING);
        try
        {
            queue.Put(CreateMessage(message), new MQPutMessageOptions());
            ConsoleMFLogger.Info($"Put a message to alias {aliasName}; MQQueue.Name reports '{queue.Name.Trim()}'");
        }
        finally
        {
            queue.Close();
        }
    }

    private static byte[] CreateCorrelationId()
    {
        var id = new byte[CorrelationIdLength];
        System.Guid.NewGuid().ToByteArray().CopyTo(id, 0);
        return id;
    }

    private static MQMessage CreateMessage(string text)
    {
        var message = new MQMessage { Format = MQC.MQFMT_STRING, CorrelationId = _correlationId, Expiry = MessageExpiryTenthsOfSecond };
        message.WriteString(text);
        return message;
    }

    private static MQMessage CreateReceiveMessage()
    {
        return new MQMessage { CorrelationId = _correlationId };
    }

    private static MQGetMessageOptions CreateGetOptions(int options)
    {
        return new MQGetMessageOptions { Options = options | MQC.MQGMO_FAIL_IF_QUIESCING, MatchOptions = MQC.MQMO_MATCH_CORREL_ID };
    }
}
#endif
