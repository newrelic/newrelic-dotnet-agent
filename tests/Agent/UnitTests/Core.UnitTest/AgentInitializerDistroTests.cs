// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace NewRelic.Agent.Core;

[TestFixture]
public class AgentInitializerDistroTests
{
    [SetUp]
    public void SetUp()
    {
        AgentInitializer.ResetDistroModeForTesting();
    }

    [TearDown]
    public void TearDown()
    {
        AgentInitializer.ResetDistroModeForTesting();
    }

    [Test]
    public void IsDistroMode_Initially_False()
    {
        Assert.That(AgentInitializer.IsDistroMode, Is.False);
    }

    [Test]
    public void EnterDistroMode_InitializeAgentBecomesNoOp()
    {
        var original = AgentInitializer.InitializeAgent;

        AgentInitializer.EnterDistroMode();

        Assert.Multiple(() =>
        {
            Assert.That(AgentInitializer.IsDistroMode, Is.True);
            Assert.That(AgentInitializer.InitializeAgent, Is.Not.SameAs(original));
            Assert.That(() => AgentInitializer.InitializeAgent(), Throws.Nothing);
        });
    }

    [Test]
    public void EnterDistroMode_Twice_SameDelegateAndResetStillRestoresOriginal()
    {
        var original = AgentInitializer.InitializeAgent;

        AgentInitializer.EnterDistroMode();
        var first = AgentInitializer.InitializeAgent;
        AgentInitializer.EnterDistroMode();

        Assert.That(AgentInitializer.InitializeAgent, Is.SameAs(first));

        // The second call must not have overwritten the saved original with the no-op.
        AgentInitializer.ResetDistroModeForTesting();
        Assert.That(AgentInitializer.InitializeAgent, Is.SameAs(original));
    }

    [Test]
    public void ResetDistroModeForTesting_RestoresOriginal()
    {
        var original = AgentInitializer.InitializeAgent;
        AgentInitializer.EnterDistroMode();

        AgentInitializer.ResetDistroModeForTesting();

        Assert.Multiple(() =>
        {
            Assert.That(AgentInitializer.InitializeAgent, Is.SameAs(original));
            Assert.That(AgentInitializer.IsDistroMode, Is.False);
        });
    }

    [Test]
    public void ResetDistroModeForTesting_NotInDistroMode_LeavesDelegateAlone()
    {
        var original = AgentInitializer.InitializeAgent;

        AgentInitializer.ResetDistroModeForTesting();

        Assert.That(AgentInitializer.InitializeAgent, Is.SameAs(original));
    }
}
