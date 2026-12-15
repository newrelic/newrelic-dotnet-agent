// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using NewRelic.Agent.Tests.TestSerializationHelpers.Models;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.OtelDistro;

// The agent API in OTel distro mode (spike 03 part 1): NewRelic.Api.Agent stubs are redirected to Core AgentApi when the
// API assembly loads. These calls run outside any transaction; [Transaction] / [Trace] in distro mode (spike 03 part 2)
// are covered by ApiSuitesDistroTests and FrameworkApiSuitesDistroTests. .NET uses CoreOldest (net10): OTel v1.18.0 has no net11. This namespace is deliberately not in integration_all
// (.github/workflows/test_selection.yml): not run by CI until the distro is packaged. Requires NR_DEV_OTEL_HOME.

[Trait("Platform", "WindowsOnly")]
public class AgentApiDistroTestsFW48 : AgentApiDistroTestsBase<ConsoleDynamicMethodFixtureFW48Distro>
{
    public AgentApiDistroTestsFW48(ConsoleDynamicMethodFixtureFW48Distro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class AgentApiDistroTestsCoreOldest : AgentApiDistroTestsBase<ConsoleDynamicMethodFixtureCoreOldestDistro>
{
    public AgentApiDistroTestsCoreOldest(ConsoleDynamicMethodFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public abstract class AgentApiDistroTestsBase<TFixture> : NewRelicIntegrationTest<TFixture> where TFixture : ConsoleDynamicMethodFixture
{
    private const string RedirectInfoLineRegex = @"OTel distro mode: agent API [0-9.]+: (\d+) redirected \(([^)]+)\), (\d+) left as stubs, (\d+) skipped";

    protected readonly TFixture Fixture;

    protected AgentApiDistroTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        Fixture = fixture;
        Fixture.TestLogger = output;

        Fixture.AddCommand("DistroApiCalls Run");

        // AddActions (not Actions): Actions replaces the ConsoleDynamicMethodFixture's own exercise step, which is what
        // sends the queued commands to the app, so the command would never run.
        Fixture.AddActions
        (
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(Fixture.DestinationNewRelicConfigFilePath);
                configModifier.SetLogLevel("finest");
                configModifier.ConfigureFasterMetricsHarvestCycle(10);
            },
            exerciseApplication: () =>
            {
                Fixture.AgentLog.WaitForLogLine(AgentLogBase.MetricDataLogLineRegex, TimeSpan.FromMinutes(2));
                Fixture.AgentLog.WaitForLogLine(AgentLogBase.CustomEventDataLogLineRegex, TimeSpan.FromMinutes(1));
                Fixture.AgentLog.WaitForLogLine(AgentLogBase.ErrorEventDataLogLineRegex, TimeSpan.FromMinutes(1));
            }
        );

        Fixture.Initialize();
    }

    [Fact]
    public void ApiStubsRedirected_NoneSkipped()
    {
        var match = Fixture.AgentLog.TryGetLogLine(RedirectInfoLineRegex);

        Assert.NotNull(match);
        NrAssert.Multiple
        (
            () => Assert.True(int.Parse(match.Groups[1].Value) > 0, "redirected count"),
            () => Assert.Equal("0", match.Groups[4].Value)
        );
    }

    [Fact]
    public void ApiCallsReportLikeAgentMode()
    {
        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = "Custom/DistroApi/Metric", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = "Custom/DistroApi/Counter", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = "Supportability/ApiInvocation/RecordMetric" },
            new Assertions.ExpectedMetric { metricName = "Supportability/ApiInvocation/IncrementCounter" },
            new Assertions.ExpectedMetric { metricName = "Supportability/ApiInvocation/RecordCustomEvent" },
            new Assertions.ExpectedMetric { metricName = "Supportability/ApiInvocation/NoticeError" },
            new Assertions.ExpectedMetric { metricName = "Supportability/ApiInvocation/GetLinkingMetadata" },
            new Assertions.ExpectedMetric { metricName = "Supportability/Dotnet/OtelDistro/Api/Redirected" }
        };

        var customEvents = Fixture.AgentLog.GetCustomEvents().Where(ce => ce.Header.Type == "DistroApiEvent").ToList();
        var errorEvents = Fixture.AgentLog.GetErrorEvents().ToList();

        NrAssert.Multiple
        (
            () => Assertions.MetricsExist(expectedMetrics, Fixture.AgentLog.GetMetrics()),
            () => Assert.Single(customEvents),
            () => Assert.NotEmpty(errorEvents),
            () => Assertions.ErrorEventHasAttributes(new Dictionary<string, string> { { "error.message", "DistroApiError" } }, EventAttributeType.Intrinsic, errorEvents.First())
        );
    }

    [Fact]
    public void PublicAgentHandedToCore()
    {
        var stdOut = Fixture.RemoteApplication.CapturedOutput.StandardOutput;

        NrAssert.Multiple
        (
            // GetLinkingMetadata goes through GetAgent() and the IAgent bridge, which returns keys only when the
            // redirect routed the call to Core and Core received the public agent; a non-redirected stub hands back a
            // no-op agent whose linking metadata is empty (linkingKeys=0).
            () => Assert.DoesNotContain("DistroApiCalls: linkingKeys=0", stdOut),
            () => Assert.Contains("DistroApiCalls: linkingKeys=", stdOut)
        );
    }

    [Fact]
    public void OnlyTheDistroAgentStarted()
    {
        // The AgentApi type initializer must not start a second, agent-mode AgentManager next to the distro's Core.
        var coreStarts = Fixture.AgentLog.TryGetLogLines(@"OTel distro mode: Core started via DistroAgentHost").Count();

        Assert.Equal(1, coreStarts);
    }
}
