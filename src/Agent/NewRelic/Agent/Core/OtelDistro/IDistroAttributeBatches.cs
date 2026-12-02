// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Process-wide assignment of attribute methods to numbered companion batches. Native definitions are process-wide and
/// matched by method name, so every AppDomain must build companions with the same names and contents per batch.
/// </summary>
public interface IDistroAttributeBatches
{
    /// <summary>
    /// Keys already assigned keep their batch; all new keys go into ONE new batch (the next number for the identity, from 1)
    /// in the order given. Returns every batch holding at least one requested key by ascending batch number, each with its
    /// full method list; only the batch this call created has <see cref="DistroAttributeBatch.IsNew"/>. The caller registers
    /// native definitions only for new batches. Null or empty input returns an empty list. Never throws.
    /// </summary>
    IReadOnlyList<DistroAttributeBatch> Assign(string identityHash, IReadOnlyList<DistroAttributeBatchMethod> methods);

    /// <summary>The full method list of one batch (<see cref="DistroAttributeBatch.IsNew"/> false), or null when unknown. Never throws.</summary>
    DistroAttributeBatch Get(string identityHash, int batch);
}
