// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using NewRelic.Agent.Api;
using NewRelic.Agent.Api.Experimental;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Providers.Wrapper.IbmMqXms;

public class XmsReceiveWrapper : IWrapper
{
    private const string WrapperName = "XmsReceiveWrapper";

    public bool IsTransactionRequired => true;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo methodInfo)
    {
        return new CanWrapResponse(WrapperName.Equals(methodInfo.RequestedWrapperName));
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        var methodCall = instrumentedMethodCall.MethodCall;
        var consumer = methodCall.InvocationTarget;
        XmsAccessors.ConsumerDestination.TryGet(consumer, out var xmsDestination);
        var destination = IbmMqXmsDestinationHelper.GetDestination(xmsDestination);

        var segment = transaction.StartMessageBrokerSegment(methodCall, destination.Type, MessageBrokerAction.Consume,
            MessageBrokerVendorConstants.IbmMq, destination.Name, messagingSystemName: IbmMqHelper.MessagingSystemName);
        ((ISegmentExperimental)segment).MakeLeaf();

        IbmMqQueueManagerInfo info = null;
        if (agent.Configuration.IbmMqQueueManagerMetricsEnabled)
        {
            XmsAccessors.ConsumerSession.TryGet(consumer, out var session);
            var hconn = XmsAccessors.GetHconn(session, out var fallbackKey);
            info = IbmMqQueueManagerHelper.GetQueueManagerInfo(agent, hconn, fallbackKey);
            IbmMqQueueManagerHelper.AddQueueManagerAttributes(segment, info);
        }

        return Delegates.GetDelegateFor<object>(
            onFailure: ex => segment.End(ex),
            onSuccess: message =>
            {
                try
                {
                    if (message != null)
                    {
                        transaction.AcceptDistributedTraceHeaders(IbmMqMessageProperties.Xms.CreateCarrier(message), GetHeaderValues, TransportType.Queue);
                        IbmMqQueueManagerHelper.RecordRelationshipMetric(agent, destination, IbmMqOperation.Consume, info);
                    }
                }
                finally
                {
                    segment.End();
                }
            });
    }

    private static IEnumerable<string> GetHeaderValues(IbmMqHeaderCarrier carrier, string key)
    {
        return IbmMqMessageProperties.Xms.GetHeaderValues(carrier, key);
    }
}
