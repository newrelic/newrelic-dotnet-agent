// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Api;
using NewRelic.Agent.Extensions.Providers.Wrapper;

namespace NewRelic.Agent.IntegrationTests.LabsTestWrapper;

/// <summary>
/// Stands in for a Labs/FIT module wrapper whose instrumentation XML names no wrapper, so it is chosen only by its
/// own CanWrap. Matches on assembly, type and method together, never on the assembly alone.
/// </summary>
public class LabsTestNoNameWrapper : IWrapper
{
    private const string TargetAssemblyName = "MultiFunctionApplicationHelpers";
    private const string TargetTypeName = "MultiFunctionApplicationHelpers.Libraries.LabsTargets";
    private const string TargetMethodName = "NoNameTarget";

    public bool IsTransactionRequired => true;

    public CanWrapResponse CanWrap(InstrumentedMethodInfo instrumentedMethodInfo)
    {
        var canWrap = instrumentedMethodInfo.Method.MatchesAny(TargetAssemblyName, TargetTypeName, TargetMethodName);

        return new CanWrapResponse(canWrap);
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        var segment = transaction.StartCustomSegment(instrumentedMethodCall.MethodCall, "LabsTestNoName");

        transaction.AddCustomAttribute("labsTestNoName", "fired");

        return Delegates.GetDelegateFor(segment);
    }
}
