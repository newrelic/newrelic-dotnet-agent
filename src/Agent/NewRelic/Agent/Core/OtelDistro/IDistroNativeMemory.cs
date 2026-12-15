// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Process-memory access the distro's API redirect needs, behind an interface so the writer and coordinator are unit
/// tested without touching live code. Addresses are absolute, in this process.
/// </summary>
public interface IDistroNativeMemory
{
    byte[] Read(long address, int count);

    long ReadPointer(long address);

    /// <summary>True when every byte of [address, address + count) is committed and writable now.</summary>
    bool IsWritable(long address, int count);

    /// <summary>
    /// True when <paramref name="address"/> falls inside a mapped executable image (an NGEN / ReadyToRun native image),
    /// as opposed to JIT code-heap memory. Used on .NET Framework to avoid patching an NGEN'd body that lives inside
    /// the module's image mapping. Windows only; returns false on other platforms (where it is never consulted).
    /// </summary>
    bool IsInImage(long address);

    /// <summary>
    /// Makes [address, address + count) writable (keeping execute where it was) and returns a handle whose
    /// <c>Dispose</c> restores the previous protection. Returns a no-op handle when the range is already writable.
    /// Throws when the protection cannot be changed.
    /// </summary>
    IDisposable MakeWritable(long address, int count);

    /// <summary>Writes <paramref name="bytes"/>; a 2-byte write is one 16-bit store.</summary>
    void Write(long address, byte[] bytes);

    void WritePointer(long address, long value);

    void FlushInstructionCache(long address, int count);
}
