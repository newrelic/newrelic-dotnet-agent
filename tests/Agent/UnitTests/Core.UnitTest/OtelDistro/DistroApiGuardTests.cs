// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Build-time guard (spec D10): the API built from this repo must be fully redirectable in distro mode. A new API
/// method added without its Core AgentApi twin, or without NoInlining | NoOptimization, fails here, at our build,
/// instead of silently staying a no-op stub for customers. typeof(AgentApi) does not run its type initializer.
/// </summary>
[TestFixture]
public class DistroApiGuardTests
{
    [Test]
    public void EveryStubHasCoreTwin()
    {
        var unbound = DistroApiBinder.Bind(typeof(global::NewRelic.Api.Agent.NewRelic), typeof(AgentApi))
            .Where(b => b.Twin == null)
            .Select(b => b.Stub.ToString())
            .ToList();

        Assert.That(unbound, Is.Empty, "API stubs with no same-signature public static twin on Core AgentApi");
    }

    [Test]
    public void EveryStubPassesGate1()
    {
        var failing = DistroApiBinder.Bind(typeof(global::NewRelic.Api.Agent.NewRelic), typeof(AgentApi))
            .Select(b => new { b.Stub, Reason = DistroApiRedirectGates.CheckAttributes(b.Stub) })
            .Where(x => x.Reason != null)
            .Select(x => x.Stub.Name + ": " + x.Reason)
            .ToList();

        Assert.That(failing, Is.Empty, "API stubs the distro would leave as no-ops (gate 1)");
    }
}
