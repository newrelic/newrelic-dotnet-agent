// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Providers.Wrapper.IbmMqXms;

public class XmsOnMessageWrapper : IWrapper
{
    private const string WrapperName = "XmsOnMessageWrapper";

    public bool IsTransactionRequired => false;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo methodInfo)
    {
        return new CanWrapResponse(WrapperName.Equals(methodInfo.RequestedWrapperName));
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        var methodCall = instrumentedMethodCall.MethodCall;
        var message = methodCall.MethodArguments[0];

        // XMS passes a null message when a get-by-token fails.
        if (message == null)
        {
            return Delegates.NoOp;
        }

        XmsAccessors.ListenerConsumer.TryGet(methodCall.InvocationTarget, out var consumer);
        XmsAccessors.ConsumerDestination.TryGet(consumer, out var xmsDestination);
        var destination = IbmMqXmsDestinationHelper.GetDestination(xmsDestination);

        transaction = agent.CreateTransaction(
            destinationType: destination.TransactionDestinationType,
            brokerVendorName: MessageBrokerVendorConstants.IbmMq,
            destination: destination.Name);

        transaction.AcceptDistributedTraceHeaders(IbmMqMessageProperties.Xms.CreateCarrier(message), GetHeaderValues, TransportType.Queue);

        var segment = transaction.StartMessageBrokerSegment(methodCall, destination.Type, MessageBrokerAction.Consume,
            MessageBrokerVendorConstants.IbmMq, destination.Name, messagingSystemName: IbmMqHelper.MessagingSystemName);

        IbmMqQueueManagerInfo info = null;
        if (agent.Configuration.IbmMqQueueManagerMetricsEnabled)
        {
            XmsAccessors.ConsumerSession.TryGet(consumer, out var session);
            var hconn = XmsAccessors.GetHconn(session, out var fallbackKey);
            info = IbmMqQueueManagerHelper.GetQueueManagerInfo(agent, hconn, fallbackKey);
            IbmMqQueueManagerHelper.AddQueueManagerAttributes(segment, info);
        }

        // The message was received even if the application's listener throws.
        IbmMqQueueManagerHelper.RecordRelationshipMetric(agent, destination, IbmMqOperation.Consume, info);

        return Delegates.GetDelegateFor(
            onFailure: transaction.NoticeError,
            onComplete: () =>
            {
                segment.End();
                transaction.End();
            });
    }

    private static IEnumerable<string> GetHeaderValues(IbmMqHeaderCarrier carrier, string key)
    {
        return IbmMqMessageProperties.Xms.GetHeaderValues(carrier, key);
    }
}
