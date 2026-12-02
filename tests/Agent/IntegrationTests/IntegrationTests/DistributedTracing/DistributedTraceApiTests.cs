// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.DistributedTracing;

// Generic on the fixture so the same assertions run in agent mode and in OTel distro mode. The distro subclass lives in
// the OtelDistro namespace, which CI does not select (it needs NR_DEV_OTEL_HOME).
public abstract class DistributedTracingApiTests_W3CBase<TFixture> : DtApiTestBase<TFixture>
    where TFixture : RemoteServiceFixtures.DistributedTracingApiFixture
{
    protected DistributedTracingApiTests_W3CBase(TFixture fixture, ITestOutputHelper output)
        : base(fixture, output, TracingTestOption.W3cAndNewrelicHeaders)
    {
    }

    [Fact]
    public override void Metrics()
    {
        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = @"Supportability/ApiInvocation/InsertDistributedTraceHeaders", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"Supportability/ApiInvocation/AcceptDistributedTraceHeaders", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"Supportability/ApiInvocation/CurrentTransaction", CallCountAllHarvests = 2 },
            new Assertions.ExpectedMetric { metricName = @"Supportability/TraceContext/Accept/Success", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"Supportability/TraceContext/Create/Success", CallCountAllHarvests = 1 },
        };

        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        Assertions.MetricsExist(expectedMetrics, metrics);
    }
}

[Trait("Platform", "WindowsOnly")]
public class DistributedTracingApiTests_W3C : DistributedTracingApiTests_W3CBase<RemoteServiceFixtures.DistributedTracingApiFixture>
{
    public DistributedTracingApiTests_W3C(RemoteServiceFixtures.DistributedTracingApiFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
