// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Providers.Wrapper.IbmMq;

public class MQQueueManagerPut1Wrapper : IWrapper
{
    private const string WrapperName = "MQQueueManagerPut1Wrapper";

    public bool IsTransactionRequired => true;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo methodInfo)
    {
        return new CanWrapResponse(WrapperName.Equals(methodInfo.RequestedWrapperName));
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        var methodCall = instrumentedMethodCall.MethodCall;
        var target = methodCall.InvocationTarget;
        var objectType = (int)methodCall.MethodArguments[0];
        var destinationName = (string)methodCall.MethodArguments[1];
        var topicString = (string)methodCall.MethodArguments[3];
        var message = methodCall.MethodArguments[4];

        var destination = objectType == IbmMqHelper.TopicObjectType
            ? IbmMqDestination.ForTopic(destinationName, topicString)
            : IbmMqDestination.ForQueue(destinationName);

        var segment = transaction.StartMessageBrokerSegment(methodCall, destination.Type, MessageBrokerAction.Produce,
            MessageBrokerVendorConstants.IbmMq, destination.Name, messagingSystemName: IbmMqHelper.MessagingSystemName);

        IbmMqQueueManagerInfo info = null;
        if (agent.Configuration.IbmMqQueueManagerMetricsEnabled)
        {
            info = IbmMqQueueManagerHelper.GetQueueManagerInfo(agent, ClassicAccessors.GetHconn(target), target);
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
        IbmMqMessageProperties.Classic.SetHeader(message, key, value);
    }
}
