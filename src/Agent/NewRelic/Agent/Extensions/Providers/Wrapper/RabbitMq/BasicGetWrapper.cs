// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Api;
using NewRelic.Agent.Api.Experimental;
using NewRelic.Agent.Extensions.Helpers;
using NewRelic.Agent.Extensions.Providers.Wrapper;
using NewRelic.Agent.Extensions.SystemExtensions;

namespace NewRelic.Providers.Wrapper.RabbitMq;

public class BasicGetWrapper : IWrapper
{
    private const string WrapperName = "BasicGetWrapper";
    public bool IsTransactionRequired => true;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo methodInfo)
    {
        return new CanWrapResponse(WrapperName.Equals(methodInfo.RequestedWrapperName));
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        var queue = instrumentedMethodCall.MethodCall.MethodArguments.ExtractNotNullAs<string>(0);
        var destType = RabbitMqHelper.GetBrokerDestinationType(queue);
        var destName = RabbitMqHelper.ResolveDestinationName(destType, queue);

        var segment = transaction.StartMessageBrokerSegment(
            instrumentedMethodCall.MethodCall,
            destType,
            MessageBrokerAction.Consume,
            MessageBrokerVendorConstants.RabbitMQ,
            destName,
            messagingSystemName: RabbitMqHelper.MessagingSystemName,
            serverAddress: RabbitMqHelper.GetServerAddress(instrumentedMethodCall, agent),
            serverPort: RabbitMqHelper.GetServerPort(instrumentedMethodCall, agent),
            routingKey: queue); // no way to get routing key from BasicGet

        if (!agent.Configuration.RabbitMqClusterMetricsEnabled)
        {
            return Delegates.GetDelegateFor(
                onFailure: transaction.NoticeError,
                onComplete: segment.End
            );
        }

        var data = segment.GetExperimentalApi().SegmentData as IRabbitMqSegmentData;
        var identity = RabbitMqHelper.GetConnectionIdentity(instrumentedMethodCall, agent);

        if (data != null)
        {
            data.QueueName = queue;
            data.ClusterName = identity?.ClusterName;
            data.VirtualHostName = identity?.VirtualHost;
        }

        return CreateClusterDelegate(agent, transaction, segment, data, identity, queue);
    }

    // Separate method so the lambda closure is not allocated on the setting-off path.
    private static AfterWrappedMethodDelegate CreateClusterDelegate(IAgent agent, ITransaction transaction, ISegment segment, IRabbitMqSegmentData data, RabbitMqConnectionIdentity identity, string queue)
    {
        return Delegates.GetDelegateFor<object>(
            onSuccess: result =>
            {
                if (result == null)
                {
                    if (data != null)
                    {
                        data.SemanticConventionsDestinationName = RabbitMqSemanticConventions.GetConsumeDestinationName(null, null, queue);
                    }

                    return;
                }

                if (data != null && RabbitMqHelper.TryGetBasicGetResultDetails(result, agent, out var exchange, out var routingKey))
                {
                    data.SemanticConventionsDestinationName = RabbitMqSemanticConventions.GetConsumeDestinationName(exchange, routingKey, queue);
                }

                RabbitMqClusterMetricsHelper.RecordConsume(agent, identity?.ClusterName, identity?.VirtualHost, queue);
            },
            onFailure: transaction.NoticeError,
            onComplete: segment.End
        );
    }
}
