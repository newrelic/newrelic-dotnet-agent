// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Helpers;
using NewRelic.Agent.Extensions.Providers.Wrapper;
using NewRelic.Agent.Extensions.SystemExtensions;

namespace NewRelic.Providers.Wrapper.RabbitMq;

public class ConsumeRequestWrapper : IWrapper
{
    private const string WrapperName = "ConsumeRequestWrapper";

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
            // _Private_BasicConsume(queue, consumerTag, noLocal, noAck, exclusive, nowait, arguments)
            var methodArguments = instrumentedMethodCall.MethodCall.MethodArguments;
            var queue = methodArguments.ExtractAs<string>(0);
            var nowait = methodArguments[5] is bool b && b;

            if (RabbitMqConsumerQueueMap.ShouldCapture(queue, nowait))
            {
                RabbitMqConsumerTracking.SetPending(instrumentedMethodCall.MethodCall.InvocationTarget, queue, agent);
            }
        }
        catch (Exception exception)
        {
            RabbitMqConsumerTracking.Disable(exception, agent);
        }

        return Delegates.NoOp;
    }
}
