// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Runtime.CompilerServices;
using NewRelic.Agent.Core.Logging;

namespace NewRelic.Agent.Core;

public static class AgentInitializer
{
    public static event EventHandler OnExit = (sender, args) => { };

    private static readonly Action DistroNoOp = () => { };
    private static Action _beforeDistroMode;

    static AgentInitializer()
    {
        InitializeAgent = () => CallOnce.TouchMe();
    }

    /// <summary>
    /// THIS FIELD SHOULD ONLY BE CHANGED BY UNIT TESTS.
    /// 
    /// This is the one place in our agent where we are capitulating the needs of unit tests by providing functionality that only tests should use.
    /// </summary>
    public static Action InitializeAgent { get; private set; }

    /// <summary>True after <see cref="EnterDistroMode"/>: <see cref="InitializeAgent"/> no longer starts an agent.</summary>
    public static bool IsDistroMode => ReferenceEquals(InitializeAgent, DistroNoOp);

    /// <summary>
    /// OTel distro mode: makes <see cref="InitializeAgent"/> a no-op, so touching <c>AgentApi</c> (whose type
    /// initializer calls it) never starts an agent-mode <see cref="AgentManager"/> next to the distro's Core. Must run
    /// before anything touches <c>AgentApi</c>. Idempotent.
    /// </summary>
    public static void EnterDistroMode()
    {
        if (IsDistroMode)
        {
            return;
        }

        _beforeDistroMode = InitializeAgent;
        InitializeAgent = DistroNoOp;
    }

    /// <summary>Unit tests only: restores <see cref="InitializeAgent"/> as it was before <see cref="EnterDistroMode"/>.</summary>
    public static void ResetDistroModeForTesting()
    {
        if (!IsDistroMode)
        {
            return;
        }

        InitializeAgent = _beforeDistroMode;
        _beforeDistroMode = null;
    }

    private static class CallOnce
    {
        static CallOnce()
        {
            // we must ensure that we hook up to ProcessExit and DomainUnload *before* log initialization.  Otherwise we can't log anything during OnExit.
            AppDomain.CurrentDomain.ProcessExit += (sender, args) => OnExit(sender, args);
            AppDomain.CurrentDomain.DomainUnload += (sender, args) => OnExit(sender, args);
            LoggerBootstrapper.Initialize();

            // Force agent to be initialized
            var agent = AgentManager.Instance;
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.PreserveSig)]
        public static void TouchMe()
        {
        }
    }
}
