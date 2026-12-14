// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NUnit.Framework;
using static NewRelic.Agent.Core.OtelDistro.InstrumentationDefinitionsTableTestData;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroXmlPrecedenceGateTests
{
    private const string AssemblyName = "Asm";
    private const string TypeName = "NS.Type";
    private const string MethodName = "Method";
    private static readonly string[] ParameterTypeNames = { "System.String" };

    private static DistroInstrumentationSites ReadBuildTime(bool defaultOff)
    {
        var table = Build(new Row
        {
            Assembly = AssemblyName,
            Type = TypeName,
            Method = MethodName,
            Signature = new[] { "_", "System.String" },
            TracerFactory = "ShippedFactory",
            ArgumentSignature = "System.String",
            DefaultOff = defaultOff,
        });
        var ok = InstrumentationDefinitionsTable.TryRead(table, out _, out var sites, out _, out var failureReason);
        Assert.That(ok, Is.True, failureReason);
        return sites;
    }

    private static DistroXmlPrecedenceGate NewGate(DistroInstrumentationSites buildTime, IDistroOtelOwnership otelOwnership) =>
        new DistroXmlPrecedenceGate(buildTime, new DistroSiteDirectory(buildTime, new DistroRuntimeSites()), otelOwnership);

    private static DistroResolvedXmlPoint NewResolvedPoint(string assemblyName = AssemblyName, string typeName = TypeName, string methodName = MethodName, string[] parameterTypeNames = null)
    {
        parameterTypeNames ??= ParameterTypeNames;
        var point = new DistroXmlRuntimePoint(
            file: "customer.xml",
            assemblyName: assemblyName,
            typeName: typeName,
            methodName: methodName,
            parameterTypeNames: parameterTypeNames,
            tracerFactoryName: "CustomerFactory",
            metricName: null,
            tracerArguments: 0,
            transactionNamingPriority: 0,
            minVersion: null,
            maxVersion: null,
            methodKeyHash: 1,
            pointKey: 1,
            logForwarding: false);

        var signatureTypes = new string[parameterTypeNames.Length + 1];
        signatureTypes[0] = "_";
        Array.Copy(parameterTypeNames, 0, signatureTypes, 1, parameterTypeNames.Length);
        var definition = new DistroCallTargetDefinition(assemblyName, typeName, methodName, signatureTypes, "NewRelic.OtelDistro.Attr.NrAttr_X");
        var site = new DistroInstrumentationSite("CustomerFactory", null, 0u, assemblyName, typeName, methodName, string.Join(",", parameterTypeNames), 1);

        return new DistroResolvedXmlPoint(point, assemblyName + "|" + typeName + "|" + methodName + "|" + string.Join(",", parameterTypeNames), parameterTypeNames.Length, parameterTypeNames, definition, site, null);
    }

    private sealed class FakeOtelOwnership : IDistroOtelOwnership
    {
        public bool Owns { get; set; }
        public string OwnerId { get; set; }

        public bool IsOwnedByActiveBuiltInIntegration(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, out string ownerId)
        {
            ownerId = Owns ? OwnerId : null;
            return Owns;
        }
    }

    [Test]
    public void Gate_ShippedOwnerOn_CustomerPointSuppressed()
    {
        var gate = NewGate(ReadBuildTime(defaultOff: false), new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint());

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.False);
            Assert.That(decision.OwnerKind, Is.EqualTo("NR"));
            Assert.That(decision.OwnerId, Is.EqualTo("ShippedFactory"));
        });
    }

    [Test]
    public void Gate_ShippedOwnerOff_CustomerPointAllowed()
    {
        var gate = NewGate(ReadBuildTime(defaultOff: true), new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint());

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.True);
            Assert.That(decision.OwnerKind, Is.Null);
            Assert.That(decision.OwnerId, Is.Null);
        });
    }

    [Test]
    public void Gate_OtelOwner_CustomerPointSuppressed()
    {
        var otelOwnership = new FakeOtelOwnership { Owns = true, OwnerId = "OtelIntegration.Foo" };
        var gate = NewGate(ReadBuildTime(defaultOff: true), otelOwnership);

        var decision = gate.Check(NewResolvedPoint());

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.False);
            Assert.That(decision.OwnerKind, Is.EqualTo("OTel"));
            Assert.That(decision.OwnerId, Is.EqualTo("OtelIntegration.Foo"));
        });
    }

    [Test]
    public void Gate_NrAndOtelBoth_NrWins()
    {
        var otelOwnership = new FakeOtelOwnership { Owns = true, OwnerId = "OtelIntegration.Foo" };
        var gate = NewGate(ReadBuildTime(defaultOff: false), otelOwnership);

        var decision = gate.Check(NewResolvedPoint());

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.False);
            Assert.That(decision.OwnerKind, Is.EqualTo("NR"));
            Assert.That(decision.OwnerId, Is.EqualTo("ShippedFactory"));
        });
    }

    [Test]
    public void Gate_NoOwner_Allowed()
    {
        var gate = NewGate(ReadBuildTime(defaultOff: true), new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint(methodName: "OtherMethod"));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.True);
            Assert.That(decision.OwnerKind, Is.Null);
            Assert.That(decision.OwnerId, Is.Null);
        });
    }

    [Test]
    public void Gate_ShippedOwner_SourceFileIncludedInOwnerId()
    {
        var table = Build(
            new[] { new ShippedFile { HomeName = "A.xml", ContentHash = 1, Compiled = true } },
            new Row
            {
                Assembly = AssemblyName,
                Type = TypeName,
                Method = MethodName,
                Signature = new[] { "_", "System.String" },
                TracerFactory = "ShippedFactory",
                ArgumentSignature = "System.String",
                SourceFile = 0,
            });
        var ok = InstrumentationDefinitionsTable.TryRead(table, out _, out var buildTime, out _, out var failureReason);
        Assert.That(ok, Is.True, failureReason);
        var gate = NewGate(buildTime, new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint());

        Assert.That(decision.OwnerId, Is.EqualTo("ShippedFactory (shipped file #0)"));
    }

    // An overload-wide shipped point (no `parameters` attribute) compiles to one site per arity, every one carrying
    // ArgumentSignature "" (IntegrationSourceEmitter.OverloadWideIntegration); this builds just one such site, which
    // is enough to exercise the gate's "any ON overload-wide site owns the method" path.
    private static DistroInstrumentationSites ReadOverloadWideBuildTime(bool defaultOff)
    {
        var table = Build(new Row
        {
            Assembly = AssemblyName,
            Type = TypeName,
            Method = MethodName,
            Signature = new[] { "_" },
            TracerFactory = "ShippedFactory",
            ArgumentSignature = "",
            DefaultOff = defaultOff,
        });
        var ok = InstrumentationDefinitionsTable.TryRead(table, out _, out var sites, out _, out var failureReason);
        Assert.That(ok, Is.True, failureReason);
        return sites;
    }

    [Test]
    public void Gate_OverloadWideShippedOn_OwnsOverloadWithParameters()
    {
        var gate = NewGate(ReadOverloadWideBuildTime(defaultOff: false), new FakeOtelOwnership());

        // The customer point has a parameter list; the shipped overload-wide site (no signature of its own) still
        // owns it.
        var decision = gate.Check(NewResolvedPoint(parameterTypeNames: ParameterTypeNames));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.False);
            Assert.That(decision.OwnerKind, Is.EqualTo("NR"));
            Assert.That(decision.OwnerId, Is.EqualTo("ShippedFactory"));
        });
    }

    [Test]
    public void Gate_OverloadWideShippedOff_Allowed()
    {
        var gate = NewGate(ReadOverloadWideBuildTime(defaultOff: true), new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint(parameterTypeNames: ParameterTypeNames));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.True);
            Assert.That(decision.OwnerKind, Is.Null);
        });
    }

    [Test]
    public void Gate_ExplicitShippedOtherOverload_DoesNotOwn()
    {
        // A shipped site with an EXPLICIT signature only owns that exact overload: Foo(int) does not own Foo(string).
        var table = Build(new Row
        {
            Assembly = AssemblyName,
            Type = TypeName,
            Method = MethodName,
            Signature = new[] { "_", "System.Int32" },
            TracerFactory = "ShippedFactory",
            ArgumentSignature = "System.Int32",
        });
        var ok = InstrumentationDefinitionsTable.TryRead(table, out _, out var buildTime, out _, out var failureReason);
        Assert.That(ok, Is.True, failureReason);
        var gate = NewGate(buildTime, new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint(parameterTypeNames: ParameterTypeNames));

        Assert.That(decision.Allowed, Is.True);
    }

    [Test]
    public void Gate_EmptySignatureShippedSite_TreatedAsOverloadWide_OwnsEveryArity()
    {
        // No bit on DistroInstrumentationSite distinguishes a genuinely explicit zero-parameter shipped site from an
        // overload-wide one -- both print ArgumentSignature "". The gate's conservative rule treats every
        // empty-signature shipped site as overload-wide, so it owns a customer point of ANY arity for that method,
        // including a zero-parameter one.
        var gate = NewGate(ReadOverloadWideBuildTime(defaultOff: false), new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint(parameterTypeNames: Array.Empty<string>()));

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.False);
            Assert.That(decision.OwnerKind, Is.EqualTo("NR"));
        });
    }

    // SourcedXmlPoint.DistinguishByTracerFactory: two shipped points with different tracer factories, at least one
    // default-off, for the same assembly/type/method/parameters are kept as separate sites sharing the same exact
    // key. Build() stable-sorts by assembly only, so row order here is preserved for same-assembly rows.
    private static DistroInstrumentationSites ReadDuplicateExactBuildTime(bool firstOn, bool secondOn)
    {
        var table = Build(
            new Row
            {
                Assembly = AssemblyName,
                Type = TypeName,
                Method = MethodName,
                Signature = new[] { "_", "System.String" },
                TracerFactory = "FirstFactory",
                ArgumentSignature = "System.String",
                DefaultOff = !firstOn,
            },
            new Row
            {
                Assembly = AssemblyName,
                Type = TypeName,
                Method = MethodName,
                Signature = new[] { "_", "System.String" },
                TracerFactory = "SecondFactory",
                ArgumentSignature = "System.String",
                DefaultOff = !secondOn,
            });
        var ok = InstrumentationDefinitionsTable.TryRead(table, out _, out var sites, out _, out var failureReason);
        Assert.That(ok, Is.True, failureReason);
        return sites;
    }

    [Test]
    public void Gate_DuplicateExactShippedSites_FirstOffSecondOn_Owns()
    {
        var gate = NewGate(ReadDuplicateExactBuildTime(firstOn: false, secondOn: true), new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint());

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.False);
            Assert.That(decision.OwnerKind, Is.EqualTo("NR"));
            Assert.That(decision.OwnerId, Is.EqualTo("SecondFactory"));
        });
    }

    [Test]
    public void Gate_DuplicateExactShippedSites_FirstOnSecondOff_Owns()
    {
        var gate = NewGate(ReadDuplicateExactBuildTime(firstOn: true, secondOn: false), new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint());

        Assert.Multiple(() =>
        {
            Assert.That(decision.Allowed, Is.False);
            Assert.That(decision.OwnerKind, Is.EqualTo("NR"));
            Assert.That(decision.OwnerId, Is.EqualTo("FirstFactory"));
        });
    }

    [Test]
    public void Gate_DuplicateExactShippedSites_BothOff_Allowed()
    {
        var gate = NewGate(ReadDuplicateExactBuildTime(firstOn: false, secondOn: false), new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint());

        Assert.That(decision.Allowed, Is.True);
    }

    [Test]
    public void Ctor_NullDirectory_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new DistroXmlPrecedenceGate(ReadBuildTime(false), null, new FakeOtelOwnership()));
    }

    [Test]
    public void Ctor_NullOtelOwnership_Throws()
    {
        var buildTime = ReadBuildTime(false);
        Assert.Throws<ArgumentNullException>(() => new DistroXmlPrecedenceGate(buildTime, new DistroSiteDirectory(buildTime, new DistroRuntimeSites()), null));
    }

    [Test]
    public void Ctor_NullBuildTime_NoShippedOwnership()
    {
        var directory = new DistroSiteDirectory(null, new DistroRuntimeSites());
        var gate = new DistroXmlPrecedenceGate(null, directory, new FakeOtelOwnership());

        var decision = gate.Check(NewResolvedPoint());

        Assert.That(decision.Allowed, Is.True);
    }

    [Test]
    public void Check_NullResolvedPoint_Throws()
    {
        var buildTime = ReadBuildTime(false);
        var gate = NewGate(buildTime, new FakeOtelOwnership());

        Assert.Throws<ArgumentNullException>(() => gate.Check(null));
    }
}
