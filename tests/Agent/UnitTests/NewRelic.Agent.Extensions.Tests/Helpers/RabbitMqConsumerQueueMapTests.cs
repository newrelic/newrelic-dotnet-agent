// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NewRelic.Agent.Extensions.Helpers;
using NUnit.Framework;

namespace Agent.Extensions.Tests.Helpers;

[TestFixture]
public class RabbitMqConsumerQueueMapTests
{
    private static readonly Func<object, bool> Open = _ => true;
    private static readonly Func<object, bool> Closed = _ => false;

    private object _consumer;
    private object _channel;

    [SetUp]
    public void SetUp()
    {
        _consumer = new object();
        _channel = new object();
    }

    private static bool Get(object consumer, string tag, out string queue) =>
        RabbitMqConsumerQueueMap.TryGetEntry(consumer, tag, Open, out queue, out _, out _);

    private void Fill(object consumer, object channel, int count)
    {
        for (var i = 0; i < count; i++)
        {
            RabbitMqConsumerQueueMap.Store(consumer, channel, "t" + i, "q" + i);
        }
    }

    [TestCase("orders", false, true)]
    [TestCase("amq-orders", false, true)]
    [TestCase("AMQ.gen-AbC123", false, true)]
    [TestCase("orders", true, false)]
    [TestCase(null, false, false)]
    [TestCase("", false, false)]
    [TestCase("amq.gen-AbC123", false, false)]
    [TestCase("amq.rabbitmq.reply-to", false, false)]
    [TestCase("amq.gen-AbC123", true, false)]
    public void ShouldCapture_FollowsTheCaptureRules(string queue, bool nowait, bool expected)
    {
        Assert.That(RabbitMqConsumerQueueMap.ShouldCapture(queue, nowait), Is.EqualTo(expected));
    }

    [Test]
    public void Store_ThenTryGetEntry_ReturnsQueue()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders");

        Assert.That(Get(_consumer, "tag", out var queue), Is.True);
        Assert.That(queue, Is.EqualTo("orders"));
    }

    [Test]
    public void Store_ThenTryGetEntry_ReturnsQueueClusterAndVhost()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders", "rabbit@node1", "team/a");

        Assert.That(RabbitMqConsumerQueueMap.TryGetEntry(_consumer, "tag", Open, out var queue, out var cluster, out var vhost), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(queue, Is.EqualTo("orders"));
            Assert.That(cluster, Is.EqualTo("rabbit@node1"));
            Assert.That(vhost, Is.EqualTo("team/a"));
        });
    }

    [TestCase(null, null)]
    [TestCase("rabbit@node1", null)]
    [TestCase(null, "/")]
    public void TryGetEntry_NullIdentity_StillReturnsTheQueue(string clusterName, string virtualHost)
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders", clusterName, virtualHost);

        Assert.That(RabbitMqConsumerQueueMap.TryGetEntry(_consumer, "tag", Open, out var queue, out var cluster, out var vhost), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(queue, Is.EqualTo("orders"));
            Assert.That(cluster, Is.EqualTo(clusterName));
            Assert.That(vhost, Is.EqualTo(virtualHost));
        });
    }

    [Test]
    public void Store_TagsOfOneConsumerOnTwoConnections_KeepTheirOwnIdentity()
    {
        var otherChannel = new object();
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "t1", "q1", "c1", "/");
        RabbitMqConsumerQueueMap.Store(_consumer, otherChannel, "t2", "q2", "c2", "v2");

        Assert.That(RabbitMqConsumerQueueMap.TryGetEntry(_consumer, "t1", Open, out var q1, out var c1, out var v1), Is.True);
        Assert.That(RabbitMqConsumerQueueMap.TryGetEntry(_consumer, "t2", Open, out var q2, out var c2, out var v2), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That((q1, c1, v1), Is.EqualTo(("q1", "c1", "/")));
            Assert.That((q2, c2, v2), Is.EqualTo(("q2", "c2", "v2")));
        });
    }

    [Test]
    public void TryGetEntry_NoQueueEntry_ReturnsFalse_WithNullQueueClusterAndVhost()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "first", "c1", "/");
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "second", "c1", "/");

        Assert.That(RabbitMqConsumerQueueMap.TryGetEntry(_consumer, "tag", Open, out var queue, out var cluster, out var vhost), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(queue, Is.Null);
            Assert.That(cluster, Is.Null);
            Assert.That(vhost, Is.Null);
        });
    }

    [Test]
    public void TryGetEntry_ReturnsFalse_ForUnknownConsumerAndUnknownTag()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders");

        Assert.That(Get(new object(), "tag", out var q1), Is.False);
        Assert.That(q1, Is.Null);
        Assert.That(Get(_consumer, "other", out var q2), Is.False);
        Assert.That(q2, Is.Null);
    }

    [TestCase(false, "tag", true)]
    [TestCase(true, "tag", false)]
    [TestCase(false, null, false)]
    [TestCase(false, "", false)]
    public void TryGetEntry_NullConsumerOrNullOrEmptyTag_ReturnsFalse_OtherwiseTheStoredQueue(bool nullConsumer, string tag, bool expected)
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders");

        Assert.That(Get(nullConsumer ? null : _consumer, tag, out var queue), Is.EqualTo(expected));
        Assert.That(queue, Is.EqualTo(expected ? "orders" : null));
    }

    [TestCase(true, true, "tag", "q")]
    [TestCase(false, false, "tag", "q")]
    [TestCase(false, true, null, "q")]
    [TestCase(false, true, "", "q")]
    [TestCase(false, true, "tag", null)]
    [TestCase(false, true, "tag", "")]
    public void Store_IsNoOp_ForNullOrEmptyArguments(bool nullConsumer, bool hasChannel, string tag, string queue)
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders");
        var consumer = nullConsumer ? null : _consumer;
        RabbitMqConsumerQueueMap.Store(consumer, hasChannel ? _channel : null, tag, queue);

        Assert.That(Get(_consumer, "tag", out var stored), Is.True);
        Assert.That(stored, Is.EqualTo("orders"));
    }

    [Test]
    public void Store_SameTagSameQueue_KeepsTheQueue()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders");
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders");

        Assert.That(Get(_consumer, "tag", out var queue), Is.True);
        Assert.That(queue, Is.EqualTo("orders"));
    }

    [TestCase("first", "second")]
    [TestCase("Orders", "orders")]
    public void Store_SameTagDifferentQueue_LeavesNoQueueForTheTag(string firstQueue, string secondQueue)
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", firstQueue);
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", secondQueue);

        Assert.That(Get(_consumer, "tag", out var queue), Is.False);
        Assert.That(queue, Is.Null);
    }

    [Test]
    public void Store_TagWithNoQueue_StaysWithoutAQueue_WhenStoredAgain()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "first");
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "second");

        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "first");
        Assert.That(Get(_consumer, "tag", out var afterFirst), Is.False);
        Assert.That(afterFirst, Is.Null);

        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "second");
        Assert.That(Get(_consumer, "tag", out var afterSecond), Is.False);
        Assert.That(afterSecond, Is.Null);
    }

    [Test]
    public void Remove_ClearsANoQueueEntry_SoALaterStoreCaptures()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "first");
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "second");

        RabbitMqConsumerQueueMap.Remove(_consumer, "tag");
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "second");

        Assert.That(Get(_consumer, "tag", out var queue), Is.True);
        Assert.That(queue, Is.EqualTo("second"));
    }

    [Test]
    public void Store_SameTagOnDifferentConsumers_AreIndependent()
    {
        var other = new object();
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "q1");
        RabbitMqConsumerQueueMap.Store(other, _channel, "tag", "q2");

        Get(_consumer, "tag", out var first);
        Get(other, "tag", out var second);
        Assert.That(first, Is.EqualTo("q1"));
        Assert.That(second, Is.EqualTo("q2"));
    }

    [Test]
    public void Remove_RemovesOnlyThatTag()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "a", "qa");
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "b", "qb");

        RabbitMqConsumerQueueMap.Remove(_consumer, "a");

        Assert.That(Get(_consumer, "a", out _), Is.False);
        Assert.That(Get(_consumer, "b", out _), Is.True);
    }

    [Test]
    public void Remove_IsNoOp_ForUnknownOrNullConsumerAndNullOrEmptyOrUnknownTag()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "a", "qa");

        Assert.DoesNotThrow(() => RabbitMqConsumerQueueMap.Remove(new object(), "a"));
        Assert.DoesNotThrow(() => RabbitMqConsumerQueueMap.Remove(_consumer, "zzz"));
        Assert.DoesNotThrow(() => RabbitMqConsumerQueueMap.Remove(null, "a"));
        Assert.DoesNotThrow(() => RabbitMqConsumerQueueMap.Remove(_consumer, null));
        Assert.DoesNotThrow(() => RabbitMqConsumerQueueMap.Remove(_consumer, ""));
        Assert.That(Get(_consumer, "a", out _), Is.True);
    }

    [Test]
    public void RemoveAll_RemovesAllTagsOfThatConsumerOnly()
    {
        var other = new object();
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "a", "qa");
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "b", "qb");
        RabbitMqConsumerQueueMap.Store(other, _channel, "a", "qo");

        RabbitMqConsumerQueueMap.RemoveAll(_consumer);

        Assert.That(Get(_consumer, "a", out _), Is.False);
        Assert.That(Get(_consumer, "b", out _), Is.False);
        Assert.That(Get(other, "a", out _), Is.True);
    }

    [Test]
    public void RemoveAll_IsNoOp_ForUnknownOrNullConsumer()
    {
        Assert.DoesNotThrow(() => RabbitMqConsumerQueueMap.RemoveAll(new object()));
        Assert.DoesNotThrow(() => RabbitMqConsumerQueueMap.RemoveAll(null));
    }

    [Test]
    public void TryGetEntry_PassesTheStoredChannelToTheOpenCheck()
    {
        object seen = null;
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders");

        RabbitMqConsumerQueueMap.TryGetEntry(_consumer, "tag", c => { seen = c; return true; }, out _, out _, out _);

        Assert.That(seen, Is.SameAs(_channel));
    }

    [Test]
    public void TryGetEntry_ClosedChannel_ReturnsFalse_WithNullOuts_AndKeepsTheEntry()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "orders", "c1", "/");

        Assert.That(RabbitMqConsumerQueueMap.TryGetEntry(_consumer, "tag", Closed, out var queue, out var cluster, out var vhost), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(queue, Is.Null);
            Assert.That(cluster, Is.Null);
            Assert.That(vhost, Is.Null);
        });

        Assert.That(Get(_consumer, "tag", out var again), Is.True);
        Assert.That(again, Is.EqualTo("orders"));
    }

    [Test]
    public void Store_SameTagSameQueueOnANewChannel_UsesTheNewChannelAndIdentity_SoTheRecoveredChannelIsUsed()
    {
        var oldChannel = new object();
        var newChannel = new object();
        Func<object, bool> onlyNewIsOpen = c => ReferenceEquals(c, newChannel);
        RabbitMqConsumerQueueMap.Store(_consumer, oldChannel, "tag", "orders", "c1", "/");

        RabbitMqConsumerQueueMap.Store(_consumer, newChannel, "tag", "orders", "c2", "v2");

        Assert.That(RabbitMqConsumerQueueMap.TryGetEntry(_consumer, "tag", onlyNewIsOpen, out var queue, out var cluster, out var vhost), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(queue, Is.EqualTo("orders"));
            Assert.That(cluster, Is.EqualTo("c2"));
            Assert.That(vhost, Is.EqualTo("v2"));
        });
    }

    [Test]
    public void Store_AtLimit_NewTag_EvictsExactlyOneEntry_AndStoresNew()
    {
        Fill(_consumer, _channel, RabbitMqConsumerQueueMap.MaxEntriesPerConsumer);

        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "extra", "qx");

        var remaining = 0;
        for (var i = 0; i < RabbitMqConsumerQueueMap.MaxEntriesPerConsumer; i++)
        {
            if (Get(_consumer, "t" + i, out _)) remaining++;
        }
        Assert.That(remaining, Is.EqualTo(RabbitMqConsumerQueueMap.MaxEntriesPerConsumer - 1));
        Assert.That(Get(_consumer, "extra", out var queue), Is.True);
        Assert.That(queue, Is.EqualTo("qx"));
    }

    [Test]
    public void Store_AtLimit_ExistingTagWithTheSameQueue_DoesNotEvict()
    {
        Fill(_consumer, _channel, RabbitMqConsumerQueueMap.MaxEntriesPerConsumer);

        RabbitMqConsumerQueueMap.Store(_consumer, new object(), "t0", "q0");

        for (var i = 0; i < RabbitMqConsumerQueueMap.MaxEntriesPerConsumer; i++)
        {
            Assert.That(Get(_consumer, "t" + i, out var queue), Is.True, "t" + i);
            Assert.That(queue, Is.EqualTo("q" + i));
        }
    }

    [Test]
    public void Store_AtLimit_ExistingTagWithADifferentQueue_DoesNotEvict_AndLeavesThatTagWithoutAQueue()
    {
        Fill(_consumer, _channel, RabbitMqConsumerQueueMap.MaxEntriesPerConsumer);

        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "t0", "changed");

        Assert.That(Get(_consumer, "t0", out var changed), Is.False);
        Assert.That(changed, Is.Null);
        for (var i = 1; i < RabbitMqConsumerQueueMap.MaxEntriesPerConsumer; i++)
        {
            Assert.That(Get(_consumer, "t" + i, out _), Is.True, "t" + i);
        }
    }

    [Test]
    public void Store_EachConsumerGetsItsOwnLimit()
    {
        var other = new object();
        Fill(_consumer, _channel, RabbitMqConsumerQueueMap.MaxEntriesPerConsumer);
        Fill(other, _channel, RabbitMqConsumerQueueMap.MaxEntriesPerConsumer);

        for (var i = 0; i < RabbitMqConsumerQueueMap.MaxEntriesPerConsumer; i++)
        {
            Assert.That(Get(_consumer, "t" + i, out _), Is.True);
            Assert.That(Get(other, "t" + i, out _), Is.True);
        }
    }

    [Test]
    public void SetPending_ThenTakePending_ReturnsQueue_AndRemovesIt()
    {
        RabbitMqConsumerQueueMap.SetPending(_channel, "orders");

        Assert.That(RabbitMqConsumerQueueMap.TakePending(_channel, out var queue), Is.True);
        Assert.That(queue, Is.EqualTo("orders"));
        Assert.That(RabbitMqConsumerQueueMap.TakePending(_channel, out var second), Is.False);
        Assert.That(second, Is.Null);
    }

    [Test]
    public void TakePending_ReturnsFalse_ForUnknownOrNullChannel()
    {
        Assert.That(RabbitMqConsumerQueueMap.TakePending(new object(), out var q1), Is.False);
        Assert.That(RabbitMqConsumerQueueMap.TakePending(null, out var q2), Is.False);
        Assert.That(q1, Is.Null);
        Assert.That(q2, Is.Null);
    }

    [Test]
    public void Pending_IsPerChannel_AndTakeOnOneChannelDoesNotAffectAnother()
    {
        var otherChannel = new object();
        RabbitMqConsumerQueueMap.SetPending(_channel, "q1");
        RabbitMqConsumerQueueMap.SetPending(otherChannel, "q2");

        Assert.That(RabbitMqConsumerQueueMap.TakePending(_channel, out var first), Is.True);
        Assert.That(first, Is.EqualTo("q1"));
        Assert.That(RabbitMqConsumerQueueMap.TakePending(otherChannel, out var second), Is.True);
        Assert.That(second, Is.EqualTo("q2"));
    }

    [Test]
    public void SetPending_OnTheSameChannel_LastValueWins()
    {
        // the client allows one outstanding consume per channel, so this cannot happen in practice
        RabbitMqConsumerQueueMap.SetPending(_channel, "first");
        RabbitMqConsumerQueueMap.SetPending(_channel, "second");

        Assert.That(RabbitMqConsumerQueueMap.TakePending(_channel, out var queue), Is.True);
        Assert.That(queue, Is.EqualTo("second"));
    }

    [TestCase(true, "q")]
    [TestCase(false, null)]
    [TestCase(false, "")]
    public void SetPending_IsNoOp_ForNullChannelOrNullOrEmptyQueue(bool nullChannel, string queue)
    {
        RabbitMqConsumerQueueMap.SetPending(_channel, "orders");
        RabbitMqConsumerQueueMap.SetPending(nullChannel ? null : _channel, queue);

        Assert.That(RabbitMqConsumerQueueMap.TakePending(_channel, out var pending), Is.True);
        Assert.That(pending, Is.EqualTo("orders"));
    }

    [Test]
    public void Pending_DoesNotAffectStoredEntries()
    {
        RabbitMqConsumerQueueMap.Store(_consumer, _channel, "tag", "stored");
        RabbitMqConsumerQueueMap.SetPending(_channel, "pending");
        RabbitMqConsumerQueueMap.TakePending(_channel, out _);

        Assert.That(Get(_consumer, "tag", out var queue), Is.True);
        Assert.That(queue, Is.EqualTo("stored"));
    }
}
