// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.IntegrationTests.CustomInstrumentation;
using NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.OtelDistro;

// The agent-mode Custom Instrumentation Editor suites (NewRelic.Agent.IntegrationTests.CustomInstrumentation.
// CustomInstrumentationEditorAgentCommand / CustomInstrumentationEditorConnectCommand) in OTel distro mode. Both drive
// BasicMvcApplication against the MockNewRelic collector: the agent-command suite triggers an instrumentation_update
// command and waits for it to complete, the connect suite delivers the editor XML on connect. In distro mode the same
// NR-636746 customer-XML pipeline (DistroXmlEffectiveSet / DistroXmlToggles / DistroXmlRuntimeInstrumenter) applies those
// customer editor points; these subclass the agent-mode generic bases with no assertion change. Both assert
// Custom/Live/CustomMethodDefaultTracer unscoped and scoped to WebTransaction/MVC/CustomInstrumentationController/Get,
// call count 1.
//
// .NET Framework only: BasicMvcApplication is a .NET Framework app in hosted web core. This namespace is deliberately
// not in integration_all (.github/workflows/test_selection.yml): not run by CI until the distro is packaged. Requires
// NR_DEV_OTEL_HOME.
//
// Trait convention (resolved against the existing OtelDistro files, as in ReJitDistroTests / CustomInstrumentationDistroTests):
// the .NET Framework distro classes carry [Trait("Platform", "WindowsOnly")] (net481-only).

[Trait("Platform", "WindowsOnly")]
public class CustomInstrumentationEditorAgentCommandDistro : CustomInstrumentationEditorAgentCommandBase<MvcWithCollectorFixtureDistro>
{
    public CustomInstrumentationEditorAgentCommandDistro(MvcWithCollectorFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class CustomInstrumentationEditorConnectCommandDistro : CustomInstrumentationEditorConnectCommandBase<MvcWithCollectorFixtureDistro>
{
    public CustomInstrumentationEditorConnectCommandDistro(MvcWithCollectorFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
