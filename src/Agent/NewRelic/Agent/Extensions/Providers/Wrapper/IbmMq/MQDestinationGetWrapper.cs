// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Providers.Wrapper.IbmMq;

public class MQDestinationGetWrapper : IWrapper
{
    private const string WrapperName = "MQDestinationGetWrapper";

    public bool IsTransactionRequired => true;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo methodInfo)
    {
        return new CanWrapResponse(WrapperName.Equals(methodInfo.RequestedWrapperName));
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        var methodCall = instrumentedMethodCall.MethodCall;
        var target = methodCall.InvocationTarget;
        var destination = ClassicAccessors.GetDestination(target);
        var message = methodCall.MethodArguments[0];

        ClassicAccessors.GetOptions.TryGet(methodCall.MethodArguments[1], out var options);
        var isBrowse = IbmMqHelper.IsBrowse(options);

        var segment = transaction.StartMessageBrokerSegment(methodCall, destination.Type,
            isBrowse ? MessageBrokerAction.Peek : MessageBrokerAction.Consume,
            MessageBrokerVendorConstants.IbmMq, destination.Name, messagingSystemName: IbmMqHelper.MessagingSystemName);

        IbmMqQueueManagerInfo info = null;
        if (agent.Configuration.IbmMqQueueManagerMetricsEnabled)
        {
            ClassicAccessors.QueueManager.TryGet(target, out var queueManager);
            info = IbmMqQueueManagerHelper.GetQueueManagerInfo(agent, ClassicAccessors.GetHconn(queueManager), queueManager);
            IbmMqQueueManagerHelper.AddQueueManagerAttributes(segment, info);
        }

        return Delegates.GetDelegateFor(
            onFailure: ex =>
            {
                if (ClassicAccessors.ReasonCode.TryGet(ex, out var reason) && IbmMqHelper.IsNoMessageAvailable(reason))
                {
                    segment.End();
                }
                else
                {
                    segment.End(ex);
                }
            },
            onSuccess: () =>
            {
                try
                {
                    if (!isBrowse)
                    {
                        transaction.AcceptDistributedTraceHeaders(IbmMqMessageProperties.Classic.CreateCarrier(message), GetHeaderValues, TransportType.Queue);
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
        return IbmMqMessageProperties.Classic.GetHeaderValues(carrier, key);
    }
}
