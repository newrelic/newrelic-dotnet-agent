// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>What gate 4 (<see cref="DistroApiRedirectGates.CheckEntryShape"/>) found at a stub's entry point.</summary>
public enum DistroApiEntryKind
{
    None,
    PrecodeSlot,
    JitBody
}

/// <summary>Gate 4's result: the recognised entry shape and where the writer applies the redirect, or why not.</summary>
public sealed class DistroApiEntryShape
{
    private DistroApiEntryShape(DistroApiEntryKind kind, long target, string reason)
    {
        Kind = kind;
        Target = target;
        Reason = reason;
    }

    public DistroApiEntryKind Kind { get; }

    /// <summary>PrecodeSlot: address of the pointer slot. JitBody: address of the body start. None: 0.</summary>
    public long Target { get; }

    /// <summary>Null on a match.</summary>
    public string Reason { get; }

    public static DistroApiEntryShape Slot(long slot) => new DistroApiEntryShape(DistroApiEntryKind.PrecodeSlot, slot, null);

    public static DistroApiEntryShape Body(long body) => new DistroApiEntryShape(DistroApiEntryKind.JitBody, body, null);

    public static DistroApiEntryShape Rejected(string reason) => new DistroApiEntryShape(DistroApiEntryKind.None, 0, reason);
}
