// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;

// OTel distro variants of the hosted web core (HWC) BasicMvcApplication fixtures: HWC (launched as a HostedWebCore.exe
// copy named w3wp.exe, see RemoteWebApplication) runs under the OpenTelemetry .NET auto-instrumentation native profiler
// + the New Relic distro plugin instead of the New Relic profiler (RemoteApplication.UseOtelDistro). They subclass the
// agent-mode fixtures so the same test bases and exercise helpers apply. No New Relic profiler is attached, so no
// profiler log is expected. Requires NR_DEV_OTEL_HOME.

public class BasicMvcApplicationTestFixtureDistro : BasicMvcApplicationTestFixture
{
    public BasicMvcApplicationTestFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

public class DTBasicMVCApplicationFixtureDistro : DTBasicMVCApplicationFixture
{
    public DTBasicMVCApplicationFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
        // Finest log level is kept for log-based evidence only (the finest NR log shows the HttpClient caller's DT
        // payload creation); the DT assertions themselves are on metrics. The env var wins over the config's log level,
        // and is applied after the harness strips ambient NEW_RELIC_* vars.
        RemoteApplication.SetAdditionalEnvironmentVariable("NEW_RELIC_LOG_LEVEL", "finest");
    }
}

// OTel distro variants of the ReJit MVC web/console fixtures used by the ReJitDistroTests classes. The ReJit suites edit
// instrumentation XML in the app's extensions dir and ignore rules in newrelic.config while the app runs, then assert on
// metrics: in distro mode the same NR-636744 / NR-636746 customer-XML pipeline (DistroXmlChangeWatcher, 15 s agent-mode delay)
// picks the edits up. No New Relic profiler is attached, so no profiler log is expected. Requires NR_DEV_OTEL_HOME.

// .NET (Core) web: AspNetCoreMvcRejitApplication under the OTel CoreCLR native profiler. CoreOldest (net10): OTel
// v1.18.0 has no net11 runtime.
public class AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro : AspNetCoreReJitMvcApplicationFixtureCoreOldest
{
    public AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// .NET Framework web: RejitMvcApplication in hosted web core (a HostedWebCore.exe copy named w3wp.exe, see
// RemoteWebApplication) under the OTel .NET Framework native profiler + the New Relic distro plugin.
public class AspNetFrameworkReJitMvcApplicationFixtureDistro : AspNetFrameworkReJitMvcApplicationFixture
{
    public AspNetFrameworkReJitMvcApplicationFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// OTel distro variants of the CustomInstrumentation suite fixtures used by CustomInstrumentationDistroTests. The suites
// place static custom instrumentation XML in the app's extensions dir (and, for the attribute suites, use
// [Transaction]/[Trace] attributes) before the app starts, then assert on the harvested metrics; in distro mode the
// NR-636746 customer-XML pipeline registers those points. No New Relic profiler is attached, so no profiler log is
// expected. Requires NR_DEV_OTEL_HOME.

// .NET (Core) web: AspNetCoreFeatures (InterfaceDefaults suite) under the OTel CoreCLR native profiler. CoreOldest
// (net10): OTel v1.18.0 has no net11 runtime.
public class AspNetCoreFeaturesFixtureCoreOldestDistro : AspNetCoreFeaturesFixtureCoreOldest
{
    public AspNetCoreFeaturesFixtureCoreOldestDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// .NET (Core) web: AspNetCoreMvcBasicRequests (DetachWrapper suite) under the OTel CoreCLR native profiler. CoreOldest
// (net10): OTel v1.18.0 has no net11 runtime.
public class AspNetCoreMvcBasicRequestsFixtureCoreOldestDistro : AspNetCoreMvcBasicRequestsFixtureCoreOldest
{
    public AspNetCoreMvcBasicRequestsFixtureCoreOldestDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// .NET Framework (net462) ASP.NET Core on .NET Framework: AspNetCoreMvcFrameworkApplication (DetachWrapperFramework
// suite) under the OTel .NET Framework native profiler + the New Relic distro plugin.
public class AspNetCoreMvcFrameworkFixtureDistro : AspNetCoreMvcFrameworkFixture
{
    public AspNetCoreMvcFrameworkFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// .NET Framework (net462) console: ConsoleAsyncApplication (ConsoleAsyncForceNewTransaction suites) under the OTel .NET
// Framework native profiler + the New Relic distro plugin.
public class ConsoleAsyncFixtureDistro : ConsoleAsyncFixture
{
    public ConsoleAsyncFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// .NET Framework (net462) console: ConsoleOtherTransactionWrapperApplication (OtherTransactionResponseTime console
// suite) under the OTel .NET Framework native profiler + the New Relic distro plugin.
public class ConsoleOtherTransactionWrapperFixtureDistro : ConsoleOtherTransactionWrapperFixture
{
    public ConsoleOtherTransactionWrapperFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// .NET Framework (net462) web: WebApiAsyncApplication (OtherTransactionResponseTime WebApi suite) in hosted web core
// under the OTel .NET Framework native profiler + the New Relic distro plugin.
public class WebApiAsyncFixtureDistro : WebApiAsyncFixture
{
    public WebApiAsyncFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// .NET (Core) web: SerilogSumologicApplication (SerilogSumologic suites). The app is net11.0-only, which OTel v1.18.0
// has no runtime for, so the distro classes are skipped; the fixture exists only to declare the class fixture type.
public class SerilogSumologicFixtureDistro : SerilogSumologicFixture
{
    public SerilogSumologicFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}

// OTel distro variant of the MvcWithCollector fixture used by the CustomInstrumentationEditor*Distro classes. The two
// editor suites drive BasicMvcApplication against the MockNewRelic collector (MvcWithCollectorFixture routes NR Core to
// it by writing host=localhost / port=<mock> into the home's newrelic.config, which distro-mode NR Core reads via
// CORECLR_NEW_RELIC_HOME / COR_NEW_RELIC_HOME). The agent-command suite waits for the instrumentation_update command;
// the connect suite sets the editor XML on connect. In distro mode the NR-636746 customer-XML pipeline applies those
// editor points. The app runs in hosted web core (a HostedWebCore.exe copy named w3wp.exe, see RemoteWebApplication)
// under the OTel .NET Framework native profiler + the New Relic distro plugin. No New Relic profiler is attached, so no
// profiler log is expected. The harness strips ambient NEW_RELIC_HOST from the child process, so the machine env does
// not override the mock routing. Requires NR_DEV_OTEL_HOME.
public class MvcWithCollectorFixtureDistro : MvcWithCollectorFixture
{
    public MvcWithCollectorFixtureDistro()
    {
        RemoteApplication.UseOtelDistro = true;
        ProfilerLogExpected = false;
    }
}
