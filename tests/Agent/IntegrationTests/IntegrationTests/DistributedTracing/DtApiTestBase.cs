// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.DistributedTracing;

// Generic on the fixture so the same assertions run in agent mode and in OTel distro mode. The distro subclass lives in
// the OtelDistro namespace, which CI does not select (it needs NR_DEV_OTEL_HOME).
public abstract class DtApiTestBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : DistributedTracingApiFixture
{
    public enum TracingTestOption
    {
        Legacy,
        W3cAndNewrelicHeaders,
        None
    }

    protected readonly TFixture _fixture;

    protected readonly TracingTestOption _tracingTestOption;

    public DtApiTestBase(TFixture fixture, ITestOutputHelper output, TracingTestOption tracingTestOption) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;
        _fixture.CommandLineArguments = tracingTestOption == TracingTestOption.W3cAndNewrelicHeaders ? "w3c" : null;

        _fixture.Actions
        (
            setupConfiguration: () =>
            {
                _fixture.RemoteApplication.NewRelicConfig.SetLogLevel("finest");
            }
        );

        _fixture.Initialize();
    }

    [Fact]
    public abstract void Metrics();

}