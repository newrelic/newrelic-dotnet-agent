// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NewRelic.Agent.IntegrationTests.Shared.ReflectionHelpers;

namespace MultiFunctionApplicationHelpers.Libraries;

/// <summary>
/// Agent API calls that need no transaction, for the OTel distro API redirect test (distro mode has no [Transaction]
/// support yet). GetLinkingMetadata goes through GetAgent() and the IAgent bridge, so a non-empty result proves the
/// redirect routed the call to Core and Core received the public agent; without the redirect GetAgent() hands back a
/// no-op agent whose linking metadata is empty.
/// </summary>
[Library]
public static class DistroApiCalls
{
    [LibraryMethod]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Run()
    {
        NewRelic.Api.Agent.NewRelic.RecordMetric("Custom/DistroApi/Metric", 1f);
        NewRelic.Api.Agent.NewRelic.IncrementCounter("Custom/DistroApi/Counter");
        NewRelic.Api.Agent.NewRelic.RecordCustomEvent("DistroApiEvent", new Dictionary<string, object> { { "k", "v" } });
        NewRelic.Api.Agent.NewRelic.NoticeError(new Exception("DistroApiError"));
        var linking = NewRelic.Api.Agent.NewRelic.GetAgent().GetLinkingMetadata();

        ConsoleMFLogger.Info($"DistroApiCalls: linkingKeys={linking?.Count ?? 0}");
    }
}
