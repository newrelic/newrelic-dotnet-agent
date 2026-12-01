// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using NewRelic.Agent.IntegrationTests.Shared.ReflectionHelpers;

namespace MultiFunctionApplicationHelpers.Libraries;

/// <summary>
/// Agent API calls that need no transaction, for the OTel distro API redirect test (distro mode has no [Transaction]
/// support yet). A counting TraceListener shows whether any API stub body ran: a redirected stub never writes its
/// "NewRelic.X(...)" Trace line. GetLinkingMetadata goes through GetAgent() and the IAgent bridge, so a non-empty
/// result proves Core received the public agent.
/// </summary>
[Library]
public static class DistroApiCalls
{
    [LibraryMethod]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Run()
    {
        var listener = new StubTraceCounter();
        Trace.Listeners.Add(listener);
        try
        {
            NewRelic.Api.Agent.NewRelic.RecordMetric("Custom/DistroApi/Metric", 1f);
            NewRelic.Api.Agent.NewRelic.IncrementCounter("Custom/DistroApi/Counter");
            NewRelic.Api.Agent.NewRelic.RecordCustomEvent("DistroApiEvent", new Dictionary<string, object> { { "k", "v" } });
            NewRelic.Api.Agent.NewRelic.NoticeError(new Exception("DistroApiError"));
            var linking = NewRelic.Api.Agent.NewRelic.GetAgent().GetLinkingMetadata();

            ConsoleMFLogger.Info($"DistroApiCalls: stubTraceLines={listener.Count}");
            ConsoleMFLogger.Info($"DistroApiCalls: linkingKeys={linking?.Count ?? 0}");
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    private sealed class StubTraceCounter : TraceListener
    {
        public int Count { get; private set; }

        public override void Write(string message)
        {
        }

        public override void WriteLine(string message)
        {
            if (message != null && message.StartsWith("NewRelic.", StringComparison.Ordinal))
            {
                Count++;
            }
        }
    }
}
