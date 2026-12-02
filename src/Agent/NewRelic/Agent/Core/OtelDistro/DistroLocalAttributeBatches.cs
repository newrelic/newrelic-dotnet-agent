// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// In-domain <see cref="IDistroAttributeBatches"/>: the fallback when the process-wide coordinator is unavailable, with the
/// same semantics. Holds its lock only over in-memory maps.
/// </summary>
public sealed class DistroLocalAttributeBatches : IDistroAttributeBatches
{
    private readonly object _lock = new object();
    private readonly Dictionary<string, IdentityBatches> _identities = new Dictionary<string, IdentityBatches>(StringComparer.Ordinal);

    public IReadOnlyList<DistroAttributeBatch> Assign(string identityHash, IReadOnlyList<DistroAttributeBatchMethod> methods)
    {
        if (string.IsNullOrEmpty(identityHash) || methods == null)
        {
            return new DistroAttributeBatch[0];
        }

        // Snapshot outside the lock: nothing the caller controls runs while it is held.
        var requested = new List<DistroAttributeBatchMethod>(methods.Count);
        var requestedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in methods)
        {
            if (method != null && method.MethodKey != null && requestedKeys.Add(method.MethodKey))
            {
                requested.Add(method);
            }
        }

        if (requested.Count == 0)
        {
            return new DistroAttributeBatch[0];
        }

        lock (_lock)
        {
            if (!_identities.TryGetValue(identityHash, out var identity))
            {
                identity = new IdentityBatches();
                _identities.Add(identityHash, identity);
            }

            var existing = new SortedSet<int>();
            var fresh = new List<DistroAttributeBatchMethod>();
            foreach (var method in requested)
            {
                if (identity.BatchByKey.TryGetValue(method.MethodKey, out var number))
                {
                    existing.Add(number);
                }
                else
                {
                    fresh.Add(method);
                }
            }

            var newNumber = 0;
            if (fresh.Count > 0)
            {
                identity.Batches.Add(new ReadOnlyCollection<DistroAttributeBatchMethod>(fresh));
                newNumber = identity.Batches.Count;
                foreach (var method in fresh)
                {
                    identity.BatchByKey.Add(method.MethodKey, newNumber);
                }
            }

            var result = new List<DistroAttributeBatch>(existing.Count + 1);
            foreach (var number in existing)
            {
                result.Add(new DistroAttributeBatch(number, identity.Batches[number - 1], false));
            }

            if (newNumber != 0)
            {
                result.Add(new DistroAttributeBatch(newNumber, identity.Batches[newNumber - 1], true));
            }

            return result;
        }
    }

    public DistroAttributeBatch Get(string identityHash, int batch)
    {
        if (string.IsNullOrEmpty(identityHash))
        {
            return null;
        }

        lock (_lock)
        {
            if (!_identities.TryGetValue(identityHash, out var identity) || batch < 1 || batch > identity.Batches.Count)
            {
                return null;
            }

            return new DistroAttributeBatch(batch, identity.Batches[batch - 1], false);
        }
    }

    private sealed class IdentityBatches
    {
        public Dictionary<string, int> BatchByKey { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

        // Index = batch number - 1. Each list is written once, when the batch is created, and never changed.
        public List<IReadOnlyList<DistroAttributeBatchMethod>> Batches { get; } = new List<IReadOnlyList<DistroAttributeBatchMethod>>();
    }
}
