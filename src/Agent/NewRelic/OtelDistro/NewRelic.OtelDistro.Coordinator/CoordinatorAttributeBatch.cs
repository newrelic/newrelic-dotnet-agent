// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.OtelDistro.Coordinator;

/// <summary>One numbered batch of attribute methods with its full, deterministically ordered method list.</summary>
[Serializable]
public sealed class CoordinatorAttributeBatch
{
    /// <summary>Creates a batch. A null <paramref name="methods"/> becomes empty.</summary>
    public CoordinatorAttributeBatch(int batch, CoordinatorAttributeMethod[] methods, bool isNew)
    {
        Batch = batch;
        Methods = methods ?? new CoordinatorAttributeMethod[0];
        IsNew = isNew;
    }

    /// <summary>The batch number, from 1 per identity.</summary>
    public int Batch { get; }

    /// <summary>Every method in the batch, in the insertion order of the call that created it.</summary>
    public CoordinatorAttributeMethod[] Methods { get; }

    /// <summary>True only in the result of the call that created the batch.</summary>
    public bool IsNew { get; }
}
