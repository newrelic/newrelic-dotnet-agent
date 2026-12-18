// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System.Collections.Generic;
using System.IO;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.HttpClientInstrumentation.NetFramework;

// The legacy pipeline suppresses HttpClient.SendAsync, but the externals still come from the HttpWebRequest wrapper.
[Trait("Platform", "WindowsOnly")]
public class HttpClientInstrumentationLegacyPipeline : NewRelicIntegrationTest<RemoteServiceFixtures.BasicMvcApplicationTestFixture>
{
    private const string TransactionName = @"WebTransaction/MVC/DefaultController/HttpClient";

    private readonly RemoteServiceFixtures.BasicMvcApplicationTestFixture _fixture;

    public HttpClientInstrumentationLegacyPipeline(RemoteServiceFixtures.BasicMvcApplicationTestFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;
        _fixture.Actions(
            setupConfiguration: () =>
            {
                var webConfigPath = Path.Combine(fixture.DestinationApplicationDirectoryPath, "web.config");
                new WebConfigModifier(webConfigPath).ForceLegacyAspPipeline();
            },
            exerciseApplication: () =>
            {
                _fixture.GetHttpClient();
            }
        );
        _fixture.Initialize();
    }

    [Fact]
    public void Test()
    {
        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = @"External/all", CallCountAllHarvests = 2 },
            new Assertions.ExpectedMetric { metricName = @"External/allWeb", CallCountAllHarvests = 2 },
            new Assertions.ExpectedMetric { metricName = @"External/www.newrelic.com/all", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"External/www.newrelic.com/Stream/GET", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"External/www.newrelic.com/Stream/GET", metricScope = TransactionName, CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"External/docs.newrelic.com/all", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"External/docs.newrelic.com/Stream/GET", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"External/docs.newrelic.com/Stream/GET", metricScope = TransactionName, CallCountAllHarvests = 1 }
        };

        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        var transactionEvent = _fixture.AgentLog.TryGetTransactionEvent(TransactionName);

        var sendAsyncSuppressedRegex =
            @".* The method SendAsync in class System\.Net\.Http\.HttpClient from assembly System\.Net\.Http will not be instrumented\..*";

        NrAssert.Multiple
        (
            () => Assertions.MetricsExist(expectedMetrics, metrics),
            () => Assert.NotNull(transactionEvent),
            () => Assert.True(transactionEvent?.IntrinsicAttributes.ContainsKey("externalDuration")),
            () => Assert.NotNull(_fixture.AgentLog.TryGetLogLine(sendAsyncSuppressedRegex))
        );
    }
}
