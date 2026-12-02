// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.Tests.TestSerializationHelpers.Models;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.Api;

// Generic on the fixture so the same assertions run in agent mode and in OTel distro mode. The distro subclass lives in
// the OtelDistro namespace, which CI does not select (it needs NR_DEV_OTEL_HOME).
public abstract class AgentApiTestsBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : RemoteServiceFixtures.AgentApiExecutor
{

    private readonly TFixture _fixture;

    protected AgentApiTestsBase(TFixture fixture, ITestOutputHelper output)
        : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;
        _fixture.Actions(
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(_fixture.DestinationNewRelicConfigFilePath);

                CommonUtils.ModifyOrCreateXmlAttributesInNewRelicConfig(_fixture.DestinationNewRelicConfigFilePath, new[] { "configuration", "service" }, new[] { new KeyValuePair<string, string>("autoStart", "false") });
            });
        _fixture.Initialize();
    }

    [Fact]
    public void Test()
    {
        var expectedMetrics = new[]
        {
            new Assertions.ExpectedMetric{ metricName = "Custom/MyMetric", CallCountAllHarvests = 1}
        };

        var expectedErrorEventIntrinsicAttributes = new Dictionary<string, string>
        {
            { "error.class", "System.Exception" },
            { "error.message", "Rawr!" },
            { "type", "TransactionError" }
        };

        var expectedErrorEventCustomAttributes = new Dictionary<string, string>
        {
            {"hey", "dude"},
            {"faz", "baz"}
        };

        var actualMetrics = _fixture.AgentLog.GetMetrics();
        var errorTrace = _fixture.AgentLog.GetErrorTraces().FirstOrDefault();
        var errorEvents = _fixture.AgentLog.GetErrorEvents().OrderBy(ev => ev.IntrinsicAttributes["timestamp"]).ToList();

        NrAssert.Multiple
        (
            () => Assertions.MetricsExist(expectedMetrics, actualMetrics),
            () => Assert.NotNull(errorTrace),
            () => Assert.Equal(2, errorEvents.Count),
            () => Assertions.ErrorEventHasAttributes(expectedErrorEventIntrinsicAttributes, EventAttributeType.Intrinsic, errorEvents[0]),
            () => Assertions.ErrorEventHasAttributes(expectedErrorEventIntrinsicAttributes, EventAttributeType.Intrinsic, errorEvents[1]),
            () => Assertions.ErrorEventHasAttributes(expectedErrorEventCustomAttributes, EventAttributeType.User, errorEvents[1])
        );
    }
}

[Trait("Platform", "WindowsOnly")]
public class AgentApiTests : AgentApiTestsBase<RemoteServiceFixtures.AgentApiExecutor>
{
    public AgentApiTests(RemoteServiceFixtures.AgentApiExecutor fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
