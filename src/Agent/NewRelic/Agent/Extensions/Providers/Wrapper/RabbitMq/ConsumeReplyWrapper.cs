// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Providers.Wrapper;
using NewRelic.Agent.Extensions.SystemExtensions;

namespace NewRelic.Providers.Wrapper.RabbitMq;

public class ConsumeReplyWrapper : IWrapper
{
    private const string WrapperName = "ConsumeReplyWrapper";

    public bool IsTransactionRequired => false;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo methodInfo)
    {
        return new CanWrapResponse(WrapperName.Equals(methodInfo.RequestedWrapperName));
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        if (!agent.Configuration.RabbitMqClusterMetricsEnabled || RabbitMqConsumerTracking.IsDisabled)
        {
            return Delegates.NoOp;
        }

        try
        {
            // HandleBasicConsumeOk(string consumerTag) runs on the connection reader thread.
            var channel = instrumentedMethodCall.MethodCall.InvocationTarget;
            var tag = instrumentedMethodCall.MethodCall.MethodArguments.ExtractAs<string>(0);

            // Take the pending queue now, while the subscribing thread is still blocked.
            if (!RabbitMqConsumerTracking.TryTakePending(channel, agent, out var queue) || string.IsNullOrEmpty(tag))
            {
                return Delegates.NoOp;
            }

            var identity = RabbitMqHelper.GetConnectionIdentity(instrumentedMethodCall, agent);

            return CreateStoreDelegate(channel, tag, queue, identity?.ClusterName, identity?.VirtualHost, agent, instrumentedMethodCall.MethodCall.Method.Type);
        }
        catch (Exception exception)
        {
            RabbitMqConsumerTracking.Disable(exception, agent);
            return Delegates.NoOp;
        }
    }

    // Separate method so the lambda closure is not allocated on the setting-off path.
    private static AfterWrappedMethodDelegate CreateStoreDelegate(object channel, string tag, string queue, string clusterName, string virtualHost, IAgent agent, Type channelBaseType)
    {
        return Delegates.GetDelegateFor(
            onSuccess: () => RabbitMqConsumerTracking.StoreConsumer(channel, tag, queue, clusterName, virtualHost, agent, channelBaseType));
    }
}
