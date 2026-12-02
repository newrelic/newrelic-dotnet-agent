// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroLocalAttributeBatchesTests
{
    private const string Identity = "asm|1.0.0.0|null";

    private static DistroAttributeBatchMethod M(string name, params string[] parameters) =>
        new DistroAttributeBatchMethod("asm|Acme.Type|" + name + "|" + string.Join(",", parameters), parameters.Length, "Acme.Type", name, parameters);

    private static string[] Keys(DistroAttributeBatch batch) => batch.Methods.Select(m => m.MethodKey).ToArray();

    [Test]
    public void Assign_FirstCall_NewBatch1()
    {
        var sut = new DistroLocalAttributeBatches();

        var result = sut.Assign(Identity, new[] { M("A"), M("B", "System.String") });

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(result[0].Batch, Is.EqualTo(1));
            Assert.That(result[0].IsNew, Is.True);
            Assert.That(result[0].Methods.Select(m => m.MethodName), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(result[0].Methods[1].Arity, Is.EqualTo(1));
            Assert.That(result[0].Methods[1].TypeName, Is.EqualTo("Acme.Type"));
            Assert.That(result[0].Methods[1].ParameterTypeNames, Is.EqualTo(new[] { "System.String" }));
        });
    }

    [Test]
    public void Assign_SameKeysAgain_SameBatchNotNew()
    {
        var sut = new DistroLocalAttributeBatches();
        sut.Assign(Identity, new[] { M("A"), M("B") });

        var result = sut.Assign(Identity, new[] { M("B"), M("A") });

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(result[0].Batch, Is.EqualTo(1));
            Assert.That(result[0].IsNew, Is.False);
            Assert.That(result[0].Methods.Select(m => m.MethodName), Is.EqualTo(new[] { "A", "B" }));
        });
    }

    [Test]
    public void Assign_OverlapAndNew_ExistingKeepBatch_NewGoToBatch2()
    {
        var sut = new DistroLocalAttributeBatches();
        sut.Assign(Identity, new[] { M("A"), M("B") });

        var result = sut.Assign(Identity, new[] { M("B"), M("C"), M("D") });

        Assert.That(result, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(result.Select(b => b.Batch), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(result.Select(b => b.IsNew), Is.EqualTo(new[] { false, true }));
            Assert.That(Keys(result[0]), Is.EqualTo(new[] { "asm|Acme.Type|A|", "asm|Acme.Type|B|" }));
            Assert.That(result[1].Methods.Select(m => m.MethodName), Is.EqualTo(new[] { "C", "D" }));
        });
    }

    [Test]
    public void Assign_OnlyExistingKeysFromTwoBatches_ReturnsBothNotNew()
    {
        var sut = new DistroLocalAttributeBatches();
        sut.Assign(Identity, new[] { M("A") });
        sut.Assign(Identity, new[] { M("B") });

        var result = sut.Assign(Identity, new[] { M("B"), M("A") });

        Assert.That(result.Select(b => (b.Batch, b.IsNew)), Is.EqualTo(new[] { (1, false), (2, false) }));
    }

    [Test]
    public void Assign_DuplicateKeysInOneCall_CountOnce()
    {
        var sut = new DistroLocalAttributeBatches();

        var result = sut.Assign(Identity, new[] { M("A"), M("A"), M("B") });

        Assert.That(result.Single().Methods.Select(m => m.MethodName), Is.EqualTo(new[] { "A", "B" }));
    }

    [Test]
    public void Assign_NullAndKeylessEntries_AreSkipped()
    {
        var sut = new DistroLocalAttributeBatches();

        var result = sut.Assign(Identity, new[] { null, new DistroAttributeBatchMethod(null, 0, "T", "m", new string[0]), M("A") });

        Assert.That(result.Single().Methods.Select(m => m.MethodName), Is.EqualTo(new[] { "A" }));
    }

    [Test]
    public void Assign_DifferentIdentities_Independent()
    {
        var sut = new DistroLocalAttributeBatches();

        var first = sut.Assign("one", new[] { M("A") });
        var second = sut.Assign("two", new[] { M("A") });

        Assert.Multiple(() =>
        {
            Assert.That(first.Single().Batch, Is.EqualTo(1));
            Assert.That(second.Single().Batch, Is.EqualTo(1));
            Assert.That(second.Single().IsNew, Is.True);
        });
    }

    [Test]
    public void Get_UnknownBatch_Null()
    {
        var sut = new DistroLocalAttributeBatches();
        sut.Assign(Identity, new[] { M("A") });

        Assert.Multiple(() =>
        {
            Assert.That(sut.Get(Identity, 2), Is.Null);
            Assert.That(sut.Get(Identity, 0), Is.Null);
            Assert.That(sut.Get(Identity, -1), Is.Null);
            Assert.That(sut.Get("other", 1), Is.Null);
            Assert.That(sut.Get(null, 1), Is.Null);
        });
    }

    [Test]
    public void Get_ReturnsFullMethodList()
    {
        var sut = new DistroLocalAttributeBatches();
        sut.Assign(Identity, new[] { M("A"), M("B"), M("C") });

        var batch = sut.Get(Identity, 1);

        Assert.Multiple(() =>
        {
            Assert.That(batch.Batch, Is.EqualTo(1));
            Assert.That(batch.IsNew, Is.False);
            Assert.That(batch.Methods.Select(m => m.MethodName), Is.EqualTo(new[] { "A", "B", "C" }));
        });
    }

    [Test]
    public void Assign_Concurrent_NoKeyInTwoBatches()
    {
        var sut = new DistroLocalAttributeBatches();
        var all = Enumerable.Range(0, 50).Select(i => M("M" + i)).ToArray();

        var tasks = Enumerable.Range(0, 8)
            .Select(t => Task.Run(() => sut.Assign(Identity, all.Skip(t * 4).Concat(all.Take(t * 4)).ToArray())))
            .ToArray();
        Task.WaitAll(tasks);

        var batches = new Dictionary<int, DistroAttributeBatch>();
        for (var batchNumber = 1; sut.Get(Identity, batchNumber) is { } batch; batchNumber++)
        {
            batches[batchNumber] = batch;
        }

        var keys = batches.Values.SelectMany(Keys).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(keys, Has.Length.EqualTo(all.Length));
            Assert.That(keys.Distinct().Count(), Is.EqualTo(all.Length));
            Assert.That(tasks.Sum(t => t.Result.Count(b => b.IsNew)), Is.EqualTo(batches.Count));
            foreach (var task in tasks)
            {
                Assert.That(task.Result.SelectMany(Keys).Distinct().Count(), Is.EqualTo(all.Length));
            }
        });
    }

    [Test]
    public void Assign_NullOrEmpty_ReturnsEmpty()
    {
        var sut = new DistroLocalAttributeBatches();

        Assert.Multiple(() =>
        {
            Assert.That(sut.Assign(Identity, null), Is.Empty);
            Assert.That(sut.Assign(Identity, new DistroAttributeBatchMethod[0]), Is.Empty);
            Assert.That(sut.Assign(null, new[] { M("A") }), Is.Empty);
            Assert.That(sut.Assign("", new[] { M("A") }), Is.Empty);
            Assert.That(sut.Assign(Identity, new DistroAttributeBatchMethod[] { null }), Is.Empty);
        });
        Assert.That(sut.Get(Identity, 1), Is.Null);
    }

    [Test]
    public void BatchMethod_NullParameterNames_BecomeEmpty()
    {
        var method = new DistroAttributeBatchMethod("k", 0, "T", "m", null);

        Assert.That(method.ParameterTypeNames, Is.Empty);
    }

    [Test]
    public void Batch_NullMethods_BecomeEmpty()
    {
        var batch = new DistroAttributeBatch(3, null, true);

        Assert.Multiple(() =>
        {
            Assert.That(batch.Batch, Is.EqualTo(3));
            Assert.That(batch.IsNew, Is.True);
            Assert.That(batch.Methods, Is.Empty);
        });
    }
}
