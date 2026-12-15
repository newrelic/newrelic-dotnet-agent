// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Agent.IntegrationTests.LabsTestWrapper;

/// <summary>
/// Stands in for a Labs/FIT module wrapper that is selected by the wrapper name in its instrumentation XML.
/// Starts its own transaction and a method segment around the target.
/// </summary>
public class LabsTestNameMatchWrapper : IWrapper
{
    private const string WrapperName = "LabsTestNameMatchWrapper";

    public bool IsTransactionRequired => false;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo instrumentedMethodInfo)
    {
        return new CanWrapResponse(instrumentedMethodInfo.RequestedWrapperName == WrapperName);
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        transaction = agent.CreateTransaction(isWeb: false, category: "Custom", transactionDisplayName: "LabsTest/NameMatch", doNotTrackAsUnitOfWork: true);

        var segment = transaction.StartMethodSegment(instrumentedMethodCall.MethodCall, "LabsTest", "NameMatch");

        return Delegates.GetDelegateFor(onComplete: () =>
        {
            segment.End();
            transaction.End();
        });
    }
}
