// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

// Gates 1-3. Gates 4-5 tests are added separately.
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

    // --- Gate 2: CheckCodeSharing (Revision 2) ---

    // Core mapping from an already-resolved effective mode + GAC flag to a decision. Runs on every TFM.
    [TestCase(false, DistroLoaderMode.MultiDomain,     DistroCodeSharingDecision.RefuseMultiDomain)]
    [TestCase(true,  DistroLoaderMode.MultiDomain,     DistroCodeSharingDecision.RefuseMultiDomain)]
    [TestCase(false, DistroLoaderMode.MultiDomainHost, DistroCodeSharingDecision.Patch)]
    [TestCase(true,  DistroLoaderMode.MultiDomainHost, DistroCodeSharingDecision.RefuseMultiDomainHostGac)]
    [TestCase(false, DistroLoaderMode.SingleDomain,    DistroCodeSharingDecision.Patch)]
    [TestCase(true,  DistroLoaderMode.SingleDomain,    DistroCodeSharingDecision.PatchGacPerDomain)]
    [TestCase(false, DistroLoaderMode.Unknown,         DistroCodeSharingDecision.RefuseUnknownLoaderMode)]
    [TestCase(true,  DistroLoaderMode.Unknown,         DistroCodeSharingDecision.RefuseUnknownLoaderMode)]
    public void DecideFromEffective_Table(bool isGac, DistroLoaderMode mode, DistroCodeSharingDecision expected) =>
        Assert.That(DistroApiRedirectGates.DecideFromEffective(isGac, mode), Is.EqualTo(expected));

    // Full pure decision: domainReported + fallback. An explicit domain report (1/2/3, with DisallowBindings bit 4
    // masked off) decides and the fallback is ignored; NotSpecified (0, or 4=NotSpecified+DisallowBindings) consults
    // the fallback. Columns: isGac, domainReported, fallbackMode, expected. The fallbackMode is deliberately set to a
    // value that would change the outcome, to prove it is (or is not) consulted.
    // Explicit domain report wins — fallback ignored:
    [TestCase(true,  LoaderOptimization.MultiDomain,     DistroLoaderMode.SingleDomain,    DistroCodeSharingDecision.RefuseMultiDomain)]
    [TestCase(false, LoaderOptimization.SingleDomain,    DistroLoaderMode.MultiDomain,     DistroCodeSharingDecision.Patch)]
    [TestCase(true,  LoaderOptimization.SingleDomain,    DistroLoaderMode.MultiDomain,     DistroCodeSharingDecision.PatchGacPerDomain)]
    [TestCase(true,  LoaderOptimization.MultiDomainHost, DistroLoaderMode.SingleDomain,    DistroCodeSharingDecision.RefuseMultiDomainHostGac)]
    [TestCase(false, LoaderOptimization.MultiDomainHost, DistroLoaderMode.Unknown,         DistroCodeSharingDecision.Patch)]
    // DisallowBindings (4) masks off: 6&3=MultiDomain, 7&3=MultiDomainHost, 5&3=SingleDomain — still explicit, fallback ignored.
    [TestCase(true,  (LoaderOptimization)6, DistroLoaderMode.SingleDomain, DistroCodeSharingDecision.RefuseMultiDomain)]
    [TestCase(true,  (LoaderOptimization)7, DistroLoaderMode.SingleDomain, DistroCodeSharingDecision.RefuseMultiDomainHostGac)]
    [TestCase(true,  (LoaderOptimization)5, DistroLoaderMode.MultiDomain,  DistroCodeSharingDecision.PatchGacPerDomain)]
    // NotSpecified (0) — fallback decides:
    [TestCase(true,  LoaderOptimization.NotSpecified, DistroLoaderMode.SingleDomain,    DistroCodeSharingDecision.PatchGacPerDomain)]
    [TestCase(false, LoaderOptimization.NotSpecified, DistroLoaderMode.SingleDomain,    DistroCodeSharingDecision.Patch)]
    [TestCase(true,  LoaderOptimization.NotSpecified, DistroLoaderMode.MultiDomain,     DistroCodeSharingDecision.RefuseMultiDomain)]
    [TestCase(true,  LoaderOptimization.NotSpecified, DistroLoaderMode.MultiDomainHost, DistroCodeSharingDecision.RefuseMultiDomainHostGac)]
    [TestCase(false, LoaderOptimization.NotSpecified, DistroLoaderMode.MultiDomainHost, DistroCodeSharingDecision.Patch)]
    [TestCase(true,  LoaderOptimization.NotSpecified, DistroLoaderMode.Unknown,         DistroCodeSharingDecision.RefuseUnknownLoaderMode)]
    // NotSpecified + DisallowBindings (4) also consults the fallback:
    [TestCase(true,  (LoaderOptimization)4, DistroLoaderMode.Unknown, DistroCodeSharingDecision.RefuseUnknownLoaderMode)]
    public void CheckCodeSharing_Decision(bool isGac, LoaderOptimization domainReported, DistroLoaderMode fallbackMode, DistroCodeSharingDecision expected) =>
        Assert.That(DistroApiRedirectGates.CheckCodeSharing(isGac, domainReported, Fallback(fallbackMode)), Is.EqualTo(expected));

    [TestCase(DistroCodeSharingDecision.RefuseMultiDomain,        DistroLoaderModeSource.Env,
        "effective LoaderOptimization.MultiDomain from the COMPlus_LoaderOptimization environment variable (all assemblies domain-neutral)")]
    [TestCase(DistroCodeSharingDecision.RefuseMultiDomainHostGac, DistroLoaderModeSource.AppDomain,
        "API assembly GAC'd under effective LoaderOptimization.MultiDomainHost from the AppDomain's reported LoaderOptimization (domain-neutral)")]
    [TestCase(DistroCodeSharingDecision.RefuseUnknownLoaderMode,  DistroLoaderModeSource.Unknown,
        "the process loader-optimization mode could not be determined (an unrecognized loader-optimization setting)")]
    public void CodeSharingRefusalReason_Refuse(DistroCodeSharingDecision d, DistroLoaderModeSource source, string expected) =>
        Assert.That(DistroApiRedirectGates.CodeSharingRefusalReason(d, Fallback(DistroLoaderMode.MultiDomain, source)), Is.EqualTo(expected));

    [TestCase(DistroCodeSharingDecision.Patch)]
    [TestCase(DistroCodeSharingDecision.PatchGacPerDomain)]
    public void CodeSharingRefusalReason_Patch_IsNull(DistroCodeSharingDecision d) =>
        Assert.That(DistroApiRedirectGates.CodeSharingRefusalReason(d, Fallback(DistroLoaderMode.SingleDomain, DistroLoaderModeSource.AppDomain)), Is.Null);

    [TestCase(DistroLoaderModeSource.AppDomain,    "the AppDomain's reported LoaderOptimization")]
    [TestCase(DistroLoaderModeSource.Env,          "the COMPlus_LoaderOptimization environment variable")]
    [TestCase(DistroLoaderModeSource.RegistryHkcu, @"HKCU\SOFTWARE\Microsoft\.NETFramework\LoaderOptimization")]
    [TestCase(DistroLoaderModeSource.RegistryHklm, @"HKLM\SOFTWARE\Microsoft\.NETFramework\LoaderOptimization")]
    [TestCase(DistroLoaderModeSource.MainAttribute, "the entry assembly's [LoaderOptimization] attribute")]
    [TestCase(DistroLoaderModeSource.Default,      "no loader-optimization setting found (defaulted to SingleDomain)")]
    [TestCase(DistroLoaderModeSource.Unknown,      "an unrecognized loader-optimization setting")]
    public void DescribeSource_AllValues(DistroLoaderModeSource source, string expected) =>
        Assert.That(DistroApiRedirectGates.DescribeSource(source), Is.EqualTo(expected));

    [TestCase(LoaderOptimization.NotSpecified,    "NotSpecified")]
    [TestCase(LoaderOptimization.SingleDomain,    "SingleDomain")]
    [TestCase(LoaderOptimization.MultiDomain,     "MultiDomain")]
    [TestCase(LoaderOptimization.MultiDomainHost, "MultiDomainHost")]
    [TestCase((LoaderOptimization)4, "NotSpecified+DisallowBindings")]
    [TestCase((LoaderOptimization)5, "SingleDomain+DisallowBindings")]
    [TestCase((LoaderOptimization)7, "MultiDomainHost+DisallowBindings")]
    public void DescribeLoaderOptimization_FormatsCompositesReadably(LoaderOptimization opt, string expected) =>
        Assert.That(DistroApiRedirectGates.DescribeLoaderOptimization(opt), Is.EqualTo(expected));

    private static DistroLoaderModeFallback Fallback(DistroLoaderMode mode, DistroLoaderModeSource source = DistroLoaderModeSource.Env) =>
        new DistroLoaderModeFallback(mode, source);

#if NETFRAMEWORK
    [Test] // the live wrapper resolves the effective mode from live facts (reported value + cached process fallback)
    // and returns the reported value and effective mode so the caller logs them.
    public void CheckCodeSharing_LiveGacAssembly_AppliesDecisionToLiveFacts()
    {
        var apiAssembly = typeof(object).Assembly; // mscorlib is GAC'd
        var domainReported = AppDomain.CurrentDomain.SetupInformation.LoaderOptimization;
        var effective = DistroLoaderModeResolver.ResolveEffective(domainReported, DistroLoaderModeResolver.ProcessFallback);
        var expected = DistroApiRedirectGates.DecideFromEffective(apiAssembly.GlobalAssemblyCache, effective.Mode);

        var result = DistroApiRedirectGates.CheckCodeSharing(apiAssembly);

        Assert.Multiple(() =>
        {
            Assert.That(result.Decision, Is.EqualTo(expected));
            Assert.That(result.DomainReported, Is.EqualTo(domainReported));
            Assert.That(result.Effective.Mode, Is.EqualTo(effective.Mode));
            Assert.That(result.Effective.Source, Is.EqualTo(effective.Source));
        });
    }

    [Test] // a non-GAC copy follows the effective mode (Patch unless MultiDomain or Unknown)
    public void CheckCodeSharing_LiveNonGacAssembly_FollowsEffectiveMode()
    {
        var effective = DistroLoaderModeResolver.ResolveEffective(
            AppDomain.CurrentDomain.SetupInformation.LoaderOptimization, DistroLoaderModeResolver.ProcessFallback);
        var expected = DistroApiRedirectGates.DecideFromEffective(false, effective.Mode);
        Assert.That(DistroApiRedirectGates.CheckCodeSharing(typeof(DistroApiRedirectGatesTests).Assembly).Decision,
            Is.EqualTo(expected));
    }
#else
    [Test]
    public void CheckCodeSharing_Live_Net_AlwaysPatches()
    {
        var result = DistroApiRedirectGates.CheckCodeSharing(typeof(object).Assembly);
        Assert.Multiple(() =>
        {
            Assert.That(result.Decision, Is.EqualTo(DistroCodeSharingDecision.Patch));
            Assert.That(result.Effective.Mode, Is.EqualTo(DistroLoaderMode.SingleDomain));
        });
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

    [Test]
    public void CheckPlatform_Arm64_Net_ReturnsNull()
    {
        Assert.That(DistroApiRedirectGates.CheckPlatform(false, Architecture.Arm64), Is.Null);
    }

    [Test]
    public void CheckPlatform_Arm64_Framework_Rejected()
    {
        Assert.That(DistroApiRedirectGates.CheckPlatform(true, Architecture.Arm64), Is.EqualTo("Arm64 on .NET Framework is not supported yet"));
    }

    [TestCase(false, Architecture.Arm, "Arm is not supported yet")]
    [TestCase(true, Architecture.Arm, "Arm is not supported yet")]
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
