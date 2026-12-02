// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.IntegrationTests.Api;
using NewRelic.Agent.IntegrationTests.DistributedTracing;
using NewRelic.Agent.IntegrationTests.HSM;
using NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.OtelDistro;

// The agent-mode API suites whose test apps exist on .NET Framework only (net462 console apps, run unchanged on the
// installed .NET Framework 4.8.1 runtime) in OTel distro mode, with the agent-mode assertions unchanged. This namespace
// is deliberately not in integration_all (.github/workflows/test_selection.yml): not run by CI until the distro is
// packaged. Requires NR_DEV_OTEL_HOME.

[Trait("Platform", "WindowsOnly")]
public class AgentApiTestsDistro : AgentApiTestsBase<AgentApiExecutorDistro>
{
    public AgentApiTestsDistro(AgentApiExecutorDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class HighSecurityModeNoTransactionAgentApiTestsDistro : HighSecurityModeNoTransactionAgentApiTestsBase<HSMAgentApiExecutorDistro>
{
    public HighSecurityModeNoTransactionAgentApiTestsDistro(HSMAgentApiExecutorDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class ApiAppNameChangeTestsDistro : ApiAppNameChangeTestsBase<ApiAppNameChangeFixtureDistro>
{
    public ApiAppNameChangeTestsDistro(ApiAppNameChangeFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class DistributedTracingApiTests_W3CDistro : DistributedTracingApiTests_W3CBase<DistributedTracingApiFixtureDistro>
{
    public DistributedTracingApiTests_W3CDistro(DistributedTracingApiFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
