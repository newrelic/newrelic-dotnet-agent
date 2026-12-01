// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

// Exercises the live IDistroNativeMemory against a buffer this test owns (Marshal.AllocHGlobal). No code page is
// touched: the point is to prove read/write/pointer/writability round-trip, not to redirect anything.
[TestFixture]
public class DistroNativeMemoryTests
{
    private const int BufferSize = 64;

    private IntPtr _buffer;
    private DistroNativeMemory _memory;

    [SetUp]
    public void SetUp()
    {
        _buffer = Marshal.AllocHGlobal(BufferSize);
        for (var i = 0; i < BufferSize; i++)
        {
            Marshal.WriteByte(_buffer, i, 0);
        }

        _memory = new DistroNativeMemory();
    }

    [TearDown]
    public void TearDown()
    {
        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }
    }

    [Test]
    public void WriteThenRead_RoundTrips()
    {
        var bytes = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55 };
        _memory.Write(_buffer.ToInt64(), bytes);

        Assert.That(_memory.Read(_buffer.ToInt64(), bytes.Length), Is.EqualTo(bytes));
    }

    [Test]
    public void WriteTwoBytes_RoundTrips()
    {
        var bytes = new byte[] { 0xEB, 0xFE };
        _memory.Write(_buffer.ToInt64(), bytes);

        Assert.That(_memory.Read(_buffer.ToInt64(), 2), Is.EqualTo(bytes));
    }

    [Test]
    public void WritePointerThenReadPointer_RoundTrips()
    {
        const long value = 0x0123456789ABCDEF;
        _memory.WritePointer(_buffer.ToInt64(), value);

        var read = _memory.ReadPointer(_buffer.ToInt64());

        // On a 32-bit test host only the low 4 bytes are stored and read back.
        var expected = IntPtr.Size == 8 ? value : unchecked((uint)value);
        Assert.That(read, Is.EqualTo(expected));
    }

    [Test]
    public void IsWritable_CommittedBuffer_True()
    {
        Assert.That(_memory.IsWritable(_buffer.ToInt64(), BufferSize), Is.True);
    }

    [Test]
    public void IsWritable_UnmappedAddress_False()
    {
        Assert.That(_memory.IsWritable(0x1, 8), Is.False);
    }

    [Test]
    public void MakeWritable_AlreadyWritable_ReturnsDisposableNoThrow()
    {
        using (var handle = _memory.MakeWritable(_buffer.ToInt64(), BufferSize))
        {
            Assert.That(handle, Is.Not.Null);

            // Still writable inside the handle's scope.
            var bytes = new byte[] { 0x01, 0x02 };
            _memory.Write(_buffer.ToInt64(), bytes);
            Assert.That(_memory.Read(_buffer.ToInt64(), 2), Is.EqualTo(bytes));
        }

        // Dispose a second time is harmless.
        Assert.That(() => _memory.MakeWritable(_buffer.ToInt64(), BufferSize).Dispose(), Throws.Nothing);
    }

    [Test]
    public void FlushInstructionCache_DoesNotThrow()
    {
        Assert.That(() => _memory.FlushInstructionCache(_buffer.ToInt64(), BufferSize), Throws.Nothing);
    }
}
