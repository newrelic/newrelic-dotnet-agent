// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroApiBinderTests
{
    private IReadOnlyList<DistroApiBinding> _bindings;

    [SetUp]
    public void SetUp()
    {
        _bindings = DistroApiBinder.Bind(typeof(FakeApi), typeof(FakeCore));
    }

    [Test]
    public void Bind_SameSignature_Bound()
    {
        var binding = Single(nameof(FakeApi.Matching));
        Assert.That(binding.Twin, Is.SameAs(typeof(FakeCore).GetMethod(nameof(FakeCore.Matching))));
    }

    [Test]
    public void Bind_ReturnValueAndParameters_Bound()
    {
        Assert.That(Single(nameof(FakeApi.WithReturn)).Twin, Is.Not.Null);
    }

    [Test]
    public void Bind_ParamTypeDiffers_LeftAsStub()
    {
        Assert.That(Single(nameof(FakeApi.ParamDiffers)).Twin, Is.Null);
    }

    [Test]
    public void Bind_ReturnTypeDiffers_LeftAsStub()
    {
        Assert.That(Single(nameof(FakeApi.ReturnDiffers)).Twin, Is.Null);
    }

    [Test]
    public void Bind_ParamCountDiffers_LeftAsStub()
    {
        Assert.That(Single(nameof(FakeApi.CountDiffers)).Twin, Is.Null);
    }

    [Test]
    public void Bind_TwinGeneric_LeftAsStub()
    {
        Assert.That(Single(nameof(FakeApi.TwinGeneric)).Twin, Is.Null);
    }

    [Test]
    public void Bind_TwinInstance_LeftAsStub()
    {
        Assert.That(Single(nameof(FakeApi.TwinInstance)).Twin, Is.Null);
    }

    [Test]
    public void Bind_TwinPrivate_LeftAsStub()
    {
        Assert.That(Single(nameof(FakeApi.TwinPrivate)).Twin, Is.Null);
    }

    [Test]
    public void Bind_NoTwin_ReportsLeftAsStub()
    {
        // Review Focus 5: an API method the agent does not know is listed, with no twin, not dropped.
        Assert.That(Single(nameof(FakeApi.NoTwin)).Twin, Is.Null);
    }

    [Test]
    public void Bind_ExcludesGetAgentAndTypeInitializer()
    {
        var names = _bindings.Select(b => b.Stub.Name).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(names, Does.Not.Contain(DistroApiBinder.GetAgentName));
            Assert.That(names, Does.Not.Contain(".cctor"));
        });
    }

    [Test]
    public void Bind_IncludesPrivateInitializePublicAgent()
    {
        var binding = Single(DistroApiBinder.InitializePublicAgentName);
        Assert.Multiple(() =>
        {
            Assert.That(binding.Stub.IsPrivate, Is.True);
            Assert.That(binding.Twin, Is.Not.Null);
        });
    }

    [Test]
    public void Bind_ExcludesOtherPrivateStatics()
    {
        Assert.That(_bindings.Select(b => b.Stub.Name), Does.Not.Contain("PrivateHelper"));
    }

    [Test]
    public void Bind_ExcludesInstanceMethods()
    {
        Assert.That(_bindings.Select(b => b.Stub.Name), Does.Not.Contain(nameof(FakeApi.InstanceMethod)));
    }

    [Test]
    public void Bind_Overloads_BindIndependently()
    {
        var overloads = _bindings.Where(b => b.Stub.Name == nameof(FakeApi.Overloaded)).ToList();
        var byParam = overloads.ToDictionary(b => b.Stub.GetParameters()[1].ParameterType, b => b.Twin);
        Assert.Multiple(() =>
        {
            Assert.That(overloads, Has.Count.EqualTo(2));
            Assert.That(byParam[typeof(string)], Is.Not.Null);
            Assert.That(byParam[typeof(int)], Is.Null);
        });
    }

    [Test]
    public void Bind_TwinOnlyMethodsIgnored()
    {
        Assert.That(_bindings.Select(b => b.Stub.Name), Does.Not.Contain(nameof(FakeCore.CoreOnly)));
    }

    [Test]
    public void Bind_OrderedByNameThenSignature()
    {
        var names = _bindings.Select(b => b.Stub.Name).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(names, Is.Ordered.Using((IComparer<string>)StringComparer.Ordinal));

            // Overloads: "Void(System.String,System.Int32)" sorts before "Void(System.String,System.String)".
            var overloads = _bindings.Where(b => b.Stub.Name == nameof(FakeApi.Overloaded)).ToList();
            Assert.That(overloads[0].Stub.GetParameters()[1].ParameterType, Is.EqualTo(typeof(int)));
        });
    }

    [Test]
    public void Bind_RealApiAgainstEmptyType_EveryStubLeftAsStub()
    {
        var bindings = DistroApiBinder.Bind(typeof(global::NewRelic.Api.Agent.NewRelic), typeof(FakeEmpty));
        Assert.Multiple(() =>
        {
            Assert.That(bindings, Is.Not.Empty);
            Assert.That(bindings.All(b => b.Twin == null), Is.True);
        });
    }

    [Test]
    public void Binding_Ctor_SetsStubAndTwin()
    {
        var stub = typeof(FakeApi).GetMethod(nameof(FakeApi.Matching));
        var twin = typeof(FakeCore).GetMethod(nameof(FakeCore.Matching));
        var binding = new DistroApiBinding(stub, twin);
        Assert.Multiple(() =>
        {
            Assert.That(binding.Stub, Is.SameAs(stub));
            Assert.That(binding.Twin, Is.SameAs(twin));
        });
    }

    private DistroApiBinding Single(string name) => _bindings.Single(b => b.Stub.Name == name);

    // Stand-in for NewRelic.Api.Agent.NewRelic: one method per binding rule case.
    public class FakeApi
    {
        private static readonly object Field = new object(); // gives the type a .cctor

        public static object GetAgent() => Field;

        private static void InitializePublicAgent(object publicAgent)
        {
        }

        private static void PrivateHelper()
        {
        }

        public void InstanceMethod()
        {
        }

        public static void Matching(string name, double value)
        {
        }

        public static string WithReturn(Exception exception) => null;

        public static void ParamDiffers(string name)
        {
        }

        public static void ReturnDiffers(string name)
        {
        }

        public static void CountDiffers(string name)
        {
        }

        public static void TwinGeneric(string name)
        {
        }

        public static void TwinInstance(string name)
        {
        }

        public static void TwinPrivate(string name)
        {
        }

        public static void NoTwin(string name)
        {
        }

        public static void Overloaded(string key, string value)
        {
        }

        public static void Overloaded(string key, int value)
        {
        }
    }

    // Stand-in for Core AgentApi.
    public class FakeCore
    {
        public static void InitializePublicAgent(object publicAgent)
        {
        }

        public static void Matching(string name, double value)
        {
        }

        public static string WithReturn(Exception exception) => null;

        public static void ParamDiffers(object name)
        {
        }

        public static int ReturnDiffers(string name) => 0;

        public static void CountDiffers(string name, int extra)
        {
        }

        public static void TwinGeneric<T>(string name)
        {
        }

        public void TwinInstance(string name)
        {
        }

        private static void TwinPrivate(string name)
        {
        }

        public static void Overloaded(string key, string value)
        {
        }

        public static void CoreOnly()
        {
        }
    }

    public static class FakeEmpty
    {
    }
}
