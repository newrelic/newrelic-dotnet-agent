// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;
using Xunit;
using NetCore = NewRelic.Agent.IntegrationTests.ReJit.NetCore;
using NetFramework = NewRelic.Agent.IntegrationTests.ReJit.NetFramework;

namespace NewRelic.Agent.IntegrationTests.OtelDistro;

// The agent-mode ReJit suites (ReJit.NetCore.* and ReJit.NetFramework.*) in OTel distro mode. Each suite edits its
// instrumentation XML in the app's extensions dir (and, for the ignore suites, the ignore rules in newrelic.config)
// while the app runs, then asserts on the harvested metrics. In distro mode the same NR-636744 / NR-636746 customer-XML pipeline
// (DistroXmlChangeWatcher, 15 s agent-mode delay) applies the edits, and the suites match the agent-mode
// "InstrumentationRefreshFileWatcherComplete" / config-change / connect log lines unchanged.
//
// These subclass the agent-mode generic bases with no assertion change. .NET uses CoreOldest (net10): OTel v1.18.0 has
// no net11; the agent-mode tiered-compilation and CoreLatest variants are a runtime detail not reproduced here. This
// namespace is deliberately not in integration_all (.github/workflows/test_selection.yml): not run by CI until the
// distro is packaged. Requires NR_DEV_OTEL_HOME.
//
// Trait convention (resolved against the existing OtelDistro files as the source of truth): the .NET Framework distro
// classes carry [Trait("Platform", "WindowsOnly")] (net481-only, as AgentApiDistroTests / DistributedTracingWebDistroTests
// do for their FW classes); the .NET (CoreOldest) distro classes are left untraited, matching the CoreOldest classes in
// AgentApiDistroTests / ApiSuitesDistroTests.

#region .NET (Core) distro classes

public class RejitAddNodeDistroCoreOldest : NetCore.RejitAddNodeBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitAddNodeDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RejitAddAttributeDistroCoreOldest : NetCore.RejitAddAttributeBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitAddAttributeDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RejitChangeAttributeValueDistroCoreOldest : NetCore.RejitChangeAttributeValueBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitChangeAttributeValueDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RejitDeleteAttributeDistroCoreOldest : NetCore.RejitDeleteAttributeBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitDeleteAttributeDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RejitDeleteFileDistroCoreOldest : NetCore.RejitDeleteFileBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitDeleteFileDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RejitDeleteNodeDistroCoreOldest : NetCore.RejitDeleteNodeBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitDeleteNodeDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RejitRenameFileDistroCoreOldest : NetCore.RejitRenameFileBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitRenameFileDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class AddIgnoredInstrumentationDistroCoreOldest : NetCore.AddIgnoredInstrumentationBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public AddIgnoredInstrumentationDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RemoveIgnoredInstrumentationDistroCoreOldest : NetCore.RemoveIgnoredInstrumentationBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RemoveIgnoredInstrumentationDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public class RejitAddFileWithFileWatcherEnabledDistroCoreOldest : NetCore.RejitAddFileBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitAddFileWithFileWatcherEnabledDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output, false)
    {
    }
}

public class RejitAddFileWithFileWatcherDisabledDistroCoreOldest : NetCore.RejitAddFileBase<AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro>
{
    public RejitAddFileWithFileWatcherDisabledDistroCoreOldest(AspNetCoreReJitMvcApplicationFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output, true)
    {
    }
}

#endregion

#region .NET Framework distro classes

[Trait("Platform", "WindowsOnly")]
public class RejitAddNodeDistro : NetFramework.RejitAddNodeBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitAddNodeDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RejitAddAttributeDistro : NetFramework.RejitAddAttributeBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitAddAttributeDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RejitChangeAttributeValueDistro : NetFramework.RejitChangeAttributeValueBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitChangeAttributeValueDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RejitDeleteAttributeDistro : NetFramework.RejitDeleteAttributeBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitDeleteAttributeDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RejitDeleteFileDistro : NetFramework.RejitDeleteFileBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitDeleteFileDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RejitDeleteNodeDistro : NetFramework.RejitDeleteNodeBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitDeleteNodeDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RejitRenameFileDistro : NetFramework.RejitRenameFileBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitRenameFileDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class AddIgnoredInstrumentationDistro : NetFramework.AddIgnoredInstrumentationBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public AddIgnoredInstrumentationDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RemoveIgnoredInstrumentationDistro : NetFramework.RemoveIgnoredInstrumentationBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RemoveIgnoredInstrumentationDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RejitAddFileWithFileWatcherEnabledDistro : NetFramework.RejitAddFileBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitAddFileWithFileWatcherEnabledDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output, false)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class RejitAddFileWithFileWatcherDisabledDistro : NetFramework.RejitAddFileBase<AspNetFrameworkReJitMvcApplicationFixtureDistro>
{
    public RejitAddFileWithFileWatcherDisabledDistro(AspNetFrameworkReJitMvcApplicationFixtureDistro fixture, ITestOutputHelper output)
        : base(fixture, output, true)
    {
    }
}

#endregion
