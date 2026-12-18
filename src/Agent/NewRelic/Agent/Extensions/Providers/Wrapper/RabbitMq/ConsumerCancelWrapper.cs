// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Providers.Wrapper.RabbitMq;

public class ConsumerCancelWrapper : IWrapper
{
    private const string WrapperName = "ConsumerCancelWrapper";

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
            // 6.x: OnCancel(params string[] consumerTags). 3.x to 5.x: OnCancel() with no arguments.
            var consumer = instrumentedMethodCall.MethodCall.InvocationTarget;
            var methodArguments = instrumentedMethodCall.MethodCall.MethodArguments;

            if (methodArguments != null && methodArguments.Length > 0 && methodArguments[0] is string[] tags)
            {
                foreach (var tag in tags)
                {
                    RabbitMqConsumerTracking.Remove(consumer, tag, agent);
                }
            }
            else
            {
                RabbitMqConsumerTracking.RemoveAll(consumer, agent);
            }
        }
        catch (Exception exception)
        {
            RabbitMqConsumerTracking.Disable(exception, agent);
        }

        return Delegates.NoOp;
    }
}
