// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.OtelDistro.Coordinator;

/// <summary>Plain, serializable result of an attribute batch assignment, safe to return across an AppDomain boundary.</summary>
[Serializable]
public sealed class CoordinatorAttributeBatches
{
    /// <summary>Creates a result. A null <paramref name="batches"/> becomes empty.</summary>
    public CoordinatorAttributeBatches(CoordinatorAttributeBatch[] batches)
    {
        Batches = batches ?? new CoordinatorAttributeBatch[0];
    }

    /// <summary>Every batch holding at least one requested method, by ascending batch number, each with its full method list.</summary>
    public CoordinatorAttributeBatch[] Batches { get; }
}
