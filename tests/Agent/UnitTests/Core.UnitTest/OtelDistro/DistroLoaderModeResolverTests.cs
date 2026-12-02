// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

// Pure parse helpers for the Revision 2 code-sharing gate (NR-636746). All run on every TFM; the live ProcessFallback
// reader is .NET Framework only and smoke-tested at the bottom.
[TestFixture]
public class DistroLoaderModeResolverTests
{
    // --- ParseEnv (COMPlus_LoaderOptimization, hex) ---

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void ParseEnv_UnsetOrEmpty_IsNull(string value) =>
        Assert.That(DistroLoaderModeResolver.ParseEnv(value), Is.Null);

    [TestCase("1", DistroLoaderMode.SingleDomain)]
    [TestCase("2", DistroLoaderMode.MultiDomain)]
    [TestCase("3", DistroLoaderMode.MultiDomainHost)]
    [TestCase(" 2 ", DistroLoaderMode.MultiDomain)]     // trimmed
    [TestCase("0x3", DistroLoaderMode.MultiDomainHost)] // 0x prefix accepted
    [TestCase("0", DistroLoaderMode.Unknown)]           // out of range
    [TestCase("4", DistroLoaderMode.Unknown)]           // out of range
    [TestCase("a", DistroLoaderMode.Unknown)]           // hex 10 -> out of range
    [TestCase("zz", DistroLoaderMode.Unknown)]          // unparsable
    public void ParseEnv_Value(string value, DistroLoaderMode expectedMode)
    {
        var result = DistroLoaderModeResolver.ParseEnv(value);
        Assert.Multiple(() =>
        {
            Assert.That(result.HasValue, Is.True);
            Assert.That(result.Value.Mode, Is.EqualTo(expectedMode));
            Assert.That(result.Value.Source, Is.EqualTo(DistroLoaderModeSource.Env));
        });
    }

    // --- ParseRegistry (HKCU/HKLM LoaderOptimization REG_DWORD) ---

    [Test]
    public void ParseRegistry_NeitherSet_IsNull() =>
        Assert.That(DistroLoaderModeResolver.ParseRegistry(null, null), Is.Null);

    [Test]
    public void ParseRegistry_NonIntTypesIgnored_IsNull() =>
        // REG_SZ ("2") and a non-int numeric (long) are ignored like the CLR ignores them.
        Assert.That(DistroLoaderModeResolver.ParseRegistry("2", 2L), Is.Null);

    [TestCase(2, null, DistroLoaderMode.MultiDomain, DistroLoaderModeSource.RegistryHkcu)]     // only HKCU
    [TestCase(null, 3, DistroLoaderMode.MultiDomainHost, DistroLoaderModeSource.RegistryHklm)] // only HKLM
    [TestCase(5, null, DistroLoaderMode.Unknown, DistroLoaderModeSource.RegistryHkcu)]         // out of range -> Unknown
    [TestCase(1, 1, DistroLoaderMode.SingleDomain, DistroLoaderModeSource.RegistryHkcu)]       // tie -> HKCU
    [TestCase(3, 1, DistroLoaderMode.MultiDomainHost, DistroLoaderModeSource.RegistryHkcu)]    // MDH shares more than SingleDomain
    [TestCase(1, 2, DistroLoaderMode.MultiDomain, DistroLoaderModeSource.RegistryHklm)]        // differ -> more sharing (HKLM)
    [TestCase(2, 1, DistroLoaderMode.MultiDomain, DistroLoaderModeSource.RegistryHkcu)]        // differ -> more sharing (HKCU)
    [TestCase(5, 1, DistroLoaderMode.Unknown, DistroLoaderModeSource.RegistryHkcu)]            // Unknown wins (fail closed)
    [TestCase(1, 5, DistroLoaderMode.Unknown, DistroLoaderModeSource.RegistryHklm)]            // Unknown wins (fail closed)
    public void ParseRegistry_Value(object hkcu, object hklm, DistroLoaderMode expectedMode, DistroLoaderModeSource expectedSource)
    {
        var result = DistroLoaderModeResolver.ParseRegistry(hkcu, hklm);
        Assert.Multiple(() =>
        {
            Assert.That(result.HasValue, Is.True);
            Assert.That(result.Value.Mode, Is.EqualTo(expectedMode));
            Assert.That(result.Value.Source, Is.EqualTo(expectedSource));
        });
    }

    // --- ParseMainAttribute ---

    [Test]
    public void ParseMainAttribute_ReadFailed_IsUnknown()
    {
        var result = DistroLoaderModeResolver.ParseMainAttribute(true, null);
        Assert.Multiple(() =>
        {
            Assert.That(result.Mode, Is.EqualTo(DistroLoaderMode.Unknown));
            Assert.That(result.Source, Is.EqualTo(DistroLoaderModeSource.Unknown));
        });
    }

    [Test]
    public void ParseMainAttribute_ReadFailedOverridesValue_IsUnknown() =>
        Assert.That(DistroLoaderModeResolver.ParseMainAttribute(true, LoaderOptimization.MultiDomain).Mode,
            Is.EqualTo(DistroLoaderMode.Unknown));

    [Test]
    public void ParseMainAttribute_Absent_DefaultsToSingleDomain()
    {
        var result = DistroLoaderModeResolver.ParseMainAttribute(false, null);
        Assert.Multiple(() =>
        {
            Assert.That(result.Mode, Is.EqualTo(DistroLoaderMode.SingleDomain));
            Assert.That(result.Source, Is.EqualTo(DistroLoaderModeSource.Default));
        });
    }

    [TestCase(LoaderOptimization.SingleDomain, DistroLoaderMode.SingleDomain)]
    [TestCase(LoaderOptimization.MultiDomain, DistroLoaderMode.MultiDomain)]
    [TestCase(LoaderOptimization.MultiDomainHost, DistroLoaderMode.MultiDomainHost)]
    [TestCase(LoaderOptimization.NotSpecified, DistroLoaderMode.SingleDomain)]  // 0 -> single-domain
    [TestCase((LoaderOptimization)5, DistroLoaderMode.SingleDomain)]            // 5&3=1
    public void ParseMainAttribute_Present_MapsByDomainBits(LoaderOptimization attributeValue, DistroLoaderMode expectedMode)
    {
        var result = DistroLoaderModeResolver.ParseMainAttribute(false, attributeValue);
        Assert.Multiple(() =>
        {
            Assert.That(result.Mode, Is.EqualTo(expectedMode));
            Assert.That(result.Source, Is.EqualTo(DistroLoaderModeSource.MainAttribute));
        });
    }

    // --- Combine (env > registry > attribute) ---

    [Test]
    public void Combine_EnvWins()
    {
        var env = new DistroLoaderModeFallback(DistroLoaderMode.MultiDomain, DistroLoaderModeSource.Env);
        var reg = new DistroLoaderModeFallback(DistroLoaderMode.SingleDomain, DistroLoaderModeSource.RegistryHkcu);
        var attr = new DistroLoaderModeFallback(DistroLoaderMode.SingleDomain, DistroLoaderModeSource.MainAttribute);
        Assert.That(DistroLoaderModeResolver.Combine(env, reg, attr).Source, Is.EqualTo(DistroLoaderModeSource.Env));
    }

    [Test]
    public void Combine_RegistryWinsWhenNoEnv()
    {
        var reg = new DistroLoaderModeFallback(DistroLoaderMode.MultiDomainHost, DistroLoaderModeSource.RegistryHklm);
        var attr = new DistroLoaderModeFallback(DistroLoaderMode.SingleDomain, DistroLoaderModeSource.MainAttribute);
        Assert.That(DistroLoaderModeResolver.Combine(null, reg, attr).Source, Is.EqualTo(DistroLoaderModeSource.RegistryHklm));
    }

    [Test]
    public void Combine_AttributeWhenNeitherEnvNorRegistry()
    {
        var attr = new DistroLoaderModeFallback(DistroLoaderMode.MultiDomain, DistroLoaderModeSource.MainAttribute);
        Assert.That(DistroLoaderModeResolver.Combine(null, null, attr).Source, Is.EqualTo(DistroLoaderModeSource.MainAttribute));
    }

    // --- ResolveEffective (domain-reported wins when explicit; else fallback) ---

    [TestCase(LoaderOptimization.SingleDomain, DistroLoaderMode.SingleDomain)]
    [TestCase(LoaderOptimization.MultiDomain, DistroLoaderMode.MultiDomain)]
    [TestCase(LoaderOptimization.MultiDomainHost, DistroLoaderMode.MultiDomainHost)]
    [TestCase((LoaderOptimization)5, DistroLoaderMode.SingleDomain)]  // SingleDomain|DisallowBindings
    [TestCase((LoaderOptimization)6, DistroLoaderMode.MultiDomain)]   // MultiDomain|DisallowBindings
    public void ResolveEffective_ExplicitDomainReport_WinsOverFallback(LoaderOptimization domainReported, DistroLoaderMode expectedMode)
    {
        // Fallback is a poison value that would change the result if it were consulted.
        var fallback = new DistroLoaderModeFallback(DistroLoaderMode.Unknown, DistroLoaderModeSource.Env);
        var result = DistroLoaderModeResolver.ResolveEffective(domainReported, fallback);
        Assert.Multiple(() =>
        {
            Assert.That(result.Mode, Is.EqualTo(expectedMode));
            Assert.That(result.Source, Is.EqualTo(DistroLoaderModeSource.AppDomain));
        });
    }

    [TestCase(LoaderOptimization.NotSpecified)]
    [TestCase((LoaderOptimization)4)] // NotSpecified|DisallowBindings
    public void ResolveEffective_NotSpecified_UsesFallback(LoaderOptimization domainReported)
    {
        var fallback = new DistroLoaderModeFallback(DistroLoaderMode.MultiDomain, DistroLoaderModeSource.RegistryHklm);
        var result = DistroLoaderModeResolver.ResolveEffective(domainReported, fallback);
        Assert.Multiple(() =>
        {
            Assert.That(result.Mode, Is.EqualTo(DistroLoaderMode.MultiDomain));
            Assert.That(result.Source, Is.EqualTo(DistroLoaderModeSource.RegistryHklm));
        });
    }

#if NETFRAMEWORK
    [Test] // Smoke: the live reader resolves some valid fallback for the test host without throwing, and is cached.
    public void ProcessFallback_LiveReader_ReturnsDefinedValueAndIsStable()
    {
        var first = DistroLoaderModeResolver.ProcessFallback;
        var second = DistroLoaderModeResolver.ProcessFallback;
        Assert.Multiple(() =>
        {
            Assert.That(Enum.IsDefined(typeof(DistroLoaderMode), first.Mode), Is.True);
            Assert.That(Enum.IsDefined(typeof(DistroLoaderModeSource), first.Source), Is.True);
            Assert.That(second.Mode, Is.EqualTo(first.Mode));   // cached (Lazy) -> stable
            Assert.That(second.Source, Is.EqualTo(first.Source));
        });
    }
#endif
}
