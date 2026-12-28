// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Reflection.Emit;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Logging;
using NUnit.Framework;
using Telerik.JustMock;

namespace Agent.Extensions.Tests.Helpers.IbmMq;

#pragma warning disable 414
public class FakeBase
{
    protected string name;
    private int count;

    public FakeBase(string name, int count)
    {
        this.name = name;
        this.count = count;
    }

    public string Label => "label";
    public string Throws => throw new InvalidOperationException();
}
#pragma warning restore 414

public class FakeDerived : FakeBase
{
    public FakeDerived(string name, int count) : base(name, count) { }
}

public class FakeOther
{
}

[TestFixture]
public class IbmMqMemberAccessorTests
{
    private static readonly string FakeBaseName = typeof(FakeBase).FullName;

    private int _debugCount;

    [SetUp]
    public void SetUp()
    {
        _debugCount = 0;
        var logger = Mock.Create<ILogger>();
        Mock.Arrange(() => logger.Debug(Arg.IsAny<string>(), Arg.IsAny<object[]>())).DoInstead(() => _debugCount++);
        Log.Initialize(logger);
    }

    [TearDown]
    public void TearDown()
    {
        // Log is a process-wide static facade; do not leak the mock into other fixtures.
        Log.Initialize(new NoOpLogger());
    }

    [Test]
    public void TryGet_ReadsAProtectedFieldDeclaredOnABaseType()
    {
        var accessor = new IbmMqMemberAccessor<string>(FakeBaseName, "name", IbmMqMemberKind.Field);

        var found = accessor.TryGet(new FakeDerived("QM1", 3), out var value);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(value, Is.EqualTo("QM1"));
        });
    }

    [Test]
    public void TryGet_ReadsAPrivateFieldOnTheDeclaringType()
    {
        var accessor = new IbmMqMemberAccessor<int>(FakeBaseName, "count", IbmMqMemberKind.Field);

        var found = accessor.TryGet(new FakeBase("QM1", 7), out var value);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(value, Is.EqualTo(7));
        });
    }

    [Test]
    public void TryGet_ReadsAProperty()
    {
        var accessor = new IbmMqMemberAccessor<string>(FakeBaseName, "Label", IbmMqMemberKind.Property);

        var found = accessor.TryGet(new FakeDerived("QM1", 3), out var value);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(value, Is.EqualTo("label"));
        });
    }

    [Test]
    public void TryGet_ReturnsFalse_ForNull()
    {
        var accessor = new IbmMqMemberAccessor<string>(FakeBaseName, "name", IbmMqMemberKind.Field);

        var found = accessor.TryGet(null, out var value);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.False);
            Assert.That(value, Is.Null);
        });
    }

    [Test]
    public void TryGet_ReturnsFalse_WhenTheDeclaringTypeIsNotInTheHierarchy()
    {
        var accessor = new IbmMqMemberAccessor<string>(FakeBaseName, "name", IbmMqMemberKind.Field);

        var found = accessor.TryGet(new FakeOther(), out var value);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.False);
            Assert.That(value, Is.Null);
        });
    }

    [Test]
    public void TryGet_ReturnsFalse_WhenTheMemberIsMissing()
    {
        var accessor = new IbmMqMemberAccessor<string>(FakeBaseName, "nope", IbmMqMemberKind.Field);

        var found = accessor.TryGet(new FakeDerived("QM1", 3), out var value);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.False);
            Assert.That(value, Is.Null);
        });
    }

    [Test]
    public void TryGet_ReturnsFalse_WhenTheGetterThrows()
    {
        var accessor = new IbmMqMemberAccessor<string>(FakeBaseName, "Throws", IbmMqMemberKind.Property);

        var found = accessor.TryGet(new FakeBase("QM1", 3), out var value);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.False);
            Assert.That(value, Is.Null);
            Assert.That(_debugCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void TryGet_LogsAMissingMemberOncePerRuntimeType()
    {
        var accessor = new IbmMqMemberAccessor<string>(FakeBaseName, "name", IbmMqMemberKind.Field);

        accessor.TryGet(new FakeOther(), out _);
        accessor.TryGet(new FakeOther(), out _);

        Assert.That(_debugCount, Is.EqualTo(1));
    }

    [Test]
    public void TryGet_BuildsOneDelegatePerRuntimeType()
    {
        var typeA = CreateManagedObjectType("DynamicA");
        var typeB = CreateManagedObjectType("DynamicB");
        var instanceA = CreateManagedObject(typeA, "a");
        var instanceB = CreateManagedObject(typeB, "b");
        var accessor = new IbmMqMemberAccessor<string>("IBM.WMQ.MQManagedObject", "name", IbmMqMemberKind.Field);

        var foundA = accessor.TryGet(instanceA, out var valueA);
        var foundB = accessor.TryGet(instanceB, out var valueB);
        var foundAgain = accessor.TryGet(instanceA, out var valueAgain);

        Assert.Multiple(() =>
        {
            Assert.That(typeA.FullName, Is.EqualTo(typeB.FullName));
            Assert.That(typeA, Is.Not.EqualTo(typeB));
            Assert.That(foundA, Is.True);
            Assert.That(valueA, Is.EqualTo("a"));
            Assert.That(foundB, Is.True);
            Assert.That(valueB, Is.EqualTo("b"));
            Assert.That(foundAgain, Is.True);
            Assert.That(valueAgain, Is.EqualTo("a"));
            Assert.That(_debugCount, Is.EqualTo(0));
        });
    }

    private static Type CreateManagedObjectType(string assemblyName)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(assemblyName), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule(assemblyName);
        var type = module.DefineType("IBM.WMQ.MQManagedObject", TypeAttributes.Public | TypeAttributes.Class);
        type.DefineField("name", typeof(string), FieldAttributes.Family);
        return type.CreateType();
    }

    private static object CreateManagedObject(Type type, string name)
    {
        var instance = Activator.CreateInstance(type);
        type.GetField("name", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(instance, name);
        return instance;
    }
}
