// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

// Gates 1-3. Gates 4-5 tests are added separately.
// Not covered: CheckCodeSharing's LoaderOptimization.MultiDomain branch. It needs an AppDomain created with
// MultiDomain, which the test host is not; the GAC branch (same method) is covered on net481.
[TestFixture]
public class DistroApiRedirectGatesTests
{
    // --- Gate 1: CheckAttributes ---

    [Test]
    public void CheckAttributes_BothFlags_ReturnsNull()
    {
        Assert.That(DistroApiRedirectGates.CheckAttributes(Method(nameof(GateSubjects.Both))), Is.Null);
    }

    [Test]
    public void CheckAttributes_NoInliningOnly_ReasonNamesNoOptimization()
    {
        Assert.That(DistroApiRedirectGates.CheckAttributes(Method(nameof(GateSubjects.NoInliningOnly))),
            Is.EqualTo("missing MethodImpl NoOptimization"));
    }

    [Test]
    public void CheckAttributes_NoOptimizationOnly_ReasonNamesNoInlining()
    {
        Assert.That(DistroApiRedirectGates.CheckAttributes(Method(nameof(GateSubjects.NoOptimizationOnly))),
            Is.EqualTo("missing MethodImpl NoInlining"));
    }

    [Test]
    public void CheckAttributes_Neither_ReasonNamesBoth()
    {
        Assert.That(DistroApiRedirectGates.CheckAttributes(Method(nameof(GateSubjects.Neither))),
            Is.EqualTo("missing MethodImpl NoInlining | NoOptimization"));
    }

    [Test]
    public void CheckAttributes_OtherFlagsAlongsideBoth_ReturnsNull()
    {
        Assert.That(DistroApiRedirectGates.CheckAttributes(Method(nameof(GateSubjects.BothPlusSynchronized))), Is.Null);
    }

    // --- Gate 2: CheckCodeSharing ---

    [Test]
    public void CheckCodeSharing_NonGacAssembly_ReturnsNull()
    {
        Assert.That(DistroApiRedirectGates.CheckCodeSharing(typeof(DistroApiRedirectGatesTests).Assembly), Is.Null);
    }

#if NETFRAMEWORK
    [Test]
    public void CheckCodeSharing_GacAssembly_Rejected()
    {
        // mscorlib is always loaded from the GAC on .NET Framework.
        Assert.That(DistroApiRedirectGates.CheckCodeSharing(typeof(object).Assembly),
            Is.EqualTo("API assembly loaded from the GAC (may be domain-neutral)"));
    }
#else
    [Test]
    public void CheckCodeSharing_Net_AlwaysNull()
    {
        // No GAC and no AppDomains on .NET: even the core library passes.
        Assert.That(DistroApiRedirectGates.CheckCodeSharing(typeof(object).Assembly), Is.Null);
    }
#endif

    // --- Gate 3: CheckPlatform ---

    [TestCase(false)]
    [TestCase(true)]
    public void CheckPlatform_X64_ReturnsNull(bool isNetFramework)
    {
        Assert.That(DistroApiRedirectGates.CheckPlatform(isNetFramework, Architecture.X64), Is.Null);
    }

    [Test]
    public void CheckPlatform_X86_Framework_ReturnsNull()
    {
        Assert.That(DistroApiRedirectGates.CheckPlatform(true, Architecture.X86), Is.Null);
    }

    [Test]
    public void CheckPlatform_X86_Net_Rejected()
    {
        Assert.That(DistroApiRedirectGates.CheckPlatform(false, Architecture.X86), Is.EqualTo("x86 on .NET is not supported yet"));
    }

    [TestCase(false, Architecture.Arm64, "Arm64 is not supported yet")]
    [TestCase(true, Architecture.Arm64, "Arm64 is not supported yet")]
    [TestCase(false, Architecture.Arm, "Arm is not supported yet")]
    public void CheckPlatform_Other_Rejected(bool isNetFramework, Architecture architecture, string expected)
    {
        Assert.That(DistroApiRedirectGates.CheckPlatform(isNetFramework, architecture), Is.EqualTo(expected));
    }

    [Test]
    public void CheckPlatform_Live_MatchesPureOverloadForRunningProcess()
    {
        var isNetFramework = RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal);
        Assert.That(DistroApiRedirectGates.CheckPlatform(),
            Is.EqualTo(DistroApiRedirectGates.CheckPlatform(isNetFramework, RuntimeInformation.ProcessArchitecture)));
    }

    // --- Gate result shape ---

    [Test]
    public void EntryShape_Slot_KindTargetNoReason()
    {
        var shape = DistroApiEntryShape.Slot(0x1000);
        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.PrecodeSlot));
            Assert.That(shape.Target, Is.EqualTo(0x1000));
            Assert.That(shape.Reason, Is.Null);
        });
    }

    [Test]
    public void EntryShape_Body_KindTargetNoReason()
    {
        var shape = DistroApiEntryShape.Body(0x2000);
        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.JitBody));
            Assert.That(shape.Target, Is.EqualTo(0x2000));
            Assert.That(shape.Reason, Is.Null);
        });
    }

    [Test]
    public void EntryShape_Rejected_KindNoneTargetZeroReason()
    {
        var shape = DistroApiEntryShape.Rejected("why");
        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
            Assert.That(shape.Target, Is.EqualTo(0));
            Assert.That(shape.Reason, Is.EqualTo("why"));
        });
    }

    private static MethodInfo Method(string name) =>
        typeof(GateSubjects).GetMethod(name, BindingFlags.Public | BindingFlags.Static);

    // One method per MethodImpl combination gate 1 distinguishes.
    public static class GateSubjects
    {
        [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
        public static void Both()
        {
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void NoInliningOnly()
        {
        }

        [MethodImpl(MethodImplOptions.NoOptimization)]
        public static void NoOptimizationOnly()
        {
        }

        public static void Neither()
        {
        }

        [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining | MethodImplOptions.Synchronized)]
        public static void BothPlusSynchronized()
        {
        }
    }
}
