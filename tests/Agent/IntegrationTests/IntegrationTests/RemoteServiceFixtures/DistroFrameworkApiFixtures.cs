// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;

// OTel distro variants of the .NET Framework-only agent API console app fixtures: the app (net462, unchanged) runs
// under the OpenTelemetry .NET auto-instrumentation native profiler + the New Relic distro plugin instead of the New
// Relic profiler (RemoteApplication.UseOtelDistro). They subclass the agent-mode fixtures so the same test bases apply.
// Requires NR_DEV_OTEL_HOME.

public class AgentApiExecutorDistro : AgentApiExecutor
{
    public AgentApiExecutorDistro()
    {
        RemoteApplication.UseOtelDistro = true;
    }
}

public class HSMAgentApiExecutorDistro : HSMAgentApiExecutor
{
    public HSMAgentApiExecutorDistro()
    {
        RemoteApplication.UseOtelDistro = true;
    }
}

public class ApiAppNameChangeFixtureDistro : ApiAppNameChangeFixture
{
    public ApiAppNameChangeFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
    }
}

public class DistributedTracingApiFixtureDistro : DistributedTracingApiFixture
{
    public DistributedTracingApiFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
    }
}
