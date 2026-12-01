// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Telerik.JustMock;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroApiRedirectWriterTests
{
    private const long Body = 0x4000;
    private const long Slot = 0x8000;
    private const long TwinEntry = 0x0123456789ABCDEF;

    private IDistroNativeMemory _memory;
    private DistroApiRedirectWriter _writer;
    private List<string> _calls;

    [SetUp]
    public void SetUp()
    {
        _memory = Mock.Create<IDistroNativeMemory>();
        _writer = new DistroApiRedirectWriter(_memory);
        _calls = new List<string>();
    }

    [Test]
    public void Ctor_NullMemory_Throws()
    {
        Assert.That(() => new DistroApiRedirectWriter(null), Throws.ArgumentNullException);
    }

    // --- PlanBodyWrite ---

    [Test]
    public void PlanBodyWrite_X64_ThreeStepsInOrder()
    {
        var steps = DistroApiRedirectWriter.PlanBodyWrite(TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(steps, Has.Length.EqualTo(3));
            Assert.That(steps[0].Offset, Is.EqualTo(0));
            Assert.That(steps[0].Bytes, Is.EqualTo(new byte[] { 0xEB, 0xFE }));
            Assert.That(steps[1].Offset, Is.EqualTo(2));
            Assert.That(steps[1].Bytes, Has.Length.EqualTo(DistroApiRedirectGates.X64JumpLength - 2));
            Assert.That(steps[2].Offset, Is.EqualTo(0));
            Assert.That(steps[2].Bytes, Has.Length.EqualTo(2));
        });
    }

    [Test]
    public void PlanBodyWrite_X86_ThreeStepsInOrder()
    {
        var steps = DistroApiRedirectWriter.PlanBodyWrite(0x12345678, Architecture.X86);

        Assert.Multiple(() =>
        {
            Assert.That(steps, Has.Length.EqualTo(3));
            Assert.That(steps[0].Bytes, Is.EqualTo(new byte[] { 0xEB, 0xFE }));
            Assert.That(steps[1].Offset, Is.EqualTo(2));
            Assert.That(steps[1].Bytes, Has.Length.EqualTo(DistroApiRedirectGates.X86JumpLength - 2));
            Assert.That(steps[2].Offset, Is.EqualTo(0));
        });
    }

    [Test]
    public void PlanBodyWrite_X64_HeadThenTailReconstructTheJump()
    {
        var steps = DistroApiRedirectWriter.PlanBodyWrite(TwinEntry, Architecture.X64);
        var jump = Reassemble(steps);

        // mov rax, imm64 ; jmp rax
        var expected = new List<byte> { 0x48, 0xB8 };
        expected.AddRange(BitConverter.GetBytes(TwinEntry));
        expected.AddRange(new byte[] { 0xFF, 0xE0 });

        Assert.That(jump, Is.EqualTo(expected.ToArray()));
    }

    [Test]
    public void PlanBodyWrite_X86_HeadThenTailReconstructTheJump()
    {
        const int target = 0x12345678;
        var steps = DistroApiRedirectWriter.PlanBodyWrite(target, Architecture.X86);
        var jump = Reassemble(steps);

        // mov eax, imm32 ; jmp eax
        var expected = new List<byte> { 0xB8 };
        expected.AddRange(BitConverter.GetBytes(target));
        expected.AddRange(new byte[] { 0xFF, 0xE0 });

        Assert.That(jump, Is.EqualTo(expected.ToArray()));
    }

    [Test]
    public void PlanBodyWrite_UnsupportedArchitecture_Throws()
    {
        Assert.That(() => DistroApiRedirectWriter.PlanBodyWrite(TwinEntry, Architecture.Arm64),
            Throws.TypeOf<PlatformNotSupportedException>());
    }

    // --- Apply: slot ---

    [Test]
    public void Apply_Slot_Writable_RepointsAndReturnsNull()
    {
        Mock.Arrange(() => _memory.IsWritable(Slot, IntPtr.Size)).Returns(true);

        var result = _writer.Apply(DistroApiEntryShape.Slot(Slot), TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Mock.Assert(() => _memory.WritePointer(Slot, TwinEntry), Occurs.Once());
        });
    }

    [Test]
    public void Apply_Slot_NotWritable_ReturnsReasonAndDoesNotWrite()
    {
        Mock.Arrange(() => _memory.IsWritable(Slot, IntPtr.Size)).Returns(false);

        var result = _writer.Apply(DistroApiEntryShape.Slot(Slot), TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("precode slot page not writable"));
            Mock.Assert(() => _memory.WritePointer(Arg.AnyLong, Arg.AnyLong), Occurs.Never());
        });
    }

    // --- Apply: body ---

    [Test]
    public void Apply_Body_MakesWritableWritesThreeStepsInOrderDisposesThenFlushes()
    {
        RecordAllCalls();

        var result = _writer.Apply(DistroApiEntryShape.Body(Body), TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Assert.That(_calls, Is.EqualTo(new[]
            {
                "read", "makeWritable", "write@0", "write@2", "write@0", "dispose", "flush"
            }));
        });
    }

    [Test]
    public void Apply_Body_WriteThrows_RestoresProtectionAndReturnsReason()
    {
        var handle = Mock.Create<IDisposable>();
        var disposed = false;
        Mock.Arrange(() => handle.Dispose()).DoInstead(() => disposed = true);
        Mock.Arrange(() => _memory.Read(Body, Arg.AnyInt)).Returns(new byte[DistroApiRedirectGates.X64JumpLength]);
        Mock.Arrange(() => _memory.MakeWritable(Body, Arg.AnyInt)).Returns(handle);
        Mock.Arrange(() => _memory.Write(Body, Arg.IsAny<byte[]>())).Throws(new InvalidOperationException("boom"));

        var result = _writer.Apply(DistroApiEntryShape.Body(Body), TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(result, Does.StartWith("body write failed after 0 of 3 steps"));
            Assert.That(disposed, Is.True, "the using block must restore protection even when a write throws");
        });
    }

    [Test]
    public void Apply_Body_MakeWritableThrows_ReturnsReasonAndDoesNotWrite()
    {
        Mock.Arrange(() => _memory.Read(Body, Arg.AnyInt)).Returns(new byte[DistroApiRedirectGates.X64JumpLength]);
        Mock.Arrange(() => _memory.MakeWritable(Body, Arg.AnyInt)).Throws(new InvalidOperationException("no"));

        var result = _writer.Apply(DistroApiEntryShape.Body(Body), TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(result, Does.StartWith("could not make the stub body writable"));
            Mock.Assert(() => _memory.Write(Arg.AnyLong, Arg.IsAny<byte[]>()), Occurs.Never());
        });
    }

    [Test]
    public void Apply_Body_SecondWriteThrows_RestoresOriginalFirstTwoBytes()
    {
        var calls = new List<string>();
        var handle = Mock.Create<IDisposable>();
        var original = new byte[DistroApiRedirectGates.X64JumpLength];
        original[0] = 0x55;
        original[1] = 0x48; // the FW x64 prologue's first two bytes
        Mock.Arrange(() => _memory.Read(Body, Arg.AnyInt)).Returns(original);
        Mock.Arrange(() => _memory.MakeWritable(Body, Arg.AnyInt)).Returns(handle);
        Mock.Arrange(() => _memory.Write(Body + 2, Arg.IsAny<byte[]>())).Throws(new InvalidOperationException("boom"));
        Mock.Arrange(() => _memory.Write(Body, Arg.IsAny<byte[]>()))
            .DoInstead((long a, byte[] b) => calls.Add("write@0:" + b[0].ToString("X2") + b[1].ToString("X2")));

        var result = _writer.Apply(DistroApiEntryShape.Body(Body), TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(result, Does.StartWith("body write failed after 1 of 3 steps"));
            // step 1 wrote the self-loop EB FE; recovery put the original 55 48 back.
            Assert.That(calls, Is.EqualTo(new[] { "write@0:EBFE", "write@0:5548" }));
        });
    }

    [Test]
    public void Apply_Body_ThirdWriteThrows_FinishesWithHead()
    {
        var writes = new List<string>();
        var handle = Mock.Create<IDisposable>();
        Mock.Arrange(() => _memory.Read(Body, Arg.AnyInt)).Returns(new byte[DistroApiRedirectGates.X64JumpLength]);
        Mock.Arrange(() => _memory.MakeWritable(Body, Arg.AnyInt)).Returns(handle);
        var n = 0;
        Mock.Arrange(() => _memory.Write(Arg.AnyLong, Arg.IsAny<byte[]>())).DoInstead((long a, byte[] b) =>
        {
            n++;
            if (n == 3)
            {
                throw new InvalidOperationException("boom");
            }

            writes.Add("write@" + (a - Body));
        });

        var result = _writer.Apply(DistroApiEntryShape.Body(Body), TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(result, Does.StartWith("body write failed after 2 of 3 steps"));
            // step0 @0, step1 @2 land; step2 @0 (the head) throws; recovery rewrites the head @0.
            Assert.That(writes, Is.EqualTo(new[] { "write@0", "write@2", "write@0" }));
        });
    }

    // --- Apply: no recognised shape ---

    [Test]
    public void Apply_KindNone_ReturnsReason_NoMemoryCall()
    {
        var result = _writer.Apply(DistroApiEntryShape.Rejected("why"), TwinEntry, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("no recognised entry shape"));
            Mock.Assert(() => _memory.Read(Arg.AnyLong, Arg.AnyInt), Occurs.Never());
            Mock.Assert(() => _memory.MakeWritable(Arg.AnyLong, Arg.AnyInt), Occurs.Never());
        });
    }

    [Test]
    public void WriteStep_Ctor_SetsOffsetAndBytes()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var step = new DistroApiWriteStep(7, bytes);

        Assert.Multiple(() =>
        {
            Assert.That(step.Offset, Is.EqualTo(7));
            Assert.That(step.Bytes, Is.SameAs(bytes));
        });
    }

    private void RecordAllCalls()
    {
        var handle = Mock.Create<IDisposable>();
        Mock.Arrange(() => handle.Dispose()).DoInstead(() => _calls.Add("dispose"));
        Mock.Arrange(() => _memory.Read(Arg.AnyLong, Arg.AnyInt)).DoInstead(() => _calls.Add("read")).Returns(new byte[DistroApiRedirectGates.X64JumpLength]);
        Mock.Arrange(() => _memory.MakeWritable(Arg.AnyLong, Arg.AnyInt)).DoInstead(() => _calls.Add("makeWritable")).Returns(handle);
        Mock.Arrange(() => _memory.Write(Arg.AnyLong, Arg.IsAny<byte[]>()))
            .DoInstead((long address, byte[] bytes) => _calls.Add("write@" + (address - Body)));
        Mock.Arrange(() => _memory.FlushInstructionCache(Arg.AnyLong, Arg.AnyInt)).DoInstead(() => _calls.Add("flush"));
    }

    private static byte[] Reassemble(DistroApiWriteStep[] steps)
    {
        // Final body = head (step 3) over offset 0, tail (step 2) at offset 2.
        var head = steps[2].Bytes;
        var tail = steps[1].Bytes;
        var jump = new byte[head.Length + tail.Length];
        Array.Copy(head, 0, jump, 0, head.Length);
        Array.Copy(tail, 0, jump, head.Length, tail.Length);
        return jump;
    }
}
