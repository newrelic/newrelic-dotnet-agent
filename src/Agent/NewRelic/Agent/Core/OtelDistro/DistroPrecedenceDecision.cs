// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The result of <see cref="DistroXmlPrecedenceGate.Check"/>: whether a customer XML point may be registered, and
/// when not, who already owns the method (<see cref="OwnerKind"/> is <c>"NR"</c> or <c>"OTel"</c>; null when
/// <see cref="Allowed"/>).
/// </summary>
public sealed class DistroPrecedenceDecision
{
    public bool Allowed { get; }

    public string OwnerKind { get; }

    public string OwnerId { get; }

    public DistroPrecedenceDecision(bool allowed, string ownerKind, string ownerId)
    {
        Allowed = allowed;
        OwnerKind = ownerKind;
        OwnerId = ownerId;
    }

    public static DistroPrecedenceDecision Allow() => new DistroPrecedenceDecision(true, null, null);

    public static DistroPrecedenceDecision Deny(string ownerKind, string ownerId) => new DistroPrecedenceDecision(false, ownerKind, ownerId);
}
