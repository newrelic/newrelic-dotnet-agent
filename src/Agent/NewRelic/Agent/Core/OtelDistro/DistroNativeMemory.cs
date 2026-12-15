// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Live <see cref="IDistroNativeMemory"/>. Windows: <c>kernel32</c> (<c>VirtualQuery</c>, <c>VirtualProtect</c>,
/// <c>FlushInstructionCache</c>). Linux: writability from <c>/proc/self/maps</c>; changing protection is not supported
/// (the only Linux path, the .NET slot repoint, writes a page that is already read-write).
/// </summary>
public sealed class DistroNativeMemory : IDistroNativeMemory
{
    private const uint MemCommit = 0x1000;
    private const uint PageReadWrite = 0x04;
    private const uint PageWriteCopy = 0x08;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageExecuteWriteCopy = 0x80;
    private const uint WritableMask = PageReadWrite | PageWriteCopy | PageExecuteReadWrite | PageExecuteWriteCopy;
    private const uint PageGuard = 0x100;
    private const uint MemImage = 0x1000000;

    private readonly bool _isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", EntryPoint = "FlushInstructionCache")]
    private static extern bool NativeFlushInstructionCache(IntPtr hProcess, IntPtr lpBaseAddress, UIntPtr dwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr VirtualQuery(IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, UIntPtr dwLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    public byte[] Read(long address, int count)
    {
        var bytes = new byte[count];
        Marshal.Copy((IntPtr)address, bytes, 0, count);
        return bytes;
    }

    public long ReadPointer(long address) =>
        IntPtr.Size == 8 ? Marshal.ReadInt64((IntPtr)address) : (uint)Marshal.ReadInt32((IntPtr)address);

    public void Write(long address, byte[] bytes)
    {
        var target = (IntPtr)address;

        // The writer's steps 1 and 3 are 2-byte writes that must land as one store, so a thread entering the body
        // sees either the old bytes or the new ones, never one of each. Gate 5 has already checked the alignment.
        if (bytes.Length == 2)
        {
            Marshal.WriteInt16(target, BitConverter.ToInt16(bytes, 0));
            return;
        }

        Marshal.Copy(bytes, 0, target, bytes.Length);
    }

    public void WritePointer(long address, long value)
    {
        var target = (IntPtr)address;

        // One pointer-size store: callers reading the slot see the old target or the new one, never a mix. Gate 5
        // already checked the slot is pointer-aligned, which is what makes this single store atomic.
        if (IntPtr.Size == 8)
        {
            Marshal.WriteInt64(target, value);
        }
        else
        {
            Marshal.WriteInt32(target, (int)value);
        }
    }

    public void FlushInstructionCache(long address, int count)
    {
        // x64 and x86 keep the instruction cache coherent with data writes, but Windows documents this call as
        // required after changing code in memory, and it is cheap. Linux never writes code (slot repoint only), so
        // there is nothing to flush there.
        if (!_isWindows)
        {
            return;
        }

        NativeFlushInstructionCache(GetCurrentProcess(), (IntPtr)address, (UIntPtr)(uint)count);
    }

    public bool IsWritable(long address, int count)
    {
        return _isWindows ? IsWritableWindows(address, count) : IsWritableLinux(address, count);
    }

    // A loaded module's image (EXE/DLL, incl. an NGEN'd .ni.dll) maps as MEM_IMAGE; JIT code heaps are MEM_PRIVATE.
    // So the region type tells an NGEN native-image body apart from a normal JIT body, wherever in the process it
    // sits, without trusting a single module's PE range. Windows only: NGEN / ReadyToRun images that must be left
    // alone exist only on Windows (.NET Framework NGEN), and the live Linux path (the .NET slot repoint) never asks.
    public bool IsInImage(long address)
    {
        if (!_isWindows)
        {
            return false;
        }

        var infoSize = (UIntPtr)(uint)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
        if (VirtualQuery((IntPtr)address, out var info, infoSize) == UIntPtr.Zero)
        {
            return false;
        }

        return info.Type == MemImage;
    }

    public IDisposable MakeWritable(long address, int count)
    {
        if (IsWritable(address, count))
        {
            return NoOpHandle.Instance;
        }

        // Only .NET Framework body writes get here, and .NET Framework is Windows only. The Linux path (the .NET slot
        // repoint) writes a page that is already read-write, so it never asks for a protection change.
        if (!_isWindows)
        {
            throw new PlatformNotSupportedException("Changing memory protection is only supported on Windows.");
        }

        var start = (IntPtr)address;
        var length = (UIntPtr)(uint)count;
        if (!VirtualProtect(start, length, PageExecuteReadWrite, out var oldProtect))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "VirtualProtect(PAGE_EXECUTE_READWRITE) failed");
        }

        return new ProtectionHandle(start, length, oldProtect);
    }

    // Every byte of [address, address + count) must be committed and writable. A range can span more than one region
    // (VirtualQuery describes one region of pages with the same state and protection), so walk them until the end is
    // covered.
    private static bool IsWritableWindows(long address, int count)
    {
        var end = address + count;
        var current = address;
        var infoSize = (UIntPtr)(uint)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
        while (current < end)
        {
            if (VirtualQuery((IntPtr)current, out var info, infoSize) == UIntPtr.Zero)
            {
                return false;
            }

            if (info.State != MemCommit || (info.Protect & WritableMask) == 0 || (info.Protect & PageGuard) != 0)
            {
                return false;
            }

            var regionEnd = info.BaseAddress.ToInt64() + info.RegionSize.ToInt64();
            if (regionEnd <= current)
            {
                return false;
            }

            current = regionEnd;
        }

        return true;
    }

    // /proc/self/maps: one line per mapping, "start-end perms offset dev inode path", addresses in hex, sorted by
    // start. Every byte of [address, address + count) must fall in mappings with 'w' in perms. A range can span
    // adjacent mappings, so keep covering until the end is reached; a gap or a read-only mapping means not writable.
    private static bool IsWritableLinux(long address, int count)
    {
        try
        {
            var current = (ulong)address;
            var end = current + (ulong)count;
            foreach (var line in File.ReadLines("/proc/self/maps"))
            {
                if (!TryParseMapsLine(line, out var start, out var stop, out var writable))
                {
                    continue;
                }

                if (stop <= current)
                {
                    continue;
                }

                if (start > current || !writable)
                {
                    return false;
                }

                current = stop;
                if (current >= end)
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryParseMapsLine(string line, out ulong start, out ulong stop, out bool writable)
    {
        start = 0;
        stop = 0;
        writable = false;

        var dash = line.IndexOf('-');
        var space = line.IndexOf(' ');
        if (dash <= 0 || space <= dash + 1 || line.Length < space + 3)
        {
            return false;
        }

        if (!ulong.TryParse(line.Substring(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out start)
            || !ulong.TryParse(line.Substring(dash + 1, space - dash - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out stop))
        {
            return false;
        }

        writable = line[space + 2] == 'w';
        return true;
    }

    // Restores the protection MakeWritable changed. Dispose is idempotent and never throws: it runs in a finally
    // around the writer's steps, so a failure here must not hide the original one.
    private sealed class ProtectionHandle : IDisposable
    {
        private readonly IntPtr _address;
        private readonly UIntPtr _count;
        private readonly uint _oldProtect;
        private bool _disposed;

        public ProtectionHandle(IntPtr address, UIntPtr count, uint oldProtect)
        {
            _address = address;
            _count = count;
            _oldProtect = oldProtect;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                VirtualProtect(_address, _count, _oldProtect, out _);
            }
            catch (Exception)
            {
            }
        }
    }

    // MakeWritable's handle when the range was already writable: nothing to restore.
    private sealed class NoOpHandle : IDisposable
    {
        public static readonly NoOpHandle Instance = new NoOpHandle();

        public void Dispose()
        {
        }
    }
}
