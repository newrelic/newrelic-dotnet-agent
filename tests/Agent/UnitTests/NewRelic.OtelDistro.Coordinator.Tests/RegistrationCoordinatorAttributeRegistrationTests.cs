// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace NewRelic.OtelDistro.Coordinator.Tests;

/// <summary>
/// <see cref="RegistrationCoordinator.RegisterAttributeDefinitions"/>: the attribute-only entry that holds no lock across
/// the native call (global constraint: native blocks on ReJIT; this runs on AssemblyLoad and JIT-time resolve threads).
/// </summary>
[TestFixture]
public class RegistrationCoordinatorAttributeRegistrationTests
{
    private const int ProcessId = 7;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class FakeNative : INativeRegistrar
    {
        private readonly ConcurrentQueue<(string Id, CoordinatorDefinition[] Definitions, uint Categories)> _calls = new ConcurrentQueue<(string, CoordinatorDefinition[], uint)>();

        public Func<string, CoordinatorDefinition[], int> Behavior { get; set; } = (id, definitions) => definitions.Length;

        public List<(string Id, CoordinatorDefinition[] Definitions, uint Categories)> Calls => _calls.ToList();

        public int Register(string id, CoordinatorDefinition[] definitions, uint enabledCategories)
        {
            _calls.Enqueue((id, definitions, enabledCategories));
            return Behavior(id, definitions);
        }
    }

    private static CoordinatorDefinition Def(string method, string companion = "NewRelic.OtelDistro.Attr._0123456789ABCDEF_1") =>
        new CoordinatorDefinition("asm", "Acme.Type", method, new[] { "_" }, 1, 2, 3, 1, 2, 3, companion, "NewRelic.OtelDistro.Attr.NrAttr_" + method, 0, 1);

    private static (RegistrationCoordinator Coordinator, FakeNative Native) Create()
    {
        var native = new FakeNative();
        return (new RegistrationCoordinator(native, ProcessId), native);
    }

    [Test]
    public void RegisterAttributeDefinitions_New_SendsOnce_ReturnsSent()
    {
        var (coordinator, native) = Create();

        var result = coordinator.RegisterAttributeDefinitions(new[] { Def("A"), Def("B") });

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(CoordinatorOutcome.Sent));
            Assert.That(result.Requested, Is.EqualTo(2));
            Assert.That(result.Sent, Is.EqualTo(2));
            Assert.That(result.NativeTaken, Is.EqualTo(2));
            Assert.That(result.Id, Is.EqualTo("NR-7-1"));
            Assert.That(result.Failure, Is.Null);
            Assert.That(native.Calls, Has.Count.EqualTo(1));
            Assert.That(native.Calls[0].Id, Is.EqualTo("NR-7-1"));
            Assert.That(native.Calls[0].Definitions.Select(d => d.TargetMethod), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(native.Calls[0].Categories, Is.EqualTo(uint.MaxValue));
        });
    }

    [Test]
    public void RegisterAttributeDefinitions_SameAgain_AllPresent_NoNativeCall()
    {
        var (coordinator, native) = Create();
        coordinator.RegisterAttributeDefinitions(new[] { Def("A") });

        var result = coordinator.RegisterAttributeDefinitions(new[] { Def("A") });

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(CoordinatorOutcome.AllPresent));
            Assert.That(result.Requested, Is.EqualTo(1));
            Assert.That(result.Id, Is.Null);
            Assert.That(native.Calls, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void RegisterAttributeDefinitions_DuplicateInsideBatch_SentOnce_OverlapSendsOnlyNew()
    {
        var (coordinator, native) = Create();

        coordinator.RegisterAttributeDefinitions(new[] { Def("A"), Def("A") });
        var overlap = coordinator.RegisterAttributeDefinitions(new[] { Def("A"), Def("B") });

        Assert.Multiple(() =>
        {
            Assert.That(native.Calls[0].Definitions.Select(d => d.TargetMethod), Is.EqualTo(new[] { "A" }));
            Assert.That(native.Calls[1].Definitions.Select(d => d.TargetMethod), Is.EqualTo(new[] { "B" }));
            Assert.That(overlap.Sent, Is.EqualTo(1));
            Assert.That(overlap.Id, Is.EqualTo("NR-7-2"));
        });
    }

    // Keys name the companion, so another companion's definition of the same method is a different key.
    [Test]
    public void RegisterAttributeDefinitions_SameMethodOtherCompanion_Sent()
    {
        var (coordinator, native) = Create();
        coordinator.RegisterAttributeDefinitions(new[] { Def("A") });

        var result = coordinator.RegisterAttributeDefinitions(new[] { Def("A", "NewRelic.OtelDistro.Attr._FEDCBA9876543210_1") });

        Assert.That(result.Outcome, Is.EqualTo(CoordinatorOutcome.Sent));
        Assert.That(native.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public void RegisterAttributeDefinitions_NativeTakesNone_FailedAndNotMarked()
    {
        var (coordinator, native) = Create();
        native.Behavior = (id, definitions) => 0;

        var failed = coordinator.RegisterAttributeDefinitions(new[] { Def("A") });
        native.Behavior = (id, definitions) => definitions.Length;
        var retried = coordinator.RegisterAttributeDefinitions(new[] { Def("A") });

        Assert.Multiple(() =>
        {
            Assert.That(failed.Outcome, Is.EqualTo(CoordinatorOutcome.Failed));
            Assert.That(failed.NativeTaken, Is.EqualTo(0));
            Assert.That(failed.Id, Is.EqualTo("NR-7-1"));
            Assert.That(failed.Failure, Is.EqualTo("OTel native took 0 of 1"));
            Assert.That(retried.Outcome, Is.EqualTo(CoordinatorOutcome.Sent));
            Assert.That(retried.Id, Is.EqualTo("NR-7-2"));
        });
    }

    [Test]
    public void RegisterAttributeDefinitions_NativeThrows_FailedWithIdTypeAndMessage()
    {
        var (coordinator, native) = Create();
        native.Behavior = (id, definitions) => throw new InvalidOperationException("boom");

        var result = coordinator.RegisterAttributeDefinitions(new[] { Def("A") });

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(CoordinatorOutcome.Failed));
            Assert.That(result.Requested, Is.EqualTo(1));
            Assert.That(result.Id, Is.EqualTo("NR-7-1"));
            Assert.That(result.Failure, Is.EqualTo("InvalidOperationException: boom"));
        });
    }

    [Test]
    public void RegisterAttributeDefinitions_NullEmptyOrNullElement_NoNativeCall()
    {
        var (coordinator, native) = Create();

        var nullResult = coordinator.RegisterAttributeDefinitions(null);
        var empty = coordinator.RegisterAttributeDefinitions(new CoordinatorDefinition[0]);
        var nullElement = coordinator.RegisterAttributeDefinitions(new[] { Def("A"), null });

        Assert.Multiple(() =>
        {
            Assert.That((nullResult.Outcome, nullResult.Requested, nullResult.Failure), Is.EqualTo((CoordinatorOutcome.Failed, 0, "no definitions")));
            Assert.That((empty.Outcome, empty.Requested), Is.EqualTo((CoordinatorOutcome.AllPresent, 0)));
            Assert.That((nullElement.Outcome, nullElement.Requested, nullElement.Failure), Is.EqualTo((CoordinatorOutcome.Failed, 2, "null definition")));
            Assert.That(native.Calls, Is.Empty);
        });
    }

    [Test]
    public void RegisterAttributeDefinitions_NullNative_ReturnsFailedInsteadOfThrowing()
    {
        var coordinator = new RegistrationCoordinator(null, ProcessId);

        var result = coordinator.RegisterAttributeDefinitions(new[] { Def("A") });

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(CoordinatorOutcome.Failed));
            Assert.That(result.Failure, Does.StartWith("NullReferenceException"));
        });
    }

    // I3: while one attribute registration is inside native (blocked, as on ReJIT), a second attribute registration and a
    // part-1 site registration both complete: no coordinator lock is held across the attribute entry's native call.
    [Test]
    public void RegisterAttributeDefinitions_BlockedInNative_HoldsNoLock()
    {
        var (coordinator, native) = Create();
        using var inNative = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        native.Behavior = (id, definitions) =>
        {
            if (definitions[0].TargetMethod == "Blocked")
            {
                inNative.Set();
                release.Wait(Timeout);
            }

            return definitions.Length;
        };

        var blocked = Task.Run(() => coordinator.RegisterAttributeDefinitions(new[] { Def("Blocked") }));
        try
        {
            Assert.That(inNative.Wait(Timeout), Is.True, "the first registration reached native");

            var otherAttribute = Task.Run(() => coordinator.RegisterAttributeDefinitions(new[] { Def("Other") }));
            var site = Task.Run(() => coordinator.Register(new[] { Def("Site", "NewRelic.OtelDistro.Plugin") }));

            Assert.Multiple(() =>
            {
                Assert.That(otherAttribute.Wait(Timeout), Is.True, "attribute registration waited on the blocked one");
                Assert.That(site.Wait(Timeout), Is.True, "site registration waited on the blocked attribute registration");
                Assert.That(blocked.IsCompleted, Is.False);
            });
            Assert.That(otherAttribute.Result.Outcome, Is.EqualTo(CoordinatorOutcome.Sent));
            Assert.That(site.Result.Outcome, Is.EqualTo(CoordinatorOutcome.Sent));
        }
        finally
        {
            release.Set();
        }

        Assert.That(blocked.Wait(Timeout), Is.True);
        Assert.That(blocked.Result.Outcome, Is.EqualTo(CoordinatorOutcome.Sent));
    }

    // The part-1 site entry still holds _lock across native; the attribute entry must not wait behind it.
    [Test]
    public void RegisterAttributeDefinitions_SiteRegistrationBlockedInNative_DoesNotWait()
    {
        var (coordinator, native) = Create();
        using var inNative = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        native.Behavior = (id, definitions) =>
        {
            if (definitions[0].TargetMethod == "Site")
            {
                inNative.Set();
                release.Wait(Timeout);
            }

            return definitions.Length;
        };

        var site = Task.Run(() => coordinator.Register(new[] { Def("Site", "NewRelic.OtelDistro.Plugin") }));
        try
        {
            Assert.That(inNative.Wait(Timeout), Is.True, "the site registration reached native");

            var attribute = Task.Run(() => coordinator.RegisterAttributeDefinitions(new[] { Def("A") }));

            Assert.That(attribute.Wait(Timeout), Is.True, "attribute registration waited on the site registration's lock");
            Assert.That(attribute.Result.Outcome, Is.EqualTo(CoordinatorOutcome.Sent));
        }
        finally
        {
            release.Set();
        }

        Assert.That(site.Wait(Timeout), Is.True);
    }

    // Both entries draw from one Interlocked counter: every native call gets its own id, so OTel never ignores one as
    // already processed.
    [Test]
    public void RegisterAttributeDefinitions_ConcurrentWithSiteRegistrations_IdsUnique()
    {
        var (coordinator, native) = Create();
        const int perEntry = 200;

        Parallel.For(0, perEntry * 2, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
        {
            if (i % 2 == 0)
            {
                coordinator.RegisterAttributeDefinitions(new[] { Def("A" + i) });
            }
            else
            {
                coordinator.Register(new[] { Def("S" + i, "NewRelic.OtelDistro.Plugin") });
            }
        });

        var ids = native.Calls.Select(c => c.Id).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(ids, Has.Count.EqualTo(perEntry * 2));
            Assert.That(ids, Is.Unique);
            Assert.That(ids.Select(id => int.Parse(id.Substring("NR-7-".Length))).OrderBy(n => n), Is.EqualTo(Enumerable.Range(1, perEntry * 2)));
        });
    }
}
