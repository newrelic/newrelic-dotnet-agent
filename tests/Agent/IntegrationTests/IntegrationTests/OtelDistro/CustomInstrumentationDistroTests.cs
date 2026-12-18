// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using NewRelic.Agent.IntegrationTests.CustomInstrumentation;
using NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.OtelDistro;

// The agent-mode CustomInstrumentation suites (NewRelic.Agent.IntegrationTests.CustomInstrumentation.*) in OTel distro
// mode. Each suite places static custom instrumentation XML in the app's extensions dir (and, for the attribute
// suites, uses [Transaction]/[Trace] attributes) before the app starts, then asserts on the harvested metrics. In
// distro mode the same NR-636746 customer-XML pipeline registers those points; these subclass the agent-mode bases with
// no assertion change. CustomInstrumentationEditor* (agent-command / connect-command driven) is out of scope.
//
// .NET uses CoreOldest (net10): OTel v1.18.0 has no net11. The .NET Framework console/attribute suites bind to the
// FW48 distro fixture (matching ApiSuitesDistroTests), not the FW462 agent-mode leaf. This namespace is deliberately
// not in integration_all (.github/workflows/test_selection.yml): not run by CI until the distro is packaged. Requires
// NR_DEV_OTEL_HOME.
//
// Trait convention (resolved against the existing OtelDistro files, as in ReJitDistroTests): the .NET Framework distro
// classes carry [Trait("Platform", "WindowsOnly")] (net481-only); the .NET (CoreOldest) distro classes are left
// untraited, matching the CoreOldest classes in AgentApiDistroTests / ApiSuitesDistroTests.

#region BasicCustomInstrumentation (.NET Framework HostedWebCore)

[Trait("Platform", "WindowsOnly")]
public class BasicCustomInstrumentationDistro : BasicCustomInstrumentationBase<BasicMvcApplicationTestFixtureDistro>
{
    public BasicCustomInstrumentationDistro(BasicMvcApplicationTestFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class CustomInstrumentationAsyncDistro : CustomInstrumentationAsyncBase<BasicMvcApplicationTestFixtureDistro>
{
    public CustomInstrumentationAsyncDistro(BasicMvcApplicationTestFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class OtherTransactionAsyncDistro : OtherTransactionAsyncBase<BasicMvcApplicationTestFixtureDistro>
{
    public OtherTransactionAsyncDistro(BasicMvcApplicationTestFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class OtherTransactionAsyncWithErrorDistro : OtherTransactionAsyncWithErrorBase<BasicMvcApplicationTestFixtureDistro>
{
    public OtherTransactionAsyncWithErrorDistro(BasicMvcApplicationTestFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

#endregion

#region AttributeInstrumentation / ForceNewTransaction (console MFA, FW48 + CoreOldest)

[Trait("Platform", "WindowsOnly")]
public class AttributeInstrumentationTestsDistroFW48 : AttributeInstrumentationTests<ConsoleDynamicMethodFixtureFW48Distro>
{
    public AttributeInstrumentationTestsDistroFW48(ConsoleDynamicMethodFixtureFW48Distro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class AttributeInstrumentationTestsDistroCoreOldest : AttributeInstrumentationTests<ConsoleDynamicMethodFixtureCoreOldestDistro>
{
    public AttributeInstrumentationTestsDistroCoreOldest(ConsoleDynamicMethodFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class GloballyForceNewTransactionEnabledTestsDistroFW48 : GloballyForceNewTransactionTests<ConsoleDynamicMethodFixtureFW48Distro>
{
    public GloballyForceNewTransactionEnabledTestsDistroFW48(ConsoleDynamicMethodFixtureFW48Distro fixture, ITestOutputHelper output)
        : base(true, fixture, output)
    {
    }
}

public class GloballyForceNewTransactionEnabledTestsDistroCoreOldest : GloballyForceNewTransactionTests<ConsoleDynamicMethodFixtureCoreOldestDistro>
{
    public GloballyForceNewTransactionEnabledTestsDistroCoreOldest(ConsoleDynamicMethodFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(true, fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class GloballyForceNewTransactionDisabledTestsDistroFW48 : GloballyForceNewTransactionTests<ConsoleDynamicMethodFixtureFW48Distro>
{
    public GloballyForceNewTransactionDisabledTestsDistroFW48(ConsoleDynamicMethodFixtureFW48Distro fixture, ITestOutputHelper output)
        : base(false, fixture, output)
    {
    }
}

public class GloballyForceNewTransactionDisabledTestsDistroCoreOldest : GloballyForceNewTransactionTests<ConsoleDynamicMethodFixtureCoreOldestDistro>
{
    public GloballyForceNewTransactionDisabledTestsDistroCoreOldest(ConsoleDynamicMethodFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(false, fixture, output)
    {
    }
}

#endregion

#region OtherTransaction (AgentApiExecutor console, .NET Framework)

[Trait("Platform", "WindowsOnly")]
public class OtherTransactionDistro : OtherTransactionBase<AgentApiExecutorDistro>
{
    public OtherTransactionDistro(AgentApiExecutorDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

#endregion

#region OtherTransactionResponseTime (console + WebApi, .NET Framework)

[Trait("Platform", "WindowsOnly")]
public class OtherTransactionResponseTimeTestsConsoleDistro : OtherTransactionResponseTimeTestsConsoleBase<ConsoleOtherTransactionWrapperFixtureDistro>
{
    public OtherTransactionResponseTimeTestsConsoleDistro(ConsoleOtherTransactionWrapperFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class OtherTransactionResponseTimeTestsWebApiDistro : OtherTransactionResponseTimeTestsWebApiBase<WebApiAsyncFixtureDistro>
{
    public OtherTransactionResponseTimeTestsWebApiDistro(WebApiAsyncFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

#endregion

#region ConsoleAsyncForceNewTransaction (ConsoleAsyncApplication, .NET Framework)

[Trait("Platform", "WindowsOnly")]
public class ConsoleAsyncForceNewTransactionTests_InstrumentedDistro : ConsoleAsyncForceNewTransactionTests_InstrumentedBase<ConsoleAsyncFixtureDistro>
{
    public ConsoleAsyncForceNewTransactionTests_InstrumentedDistro(ConsoleAsyncFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class ConsoleAsyncForceNewTransactionTests_NotInstrumentedDistro : ConsoleAsyncForceNewTransactionTests_NotInstrumentedBase<ConsoleAsyncFixtureDistro>
{
    public ConsoleAsyncForceNewTransactionTests_NotInstrumentedDistro(ConsoleAsyncFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

#endregion

#region DetachWrapper (.NET Core + .NET Framework)

public class DetachWrapperTestsDistroCoreOldest : DetachWrapperTestsBase<AspNetCoreMvcBasicRequestsFixtureCoreOldestDistro>
{
    public DetachWrapperTestsDistroCoreOldest(AspNetCoreMvcBasicRequestsFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class DetachWrapperFrameworkTestsDistro : DetachWrapperFrameworkTestsBase<AspNetCoreMvcFrameworkFixtureDistro>
{
    public DetachWrapperFrameworkTestsDistro(AspNetCoreMvcFrameworkFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

#endregion

#region InterfaceDefaults (.NET Core)

// The suite instruments LogException, a C# default interface method on ILoggerWithAttributes / ILoggerNoAttributes (via
// a [Trace] attribute and a customer-XML point respectively). Default interface methods are non-abstract and carry an
// IL body, so both paths instrument them in distro mode after the DistroAttributeScanner eligibility fix.
public class InterfaceDefaultsInstrumentationTestsDistroCoreOldest : InterfaceDefaultsInstrumentationTestsBase<AspNetCoreFeaturesFixtureCoreOldestDistro>
{
    public InterfaceDefaultsInstrumentationTestsDistroCoreOldest(AspNetCoreFeaturesFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

#endregion

#region SerilogSumologic (.NET Core, net11.0-only app — skipped under distro)

// SerilogSumologicApplication targets net11.0 only, and OTel v1.18.0 has no net11 runtime, so these cannot run under
// the distro. They are declared (owner wants the suites represented in distro mode) but skipped until a distro-capable
// runtime exists for the app.
public class SerilogSumologicSyncTestsDistro : SerilogSumologicSyncTestsBase<SerilogSumologicFixtureDistro>
{
    public SerilogSumologicSyncTestsDistro(SerilogSumologicFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    [Fact(Skip = "OTel distro: SerilogSumologicApplication targets net11.0 only; OTel v1.18.0 has no net11 runtime (NR-636746 gap)")]
    public override void Test()
    {
    }
}

public class SerilogSumologicAsyncTestsDistro : SerilogSumologicSyncTestsBase<SerilogSumologicFixtureDistro>
{
    public SerilogSumologicAsyncTestsDistro(SerilogSumologicFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output, synchronousMethodFirst: false)
    {
    }

    [Fact(Skip = "OTel distro: SerilogSumologicApplication targets net11.0 only; OTel v1.18.0 has no net11 runtime (NR-636746 gap)")]
    public override void Test()
    {
    }
}

#endregion
