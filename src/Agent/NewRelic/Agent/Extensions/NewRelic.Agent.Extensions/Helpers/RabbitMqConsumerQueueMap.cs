// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace NewRelic.Agent.Extensions.Helpers;

/// <summary>
/// Holds the queue, cluster name, and virtual host of each RabbitMQ push-consumer tag, and the queue of a
/// subscribe request that the broker has not yet answered. Keys are weak, so a collected consumer or channel leaks nothing.
/// </summary>
public static class RabbitMqConsumerQueueMap
{
    public const int MaxEntriesPerConsumer = 64;

    private const string ReservedQueuePrefix = "amq.";

    private static readonly ConditionalWeakTable<object, ConsumerEntries> Consumers = new();
    private static readonly ConditionalWeakTable<object, PendingBox> Pending = new();
    private static readonly ConditionalWeakTable<object, ConsumerEntries>.CreateValueCallback CreateEntries = _ => new ConsumerEntries();
    private static readonly ConditionalWeakTable<object, PendingBox>.CreateValueCallback CreateBox = _ => new PendingBox();

    public static bool ShouldCapture(string queue, bool nowait)
    {
        return !nowait && !string.IsNullOrEmpty(queue) && !queue.StartsWith(ReservedQueuePrefix, StringComparison.Ordinal);
    }

    public static void Store(object consumer, object channel, string consumerTag, string queue, string clusterName = null, string virtualHost = null)
    {
        if (consumer == null || channel == null || string.IsNullOrEmpty(consumerTag) || string.IsNullOrEmpty(queue))
        {
            return;
        }

        var entries = Consumers.GetValue(consumer, CreateEntries).Tags;
        lock (entries)
        {
            if (entries.TryGetValue(consumerTag, out var existing))
            {
                // A different queue, or an entry that already has none, leaves the tag without a queue.
                entries[consumerTag] = string.Equals(existing.Queue, queue, StringComparison.Ordinal)
                    ? new Entry(channel, queue, clusterName, virtualHost)
                    : new Entry(channel, null, null, null);
                return;
            }

            if (entries.Count >= MaxEntriesPerConsumer)
            {
                foreach (var pair in entries)
                {
                    entries.TryRemove(pair.Key, out _);
                    break;
                }
            }

            entries[consumerTag] = new Entry(channel, queue, clusterName, virtualHost);
        }
    }

    public static bool TryGetEntry(object consumer, string consumerTag, Func<object, bool> isChannelOpen, out string queue, out string clusterName, out string virtualHost)
    {
        queue = null;
        clusterName = null;
        virtualHost = null;

        if (consumer == null || string.IsNullOrEmpty(consumerTag)
            || !Consumers.TryGetValue(consumer, out var entries)
            || !entries.Tags.TryGetValue(consumerTag, out var entry)
            || entry.Queue == null
            || !isChannelOpen(entry.Channel))
        {
            return false;
        }

        queue = entry.Queue;
        clusterName = entry.ClusterName;
        virtualHost = entry.VirtualHost;
        return true;
    }

    public static void Remove(object consumer, string consumerTag)
    {
        if (consumer == null || string.IsNullOrEmpty(consumerTag) || !Consumers.TryGetValue(consumer, out var entries))
        {
            return;
        }

        lock (entries.Tags)
        {
            entries.Tags.TryRemove(consumerTag, out _);
        }
    }

    public static void RemoveAll(object consumer)
    {
        if (consumer == null || !Consumers.TryGetValue(consumer, out var entries))
        {
            return;
        }

        lock (entries.Tags)
        {
            entries.Tags.Clear();
        }
    }

    public static void SetPending(object channel, string queue)
    {
        if (channel == null || string.IsNullOrEmpty(queue))
        {
            return;
        }

        var box = Pending.GetValue(channel, CreateBox);
        lock (box)
        {
            box.Queue = queue;
        }
    }

    public static bool TakePending(object channel, out string queue)
    {
        queue = null;
        if (channel == null || !Pending.TryGetValue(channel, out var box))
        {
            return false;
        }

        lock (box)
        {
            queue = box.Queue;
            box.Queue = null;
        }

        return queue != null;
    }

    private sealed class ConsumerEntries
    {
        public readonly ConcurrentDictionary<string, Entry> Tags = new();
    }

    private sealed class Entry
    {
        public readonly object Channel;
        public readonly string Queue;
        public readonly string ClusterName;
        public readonly string VirtualHost;

        public Entry(object channel, string queue, string clusterName, string virtualHost)
        {
            Channel = channel;
            Queue = queue;
            ClusterName = clusterName;
            VirtualHost = virtualHost;
        }
    }

    private sealed class PendingBox
    {
        public string Queue;
    }
}
