// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System;
using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.CustomInstrumentation;

public abstract class CustomInstrumentationEditorAgentCommandBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : MvcWithCollectorFixture
{
    private readonly MvcWithCollectorFixture _fixture;

    protected CustomInstrumentationEditorAgentCommandBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;

        _fixture.AddActions(
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(_fixture.DestinationNewRelicConfigFilePath);
                configModifier.SetLogLevel("finest");
                configModifier.ConfigureFasterMetricsHarvestCycle(10);
            },
            exerciseApplication: () =>
            {
                _fixture.Get();
                _fixture.TriggerCustomInstrumentationEditorAgentCommand();
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.InstrumentationUpdateCommandLogLineRegex, TimeSpan.FromMinutes(3));

                _fixture.AgentLog.ClearLog(TimeSpan.FromSeconds(5));
                _fixture.GenerateCallsToCustomInstrumentationEditorMethods();
            }
        );
        _fixture.Initialize();
    }

    [Fact]
    public void Test()
    {
        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            // Unscoped
            new Assertions.ExpectedMetric { metricName = @"Custom/Live/CustomMethodDefaultTracer", CallCountAllHarvests = 1 },

            // Scoped
            new Assertions.ExpectedMetric { metricName = @"Custom/Live/CustomMethodDefaultTracer", metricScope = "WebTransaction/MVC/CustomInstrumentationController/Get", CallCountAllHarvests = 1 }
        };

        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        NrAssert.Multiple(
            () => Assertions.MetricsExist(expectedMetrics, metrics)
        );
    }
}

[Trait("Platform", "WindowsOnly")]
public class CustomInstrumentationEditorAgentCommand : CustomInstrumentationEditorAgentCommandBase<MvcWithCollectorFixture>
{
    public CustomInstrumentationEditorAgentCommand(MvcWithCollectorFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
