// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>One numbered process-wide batch of attribute methods, with its full, deterministically ordered method list.</summary>
public sealed class DistroAttributeBatch
{
    /// <summary>The batch number, from 1 per assembly identity.</summary>
    public int Batch { get; }

    /// <summary>Every method in the batch, in the insertion order of the call that created it.</summary>
    public IReadOnlyList<DistroAttributeBatchMethod> Methods { get; }

    /// <summary>True only in the result of the <c>Assign</c> call that created the batch: the caller registers native definitions for these.</summary>
    public bool IsNew { get; }

    public DistroAttributeBatch(int batch, IReadOnlyList<DistroAttributeBatchMethod> methods, bool isNew)
    {
        Batch = batch;
        Methods = methods ?? new DistroAttributeBatchMethod[0];
        IsNew = isNew;
    }
}
