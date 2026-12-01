// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Telerik.JustMock;

namespace NewRelic.Agent.Core.OtelDistro;

// Orchestration only: binding, kill switch, gates 1-3, the skip paths, counting and diagnostics. A successful redirect
// (gate 4 accepts a real entry) and a true second API copy are proven by the writer tests, the gate 4/5 tests and the
// integration tests; here the mocked memory returns bytes gate 4 rejects, so no native write is attempted.
[TestFixture]
public class DistroApiRedirectorTests
{

    private IDistroEnvironmentVariables _env;
    private IDistroNativeMemory _memory;
    private List<string> _metrics;

    [SetUp]
    public void SetUp()
    {
        _env = Mock.Create<IDistroEnvironmentVariables>();
        _memory = Mock.Create<IDistroNativeMemory>();

        DistroConfigMetrics.ResetForTesting();
        _metrics = new List<string>();
        DistroConfigMetrics.SetMetricSink(_metrics.Add);
    }

    [TearDown]
    public void TearDown()
    {
        DistroConfigMetrics.ResetForTesting();
    }

    // --- Kill switch ---

    [TestCase("false", false)]
    [TestCase("False", false)]
    [TestCase("FALSE", false)]
    [TestCase(" false ", false)]
    [TestCase("true", true)]
    [TestCase("0", true)]
    [TestCase("", true)]
    [TestCase(null, true)]
    public void KillSwitch_OnlyTrimmedFalseDisables(string value, bool expectedEnabled)
    {
        Mock.Arrange(() => _env.Get(DistroApiRedirector.KillSwitchVariable)).Returns(value);

        var redirector = Create(typeof(CoreEmpty));

        Assert.That(redirector.Enabled, Is.EqualTo(expectedEnabled));
    }

    [TestCase("false", true)]
    [TestCase("0", false)]
    [TestCase(null, false)]
    public void IsKillSwitchOff_PureValues(string value, bool expectedOff)
    {
        Assert.That(DistroApiRedirector.IsKillSwitchOff(value), Is.EqualTo(expectedOff));
    }

    [Test]
    public void Disabled_RecordsDisabledMetric_AndOnAssemblyLoadedNoOp()
    {
        Mock.Arrange(() => _env.Get(DistroApiRedirector.KillSwitchVariable)).Returns("false");

        var redirector = Create(typeof(CoreEmpty));
        redirector.OnAssemblyLoaded(typeof(global::NewRelic.Api.Agent.NewRelic).Assembly);

        Assert.Multiple(() =>
        {
            Assert.That(_metrics, Does.Contain(DistroApiRedirector.DisabledMetricName));
            AssertNoMemoryRead();
        });
    }

    // --- Assembly matching ---

    [Test]
    public void OnAssemblyLoaded_OtherAssembly_Ignored()
    {
        var redirector = Create(typeof(CoreEmpty));

        redirector.OnAssemblyLoaded(typeof(object).Assembly);

        AssertNoMemoryRead();
    }

    [Test]
    public void OnAssemblyLoaded_Null_DoesNotThrow()
    {
        var redirector = Create(typeof(CoreEmpty));

        Assert.That(() => redirector.OnAssemblyLoaded(null), Throws.Nothing);
    }

    [Test]
    public void CheckAlreadyLoaded_ApiAssembly_PatchesInPlace_ThenIgnoresSecondLoad()
    {
        // D6 (owner 2026-11-30): an already-loaded API copy must be patched, not skipped (the IIS/.NET Framework case).
        // CoreEmpty gives the real API no twins, so every stub is left as a stub and no memory is touched, but the
        // AlreadyLoaded metric and the single-processing (MarkSeen) are what this asserts.
        var redirector = Create(typeof(CoreEmpty));
        var apiAssembly = typeof(global::NewRelic.Api.Agent.NewRelic).Assembly;

        redirector.CheckAlreadyLoaded(new[] { apiAssembly });
        redirector.OnAssemblyLoaded(apiAssembly); // already marked seen -> processed once

        Assert.That(_metrics, Does.Contain(AlreadyLoadedMetric));
    }

    [Test]
    public void CheckAlreadyLoaded_NoApiAssembly_DoesNothing()
    {
        var redirector = Create(typeof(CoreEmpty));

        redirector.CheckAlreadyLoaded(new[] { typeof(object).Assembly });

        Assert.That(_metrics, Does.Not.Contain(AlreadyLoadedMetric));
    }

    // --- Binding / gate outcomes via the Redirect seam ---

    [Test]
    public void Redirect_NoTwin_LeftAsStub_NotCountedAsSkip()
    {
        var redirector = Create(typeof(CoreEmpty));

        redirector.Redirect(typeof(ApiNoTwin).Assembly, typeof(ApiNoTwin));

        Assert.Multiple(() =>
        {
            Assert.That(_metrics, Does.Not.Contain(SkipMetric(DistroApiSkipReason.NoTwin)));
            AssertNoMemoryRead(); // no twin -> never reaches the native path
        });
    }

    [Test]
    public void Redirect_Gate1Fails_SkipsAttributes_NoMemoryRead()
    {
        var redirector = Create(typeof(CoreNoAttr));

        redirector.Redirect(typeof(ApiNoAttr).Assembly, typeof(ApiNoAttr));

        Assert.Multiple(() =>
        {
            Assert.That(_metrics, Does.Contain(SkipMetric(DistroApiSkipReason.Attributes)));
            AssertNoMemoryRead();
        });
    }

    [Test]
    public void Redirect_UnsupportedPlatform_SkipsEveryStubOnce()
    {
        // An assembly-wide reason (here x86 on .NET) blocks every twin with one cause: one metric for the copy.
        var redirector = Create(typeof(CoreAttrOk), isNetFramework: false, architecture: Architecture.X86);

        redirector.Redirect(typeof(ApiAttrOk).Assembly, typeof(ApiAttrOk));

        Assert.Multiple(() =>
        {
            Assert.That(_metrics, Does.Contain(SkipMetric(DistroApiSkipReason.Platform)));
            AssertNoMemoryRead();
        });
    }

#if NETFRAMEWORK
    [Test]
    public void Redirect_GacApiAssembly_SkipsEveryStubWithCodeSharing()
    {
        // A GAC assembly stands in for a domain-neutral API copy; CheckCodeSharing rejects the whole copy.
        var redirector = Create(typeof(CoreAttrOk));

        redirector.Redirect(typeof(object).Assembly, typeof(ApiAttrOk));

        Assert.Multiple(() =>
        {
            Assert.That(_metrics, Does.Contain(SkipMetric(DistroApiSkipReason.CodeSharing)));
            AssertNoMemoryRead();
        });
    }
#endif

    [Test]
    public void Redirect_EntryShapeRejected_SkipsEntryShape()
    {
        Mock.Arrange(() => _memory.Read(Arg.AnyLong, Arg.AnyInt)).Returns(new byte[DistroApiRedirectGates.EntryBytesNeeded]);
        var redirector = Create(typeof(CoreAttrOk));

        redirector.Redirect(typeof(ApiAttrOk).Assembly, typeof(ApiAttrOk));

        Assert.That(_metrics, Does.Contain(SkipMetric(DistroApiSkipReason.EntryShape)));
    }

    [Test]
    public void Redirect_StubThrows_ContinuesAndNeverThrows()
    {
        Mock.Arrange(() => _memory.Read(Arg.AnyLong, Arg.AnyInt)).Throws(new InvalidOperationException("boom"));
        var redirector = Create(typeof(CoreTwoStubs));

        Assert.That(() => redirector.Redirect(typeof(ApiTwoStubs).Assembly, typeof(ApiTwoStubs)), Throws.Nothing);

        // Both stubs skipped, none redirected (Record ignores a zero count, so no Redirected name is emitted).
        Assert.That(_metrics, Does.Not.Contain(DistroApiRedirector.RedirectedMetricName));
    }

    [Test]
    public void Redirect_BindThrows_NeverEscapes()
    {
        var redirector = Create(typeof(CoreEmpty));

        // A null apiType makes Bind throw inside Redirect; the catch must swallow it.
        Assert.That(() => redirector.Redirect(typeof(CoreEmpty).Assembly, null), Throws.Nothing);
    }

    [Test]
    public void Redirect_InitializePublicAgentRedirected_HandsPublicAgentToCore()
    {
        // C1: after redirecting InitializePublicAgent, the coordinator must re-run the hand-off (GetAgent -> Core twin),
        // because the API class constructor may already have called the unpatched stub.
        CoreWithInit.Received = null;
        var stub = typeof(ApiWithInit).GetMethod("InitializePublicAgent", BindingFlags.NonPublic | BindingFlags.Static);
        RuntimeHelpers.PrepareMethod(stub.MethodHandle);
        var entryAddress = stub.MethodHandle.GetFunctionPointer().ToInt64();
        var slot = (entryAddress + 0x4000) & ~7L;
        var disp = (int)(slot - (entryAddress + 6));

        Mock.Arrange(() => _memory.Read(entryAddress, DistroApiRedirectGates.EntryBytesNeeded)).Returns(BuildNetX64Precode(disp));
        Mock.Arrange(() => _memory.ReadPointer(slot)).Returns(0x1000L);
        Mock.Arrange(() => _memory.IsWritable(slot, IntPtr.Size)).Returns(true);

        var redirector = Create(typeof(CoreWithInit));
        redirector.Redirect(typeof(ApiWithInit).Assembly, typeof(ApiWithInit));

        Assert.That(CoreWithInit.Received, Is.SameAs(ApiWithInit.Sentinel));
    }

    [Test]
    public void Redirect_NetX64PrecodeAccepted_RepointsSlotAndCountsRedirected()
    {
        var stub = typeof(ApiAttrOk).GetMethod(nameof(ApiAttrOk.M));
        RuntimeHelpers.PrepareMethod(stub.MethodHandle);
        var entryAddress = stub.MethodHandle.GetFunctionPointer().ToInt64();

        // An 8-aligned fake slot, encoded as the FixupPrecode's rip-relative displacement so gate 5 accepts it.
        var slot = (entryAddress + 0x4000) & ~7L;
        var disp = (int)(slot - (entryAddress + 6));

        Mock.Arrange(() => _memory.Read(entryAddress, DistroApiRedirectGates.EntryBytesNeeded)).Returns(BuildNetX64Precode(disp));
        Mock.Arrange(() => _memory.ReadPointer(slot)).Returns(0x1000L); // resolved to compiled code, != entryAddress + 6
        Mock.Arrange(() => _memory.IsWritable(slot, IntPtr.Size)).Returns(true);

        var redirector = Create(typeof(CoreAttrOk));
        redirector.Redirect(typeof(ApiAttrOk).Assembly, typeof(ApiAttrOk));

        Assert.Multiple(() =>
        {
            Mock.Assert(() => _memory.WritePointer(slot, Arg.AnyLong), Occurs.Once());
            Assert.That(_metrics, Does.Contain(DistroApiRedirector.RedirectedMetricName));
        });
    }

    // The .NET x64 FixupPrecode shape gate 4 recognises (RESULTS.md), with a caller-chosen displacement.
    private static byte[] BuildNetX64Precode(int displacement)
    {
        var b = new byte[DistroApiRedirectGates.EntryBytesNeeded];
        b[0] = 0xFF;
        b[1] = 0x25;
        BitConverter.GetBytes(displacement).CopyTo(b, 2);
        b[6] = 0x4C;
        b[7] = 0x8B;
        b[8] = 0x15;
        b[13] = 0xFF;
        b[14] = 0x25;
        return b;
    }

    private DistroApiRedirector Create(Type twinType, bool isNetFramework = false, Architecture architecture = Architecture.X64) =>
        new DistroApiRedirector(_env, _memory, twinType, isNetFramework, architecture);

    private void AssertNoMemoryRead() =>
        Mock.Assert(() => _memory.Read(Arg.AnyLong, Arg.AnyInt), Occurs.Never());

    private static string SkipMetric(DistroApiSkipReason reason) => DistroApiRedirector.SkippedMetricPrefix + reason;

    private static readonly string AlreadyLoadedMetric = DistroApiRedirector.MetricPrefix + "AlreadyLoaded";

    // Fakes: each pair isolates one binding/gate outcome. [MethodImpl] mirrors the real API stubs.
    public static class CoreEmpty
    {
    }

    public static class ApiNoTwin
    {
        [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
        public static void Orphan(string s)
        {
        }
    }

    public static class ApiNoAttr
    {
        public static void M(string s)
        {
        }
    }

    public static class CoreNoAttr
    {
        public static void M(string s)
        {
        }
    }

    public static class ApiAttrOk
    {
        [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
        public static void M(string s)
        {
        }
    }

    public static class CoreAttrOk
    {
        public static void M(string s)
        {
        }
    }

    public static class ApiTwoStubs
    {
        [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
        public static void A(string s)
        {
        }

        [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
        public static void B(string s)
        {
        }
    }

    public static class CoreTwoStubs
    {
        public static void A(string s)
        {
        }

        public static void B(string s)
        {
        }
    }

    // GetAgent is excluded from binding; InitializePublicAgent (private static, like the real API) is bound.
    public static class ApiWithInit
    {
        public static readonly object Sentinel = new object();

        public static object GetAgent() => Sentinel;

        [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
        private static void InitializePublicAgent(object publicAgent)
        {
        }
    }

    public static class CoreWithInit
    {
        public static object Received;

        public static void InitializePublicAgent(object publicAgent) => Received = publicAgent;
    }
}
