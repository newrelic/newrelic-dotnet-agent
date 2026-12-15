// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using NewRelic.Agent.IntegrationTests.Shared.ReflectionHelpers;

namespace MultiFunctionApplicationHelpers.Libraries;

/// <summary>
/// Plain targets for the test-only Labs-style wrapper assembly. Nothing here is instrumented by the agent itself: the
/// wrappers and the instrumentation XML are dropped into the agent home's extensions folder by the test.
/// </summary>
[Library]
public static class LabsTargets
{
    [LibraryMethod]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RunNameMatch()
    {
        NameMatchTarget();
        ConsoleMFLogger.Info("LabsTargets: RunNameMatch done");
    }

    [LibraryMethod]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RunNoNameOnly()
    {
        NoNameTarget();
        ConsoleMFLogger.Info("LabsTargets: RunNoNameOnly done");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void NameMatchTarget()
    {
        NoNameTarget();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void NoNameTarget()
    {
    }
}
