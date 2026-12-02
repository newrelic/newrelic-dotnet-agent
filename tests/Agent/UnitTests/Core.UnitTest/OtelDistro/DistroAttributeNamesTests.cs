// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroAttributeNamesTests
{
    private static readonly byte[] Token = { 0xB7, 0x7A, 0x5C, 0x56, 0x19, 0x34, 0xE0, 0x89 };

    private static DistroAttributedMethod Method(string assembly = "Acme.Lib", string type = "Acme.Repo`1+Inner", string method = "Do", params string[] parameters) =>
        new DistroAttributedMethod(assembly, type, method, parameters, 0, null);

    [Test]
    public void MethodKey_IsStable()
    {
        var key = DistroAttributeNames.MethodKey(Method(parameters: new[] { "System.String", "System.Int32" }));

        Assert.That(key, Is.EqualTo("Acme.Lib|Acme.Repo`1+Inner|Do|System.String,System.Int32"));
        Assert.That(DistroAttributeNames.MethodKey(Method(parameters: new[] { "System.String", "System.Int32" })), Is.EqualTo(key));
    }

    [Test]
    public void MethodKey_NoParameters_EndsWithEmptyList()
    {
        Assert.That(DistroAttributeNames.MethodKey(Method()), Is.EqualTo("Acme.Lib|Acme.Repo`1+Inner|Do|"));
    }

    [Test]
    public void IdentityHash_Golden_PinsTheScheme()
    {
        Assert.That(DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), Token), Is.EqualTo("A9726A3895F71B4F"));
        Assert.That(DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), null), Is.EqualTo("1F27BFE77B7CAC95"));
    }

    [Test]
    public void IdentityHash_EmptyToken_SameAsNullToken()
    {
        Assert.That(DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), Array.Empty<byte>()),
            Is.EqualTo(DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), null)));
    }

    [Test]
    public void IdentityHash_NullVersion_DoesNotThrowAndDiffers()
    {
        var withVersion = DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), null);
        var withoutVersion = DistroAttributeNames.IdentityHash("Acme.Lib", null, null);

        Assert.That(withoutVersion, Has.Length.EqualTo(16));
        Assert.That(withoutVersion, Is.Not.EqualTo(withVersion));
    }

    [Test]
    public void IdentityHash_DiffersByVersionAndToken()
    {
        var baseline = DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), Token);

        Assert.That(baseline, Has.Length.EqualTo(16));
        Assert.That(baseline, Does.Match("^[0-9A-F]{16}$"));
        Assert.That(DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 5), Token), Is.Not.EqualTo(baseline));
        Assert.That(DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), null), Is.Not.EqualTo(baseline));
        Assert.That(DistroAttributeNames.IdentityHash("Acme.Lib2", new Version(1, 2, 3, 4), Token), Is.Not.EqualTo(baseline));
        Assert.That(DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), Token), Is.EqualTo(baseline));
    }

    [Test]
    public void CompanionName_Format()
    {
        Assert.That(DistroAttributeNames.CompanionName("A9726A3895F71B4F", 3), Is.EqualTo("NewRelic.OtelDistro.Attr._A9726A3895F71B4F_3"));
    }

    [Test]
    public void CompanionName_RoundTripsThroughTryParse()
    {
        var name = DistroAttributeNames.CompanionName("A9726A3895F71B4F", 12);

        Assert.That(DistroAttributeNames.TryParseCompanionName(name, out var hash, out var batch), Is.True);
        Assert.That(hash, Is.EqualTo("A9726A3895F71B4F"));
        Assert.That(batch, Is.EqualTo(12));

        var display = name + ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=0123456789abcdef";
        Assert.That(DistroAttributeNames.TryParseCompanionName(display, out hash, out batch), Is.True);
        Assert.That(hash, Is.EqualTo("A9726A3895F71B4F"));
        Assert.That(batch, Is.EqualTo(12));

        var unsignedDisplay = name + ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
        Assert.That(DistroAttributeNames.TryParseCompanionName(unsignedDisplay, out hash, out batch), Is.True);
        Assert.That(batch, Is.EqualTo(12));
    }

    // A name can come back from the loader or a host with the hash in lowercase; every lookup keys on the uppercase form
    // IdentityHash produces.
    [Test]
    public void TryParseCompanionName_LowercaseHash_NormalizedToUppercase()
    {
        Assert.That(DistroAttributeNames.TryParseCompanionName("NewRelic.OtelDistro.Attr._a9726a3895f71b4f_2", out var hash, out var batch), Is.True);
        Assert.That(hash, Is.EqualTo("A9726A3895F71B4F"));
        Assert.That(batch, Is.EqualTo(2));
    }

    [Test]
    public void IdentityHash_AssemblyName_UsesNameVersionAndToken()
    {
        var name = new System.Reflection.AssemblyName("Acme.Lib, Version=1.2.3.4, Culture=neutral, PublicKeyToken=b77a5c561934e089");

        Assert.That(DistroAttributeNames.IdentityHash(name), Is.EqualTo(DistroAttributeNames.IdentityHash("Acme.Lib", new Version(1, 2, 3, 4), Token)));
    }

    [Test]
    public void IdentityHash_LoadedAssembly_SameAsItsGetName()
    {
        var assembly = typeof(DistroAttributeNames).Assembly;
        var name = assembly.GetName();

        Assert.That(DistroAttributeNames.IdentityHash(name), Is.EqualTo(DistroAttributeNames.IdentityHash(name.Name, name.Version, name.GetPublicKeyToken())));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("Acme.Lib")]
    [TestCase("NewRelic.OtelDistro.Attr")]
    [TestCase("NewRelic.OtelDistro.Attr._")]
    [TestCase("NewRelic.OtelDistro.Attr.Other")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4F")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4F_")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4F_0")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4F_-1")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4F_+1")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4F_1x")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4F_99999999999")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4_1")]
    [TestCase("NewRelic.OtelDistro.Attr._A9726A3895F71B4FF_1")]
    [TestCase("NewRelic.OtelDistro.Attr._G9726A3895F71B4F_1")]
    [TestCase("Other.OtelDistro.Attr._A9726A3895F71B4F_1")]
    public void TryParseCompanionName_ForeignOrMalformedName_False(string name)
    {
        Assert.That(DistroAttributeNames.TryParseCompanionName(name, out var hash, out var batch), Is.False);
        Assert.That(hash, Is.Null);
        Assert.That(batch, Is.EqualTo(0));
    }

    [Test]
    public void IntegrationTypeName_Golden_PinsTheScheme()
    {
        var key = DistroAttributeNames.MethodKey(Method(parameters: new[] { "System.String", "System.Int32" }));

        Assert.That(DistroAttributeNames.IntegrationTypeName(key), Is.EqualTo("NewRelic.OtelDistro.Attr.NrAttr_BFB5F2346F1BE032"));
    }

    [Test]
    public void IntegrationTypeName_SameKeySameName()
    {
        var a = DistroAttributeNames.IntegrationTypeName("k1");

        Assert.That(DistroAttributeNames.IntegrationTypeName("k1"), Is.EqualTo(a));
        Assert.That(DistroAttributeNames.IntegrationTypeName("k2"), Is.Not.EqualTo(a));
        Assert.That(a, Does.Match("^NewRelic\\.OtelDistro\\.Attr\\.NrAttr_[0-9A-F]{16}$"));
    }

    [Test]
    public void FunctionId_HighBitSet()
    {
        var id = DistroAttributeNames.FunctionId("k1");

        Assert.That(id & 0x8000000000000000UL, Is.EqualTo(0x8000000000000000UL));
        Assert.That(DistroAttributeNames.FunctionId("k1"), Is.EqualTo(id));
        Assert.That(DistroAttributeNames.FunctionId("k2"), Is.Not.EqualTo(id));
    }

    [Test]
    public void FunctionId_Golden_PinsTheScheme()
    {
        var key = DistroAttributeNames.MethodKey(Method(parameters: new[] { "System.String", "System.Int32" }));

        Assert.That(DistroAttributeNames.FunctionId(key), Is.EqualTo(0xE2D7B0056AEFEE55UL));
    }
}
