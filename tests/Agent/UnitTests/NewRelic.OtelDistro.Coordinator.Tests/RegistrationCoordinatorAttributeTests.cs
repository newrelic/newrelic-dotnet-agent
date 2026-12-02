// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace NewRelic.OtelDistro.Coordinator.Tests;

[TestFixture]
public class RegistrationCoordinatorAttributeTests
{
    private const string Identity = "asm|1.0.0.0|null";

    private class ThrowingNative : INativeRegistrar
    {
        public int Register(string id, CoordinatorDefinition[] definitions, uint enabledCategories) =>
            throw new InvalidOperationException("batch methods must never call native");
    }

    private static CoordinatorAttributeMethod M(string name, params string[] parameters) =>
        new CoordinatorAttributeMethod("asm|Acme.Type|" + name + "|" + string.Join(",", parameters), parameters.Length, "Acme.Type", name, parameters);

    private static RegistrationCoordinator Create() => new RegistrationCoordinator(new ThrowingNative(), 7);

    private static string[] Names(CoordinatorAttributeBatch batch) => batch.Methods.Select(m => m.MethodName).ToArray();

    [Test]
    public void Assign_FirstCall_NewBatch1()
    {
        var result = Create().AssignAttributeBatch(Identity, new[] { M("A"), M("B", "System.String") });

        Assert.That(result.Batches, Has.Length.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(result.Batches[0].Batch, Is.EqualTo(1));
            Assert.That(result.Batches[0].IsNew, Is.True);
            Assert.That(Names(result.Batches[0]), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(result.Batches[0].Methods[1].Arity, Is.EqualTo(1));
            Assert.That(result.Batches[0].Methods[1].TypeName, Is.EqualTo("Acme.Type"));
            Assert.That(result.Batches[0].Methods[1].ParameterTypeNames, Is.EqualTo(new[] { "System.String" }));
        });
    }

    [Test]
    public void Assign_SameKeysAgain_SameBatchNotNew()
    {
        var sut = Create();
        sut.AssignAttributeBatch(Identity, new[] { M("A"), M("B") });

        var result = sut.AssignAttributeBatch(Identity, new[] { M("B"), M("A") });

        Assert.That(result.Batches, Has.Length.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(result.Batches[0].Batch, Is.EqualTo(1));
            Assert.That(result.Batches[0].IsNew, Is.False);
            Assert.That(Names(result.Batches[0]), Is.EqualTo(new[] { "A", "B" }));
        });
    }

    [Test]
    public void Assign_OverlapAndNew_ExistingKeepBatch_NewGoToBatch2()
    {
        var sut = Create();
        sut.AssignAttributeBatch(Identity, new[] { M("A"), M("B") });

        var result = sut.AssignAttributeBatch(Identity, new[] { M("B"), M("C"), M("D") });

        Assert.That(result.Batches, Has.Length.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(result.Batches.Select(b => b.Batch), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(result.Batches.Select(b => b.IsNew), Is.EqualTo(new[] { false, true }));
            Assert.That(Names(result.Batches[0]), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(Names(result.Batches[1]), Is.EqualTo(new[] { "C", "D" }));
        });
    }

    [Test]
    public void Assign_OnlyExistingKeysFromTwoBatches_ReturnsBothNotNew()
    {
        var sut = Create();
        sut.AssignAttributeBatch(Identity, new[] { M("A") });
        sut.AssignAttributeBatch(Identity, new[] { M("B") });

        var result = sut.AssignAttributeBatch(Identity, new[] { M("B"), M("A") });

        Assert.That(result.Batches.Select(b => (b.Batch, b.IsNew)), Is.EqualTo(new[] { (1, false), (2, false) }));
    }

    [Test]
    public void Assign_DuplicateKeysInOneCall_CountOnce()
    {
        var result = Create().AssignAttributeBatch(Identity, new[] { M("A"), M("A"), M("B") });

        Assert.That(Names(result.Batches.Single()), Is.EqualTo(new[] { "A", "B" }));
    }

    [Test]
    public void Assign_NullAndKeylessEntries_AreSkipped()
    {
        var result = Create().AssignAttributeBatch(Identity, new[] { null, new CoordinatorAttributeMethod(null, 0, "T", "m", new string[0]), M("A") });

        Assert.That(Names(result.Batches.Single()), Is.EqualTo(new[] { "A" }));
    }

    [Test]
    public void Assign_DifferentIdentities_Independent()
    {
        var sut = Create();

        var first = sut.AssignAttributeBatch("one", new[] { M("A") });
        var second = sut.AssignAttributeBatch("two", new[] { M("A") });

        Assert.Multiple(() =>
        {
            Assert.That(first.Batches.Single().Batch, Is.EqualTo(1));
            Assert.That(second.Batches.Single().Batch, Is.EqualTo(1));
            Assert.That(second.Batches.Single().IsNew, Is.True);
        });
    }

    [Test]
    public void Get_UnknownBatch_Null()
    {
        var sut = Create();
        sut.AssignAttributeBatch(Identity, new[] { M("A") });

        Assert.Multiple(() =>
        {
            Assert.That(sut.GetAttributeBatch(Identity, 2), Is.Null);
            Assert.That(sut.GetAttributeBatch(Identity, 0), Is.Null);
            Assert.That(sut.GetAttributeBatch(Identity, -1), Is.Null);
            Assert.That(sut.GetAttributeBatch("other", 1), Is.Null);
            Assert.That(sut.GetAttributeBatch(null, 1), Is.Null);
        });
    }

    [Test]
    public void Get_ReturnsFullMethodList()
    {
        var sut = Create();
        sut.AssignAttributeBatch(Identity, new[] { M("A"), M("B"), M("C") });

        var methods = sut.GetAttributeBatch(Identity, 1);

        Assert.That(methods.Select(m => m.MethodName), Is.EqualTo(new[] { "A", "B", "C" }));
    }

    [Test]
    public void Assign_Concurrent_NoKeyInTwoBatches()
    {
        var sut = Create();
        var all = Enumerable.Range(0, 50).Select(i => M("M" + i)).ToArray();

        var tasks = Enumerable.Range(0, 8)
            .Select(t => Task.Run(() => sut.AssignAttributeBatch(Identity, all.Skip(t * 4).Concat(all.Take(t * 4)).ToArray())))
            .ToArray();
        Task.WaitAll(tasks);

        var keys = Enumerable.Range(1, 64)
            .Select(n => sut.GetAttributeBatch(Identity, n))
            .Where(methods => methods != null)
            .SelectMany(methods => methods.Select(m => m.MethodKey))
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(keys, Has.Length.EqualTo(all.Length));
            Assert.That(keys.Distinct().Count(), Is.EqualTo(all.Length));
            foreach (var task in tasks)
            {
                Assert.That(task.Result.Batches.SelectMany(b => b.Methods).Select(m => m.MethodKey).Distinct().Count(), Is.EqualTo(all.Length));
            }
        });
    }

    [Test]
    public void Assign_NullOrEmpty_ReturnsEmpty()
    {
        var sut = Create();

        Assert.Multiple(() =>
        {
            Assert.That(sut.AssignAttributeBatch(Identity, null).Batches, Is.Empty);
            Assert.That(sut.AssignAttributeBatch(Identity, new CoordinatorAttributeMethod[0]).Batches, Is.Empty);
            Assert.That(sut.AssignAttributeBatch(null, new[] { M("A") }).Batches, Is.Empty);
            Assert.That(sut.AssignAttributeBatch("", new[] { M("A") }).Batches, Is.Empty);
            Assert.That(sut.AssignAttributeBatch(Identity, new CoordinatorAttributeMethod[] { null }).Batches, Is.Empty);
            Assert.That(sut.GetAttributeBatch(Identity, 1), Is.Null);
        });
    }

    [Test]
    public void Types_AreSerializable()
    {
        Assert.Multiple(() =>
        {
            Assert.That(typeof(CoordinatorAttributeMethod).IsDefined(typeof(SerializableAttribute), false), Is.True);
            Assert.That(typeof(CoordinatorAttributeBatch).IsDefined(typeof(SerializableAttribute), false), Is.True);
            Assert.That(typeof(CoordinatorAttributeBatches).IsDefined(typeof(SerializableAttribute), false), Is.True);
        });
    }

    [Test]
    public void Method_NullParameterNames_BecomeEmpty()
    {
        Assert.That(new CoordinatorAttributeMethod("k", 0, "T", "m", null).ParameterTypeNames, Is.Empty);
    }

    [Test]
    public void Batch_NullMethods_BecomeEmpty()
    {
        var batch = new CoordinatorAttributeBatch(2, null, true);

        Assert.Multiple(() =>
        {
            Assert.That(batch.Batch, Is.EqualTo(2));
            Assert.That(batch.IsNew, Is.True);
            Assert.That(batch.Methods, Is.Empty);
            Assert.That(new CoordinatorAttributeBatches(null).Batches, Is.Empty);
        });
    }

#if NETFRAMEWORK
    /// <summary>Runs in a second AppDomain and calls the coordinator proxy handed to it, as a second app in the process would.</summary>
    private sealed class SecondDomainCaller : MarshalByRefObject
    {
        public CoordinatorAttributeBatches Assign(RegistrationCoordinator coordinator, string identity, CoordinatorAttributeMethod[] methods) =>
            coordinator.AssignAttributeBatch(identity, methods);

        public string DomainName() => AppDomain.CurrentDomain.FriendlyName;
    }

    [Test]
    public void AssignAttributeBatch_FromSecondAppDomain_SeesSameBatches()
    {
        var coordinatorDomain = AppDomain.CreateDomain("coordinator-domain", null, SetupFor());
        var callerDomain = AppDomain.CreateDomain("caller-domain", null, SetupFor());
        try
        {
            // The coordinator lives in its own domain; this domain and a third both reach it through remoting.
            var coordinator = (RegistrationCoordinator)coordinatorDomain.CreateInstanceFromAndUnwrap(
                typeof(RegistrationCoordinator).Assembly.Location, typeof(RegistrationCoordinator).FullName);
            var caller = (SecondDomainCaller)callerDomain.CreateInstanceFromAndUnwrap(
                typeof(SecondDomainCaller).Assembly.Location, typeof(SecondDomainCaller).FullName);
            Assert.That(caller.DomainName(), Is.EqualTo("caller-domain"));

            var fromHere = coordinator.AssignAttributeBatch(Identity, new[] { M("A"), M("B") });
            var fromOther = caller.Assign(coordinator, Identity, new[] { M("B"), M("C") });
            var again = coordinator.AssignAttributeBatch(Identity, new[] { M("C"), M("A") });

            Assert.Multiple(() =>
            {
                Assert.That(fromHere.Batches.Select(b => (b.Batch, b.IsNew)), Is.EqualTo(new[] { (1, true) }));
                Assert.That(fromOther.Batches.Select(b => (b.Batch, b.IsNew)), Is.EqualTo(new[] { (1, false), (2, true) }));
                Assert.That(Names(fromOther.Batches[0]), Is.EqualTo(new[] { "A", "B" }));
                Assert.That(Names(fromOther.Batches[1]), Is.EqualTo(new[] { "C" }));
                Assert.That(again.Batches.Select(b => (b.Batch, b.IsNew)), Is.EqualTo(new[] { (1, false), (2, false) }));
                Assert.That(coordinator.GetAttributeBatch(Identity, 2).Select(m => m.MethodName), Is.EqualTo(new[] { "C" }));
            });
        }
        finally
        {
            AppDomain.Unload(callerDomain);
            AppDomain.Unload(coordinatorDomain);
        }
    }

    private static AppDomainSetup SetupFor() => new AppDomainSetup { ApplicationBase = AppDomain.CurrentDomain.BaseDirectory };
#endif
}
