// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Api;
using NewRelic.Agent.Api.Experimental;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Providers.Wrapper.IbmMqXms;

public class XmsSendWrapper : IWrapper
{
    private const string WrapperName = "XmsSendWrapper";

    public bool IsTransactionRequired => true;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo methodInfo)
    {
        return new CanWrapResponse(WrapperName.Equals(methodInfo.RequestedWrapperName));
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        var methodCall = instrumentedMethodCall.MethodCall;
        var destination = IbmMqXmsDestinationHelper.GetDestination(methodCall.MethodArguments[1]);
        var message = methodCall.MethodArguments[2];

        var segment = transaction.StartMessageBrokerSegment(methodCall, destination.Type, MessageBrokerAction.Produce,
            MessageBrokerVendorConstants.IbmMq, destination.Name, messagingSystemName: IbmMqHelper.MessagingSystemName);
        ((ISegmentExperimental)segment).MakeLeaf();

        IbmMqQueueManagerInfo info = null;
        if (agent.Configuration.IbmMqQueueManagerMetricsEnabled)
        {
            XmsAccessors.ProducerSession.TryGet(methodCall.InvocationTarget, out var session);
            var hconn = XmsAccessors.GetHconn(session, out var fallbackKey);
            info = IbmMqQueueManagerHelper.GetQueueManagerInfo(agent, hconn, fallbackKey);
            IbmMqQueueManagerHelper.AddQueueManagerAttributes(segment, info);
        }

        if (agent.Configuration.IbmMqInsertDistributedTraceHeaders)
        {
            transaction.InsertDistributedTraceHeaders(message, SetHeader);
        }

        return Delegates.GetDelegateFor(
            onFailure: ex => segment.End(ex),
            onSuccess: () =>
            {
                try
                {
                    IbmMqQueueManagerHelper.RecordRelationshipMetric(agent, destination, IbmMqOperation.Produce, info);
                }
                finally
                {
                    segment.End();
                }
            });
    }

    private static void SetHeader(object message, string key, string value)
    {
        IbmMqMessageProperties.Xms.SetHeader(message, key, value);
    }
}
