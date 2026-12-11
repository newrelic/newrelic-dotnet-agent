// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

#if !NET481
// IBMXMSDotNetClient 9.3.x marks the .NET Framework-era XMS API obsolete; this app tests that API on purpose.
#pragma warning disable CS0618
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using IBM.XMS;
using NewRelic.Agent.IntegrationTests.Shared;
using NewRelic.Agent.IntegrationTests.Shared.ReflectionHelpers;
using NewRelic.Api.Agent;

namespace MultiFunctionApplicationHelpers.NetStandardLibraries.IbmMq;

/// <summary>
/// Exercises the IBM MQ XMS .NET API (amqmxmsstd from the IBMXMSDotNetClient package, or IBM.XMS from the net48 redist).
/// Connection settings come from IbmMqConfiguration.
/// </summary>
[Library]
public class IbmMqXmsExerciser
{
    private const int ReceiveWaitMilliseconds = 5000;
    // Same 600 seconds as the classic exerciser's 6000 tenths of a second.
    private const long MessageTimeToLiveMilliseconds = 600000;

    // Unique per process (24 characters, the MQ correlation ID limit): named-queue sends set it and named-queue consumers select on it.
    private static readonly string _correlationId = "NR" + Guid.NewGuid().ToString("N").Substring(0, 22);
    private static readonly string _selector = $"JMSCorrelationID = '{_correlationId}'";

    private static IConnection _connection;
    private static ISession _session;
    private static ISession _listenerSession;
    private static IMessageConsumer _listenerConsumer;

    [LibraryMethod]
    public void Connect()
    {
        var factory = XMSFactoryFactory.GetInstance(XMSC.CT_WMQ).CreateConnectionFactory();
        factory.SetStringProperty(XMSC.WMQ_HOST_NAME, IbmMqConfiguration.Host);
        factory.SetIntProperty(XMSC.WMQ_PORT, IbmMqConfiguration.Port);
        factory.SetStringProperty(XMSC.WMQ_CHANNEL, IbmMqConfiguration.Channel);
        factory.SetStringProperty(XMSC.WMQ_QUEUE_MANAGER, IbmMqConfiguration.QueueManagerName);
        factory.SetIntProperty(XMSC.WMQ_CONNECTION_MODE, XMSC.WMQ_CM_CLIENT);
        factory.SetStringProperty(XMSC.USERID, IbmMqConfiguration.User);
        factory.SetStringProperty(XMSC.PASSWORD, IbmMqConfiguration.Password);

        _connection = factory.CreateConnection();
        _session = _connection.CreateSession(false, AcknowledgeMode.AutoAcknowledge);
        _connection.Start();
        ConsoleMFLogger.Info($"XMS connected to queue manager {IbmMqConfiguration.QueueManagerName}");
    }

    [LibraryMethod]
    public void Disconnect()
    {
        _session?.Close();
        _connection?.Close();
        _session = null;
        _connection = null;
        ConsoleMFLogger.Info("XMS disconnected from queue manager");
    }

    /// <summary>
    /// Receives this process's messages until none is available, outside a transaction, so a test starts clean.
    /// </summary>
    [LibraryMethod]
    public void Drain(string queueName)
    {
        var count = 0;
        var consumer = _session.CreateConsumer(_session.CreateQueue(queueName), _selector);
        try
        {
            while (consumer.ReceiveNoWait() != null)
            {
                count++;
            }
        }
        finally
        {
            consumer.Close();
        }

        ConsoleMFLogger.Info($"XMS drained {count} messages from {queueName}");
    }

    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void Send(string queueName, string message)
    {
        SendMessage(_session, _session.CreateQueue(queueName), message, _correlationId);
        ConsoleMFLogger.Info($"XMS sent a message to {queueName}");
    }

    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void Receive(string queueName)
    {
        var consumer = _session.CreateConsumer(_session.CreateQueue(queueName), _selector);
        try
        {
            var received = consumer.Receive(ReceiveWaitMilliseconds);
            ConsoleMFLogger.Info($"XMS received '{GetText(received)}' from {queueName}");
        }
        finally
        {
            consumer.Close();
        }
    }

    /// <summary>
    /// One ReceiveNoWait on an empty queue, which returns null.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void ReceiveNoWait(string queueName)
    {
        var consumer = _session.CreateConsumer(_session.CreateQueue(queueName), _selector);
        try
        {
            var received = consumer.ReceiveNoWait();
            ConsoleMFLogger.Info($"XMS ReceiveNoWait from {queueName}: {(received == null ? "no message" : "unexpected message")}");
        }
        finally
        {
            consumer.Close();
        }
    }

    /// <summary>
    /// Creates a temporary queue, sends to it, and receives from it. The queue is private to the call, so it needs no selector.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void SendToTemporaryQueue(string message)
    {
        var queue = _session.CreateTemporaryQueue();
        var consumer = _session.CreateConsumer(queue);
        try
        {
            SendMessage(_session, queue, message, null);
            var received = consumer.Receive(ReceiveWaitMilliseconds);
            ConsoleMFLogger.Info($"XMS sent to and received '{GetText(received)}' from a temporary queue");
        }
        finally
        {
            consumer.Close();
        }
    }

    /// <summary>
    /// Opens a non-durable subscription on the topic, publishes, and receives. The subscription is private to the call, so it needs no selector.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void PublishAndReceive(string topicName, string message)
    {
        var topic = _session.CreateTopic(topicName);
        var subscriber = _session.CreateConsumer(topic);
        try
        {
            SendMessage(_session, topic, message, null);
            var received = subscriber.Receive(ReceiveWaitMilliseconds);
            ConsoleMFLogger.Info($"XMS published and received '{GetText(received)}' on {topicName}");
        }
        finally
        {
            subscriber.Close();
        }
    }

    /// <summary>
    /// XMS forbids synchronous calls on a session with an active listener, so the listener gets its own session.
    /// </summary>
    [LibraryMethod]
    public void StartListener(string queueName)
    {
        _listenerSession = _connection.CreateSession(false, AcknowledgeMode.AutoAcknowledge);
        _listenerConsumer = _listenerSession.CreateConsumer(_listenerSession.CreateQueue(queueName), _selector);
        _listenerConsumer.MessageListener = OnListenerMessage;
        ConsoleMFLogger.Info($"XMS listener started on {queueName}");
    }

    [LibraryMethod]
    public void StopListener()
    {
        _listenerConsumer?.Close();
        _listenerSession?.Close();
        _listenerConsumer = null;
        _listenerSession = null;
        ConsoleMFLogger.Info("XMS listener stopped");
    }

    /// <summary>
    /// Creates a temporary queue and a listener on it in a new session, then sends one message from the main session.
    /// XMS forbids creating a temporary queue on a session that has an active listener.
    /// </summary>
    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void SendToTemporaryQueueListener(string message)
    {
        var session = _connection.CreateSession(false, AcknowledgeMode.AutoAcknowledge);
        var queue = session.CreateTemporaryQueue();
        var consumer = session.CreateConsumer(queue);
        using var delivered = new ManualResetEventSlim();
        try
        {
            consumer.MessageListener = received =>
            {
                OnListenerMessage(received);
                delivered.Set();
            };
            SendMessage(_session, queue, message, null);
            delivered.Wait(ReceiveWaitMilliseconds);
        }
        finally
        {
            consumer.Close();
            session.Close();
        }
    }

    [LibraryMethod]
    [Transaction]
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public void SendForListener(string queueName, string message)
    {
        SendMessage(_session, _session.CreateQueue(queueName), message, _correlationId);
        ConsoleMFLogger.Info($"XMS sent a message for the listener on {queueName}");
    }

    private static void OnListenerMessage(IMessage message)
    {
        ConsoleMFLogger.Info($"XMS listener received '{GetText(message)}'");
    }

    // A null correlation ID leaves the message without one (temporary destinations and topics).
    private static void SendMessage(ISession session, IDestination destination, string text, string correlationId)
    {
        var producer = session.CreateProducer(destination);
        try
        {
            producer.TimeToLive = MessageTimeToLiveMilliseconds;
            var message = session.CreateTextMessage(text);
            if (correlationId != null)
            {
                message.JMSCorrelationID = correlationId;
            }

            producer.Send(message);
        }
        finally
        {
            producer.Close();
        }
    }

    private static string GetText(IMessage message)
    {
        return (message as ITextMessage)?.Text;
    }
}
#endif
