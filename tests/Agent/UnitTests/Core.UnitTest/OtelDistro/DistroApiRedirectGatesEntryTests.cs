// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

// Gate 4 (entry-shape recognition) and gate 5 (write safety). Byte patterns are the ones the throwaway check observed
// (RESULTS.md): .NET x64 FixupPrecode, .NET Framework x64/x86 JIT prologues.
[TestFixture]
public class DistroApiRedirectGatesEntryTests
{
    // --- Gate 4: CheckEntryShape ---

    [Test]
    public void CheckEntryShape_NetX64Precode_ReturnsSlotAtResolvedDisplacement()
    {
        // FF 25 <disp32> ... 4C 8B 15 ... FF 25 : jmp [rip+disp]; mov r10,[rip+...]; jmp [rip+...]
        const long entryAddress = 0x1000;
        var entry = Entry();
        entry[0] = 0xFF;
        entry[1] = 0x25;
        entry[2] = 0xFA;
        entry[3] = 0x3F; // disp32 = 0x00003FFA
        entry[6] = 0x4C;
        entry[7] = 0x8B;
        entry[8] = 0x15;
        entry[13] = 0xFF;
        entry[14] = 0x25;

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, entryAddress, isNetFramework: false, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.PrecodeSlot));
            Assert.That(shape.Target, Is.EqualTo(entryAddress + 6 + 0x3FFA));
            Assert.That(shape.Reason, Is.Null);
        });
    }

    [Test]
    public void CheckEntryShape_NetX64NotPrecode_RejectedWithHex()
    {
        var shape = DistroApiRedirectGates.CheckEntryShape(Entry(), 0x1000, isNetFramework: false, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
            Assert.That(shape.Reason, Does.StartWith("unrecognised .NET entry: 00 00"));
        });
    }

    [Test]
    public void CheckEntryShape_NetX86_Rejected()
    {
        // The .NET branch only recognises X64; x86-on-.NET (gate 3 already rejects it) is not a precode we know.
        var shape = DistroApiRedirectGates.CheckEntryShape(Entry(), 0x1000, isNetFramework: false, Architecture.X86);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
    }

    [Test]
    public void CheckEntryShape_FrameworkX64Prologue_ReturnsBodyAtEntry()
    {
        const long entryAddress = 0x2000;
        var entry = Entry(); // push rbp; sub rsp,imm8
        entry[0] = 0x55;
        entry[1] = 0x48;
        entry[2] = 0x83;
        entry[3] = 0xEC;

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, entryAddress, isNetFramework: true, Architecture.X64);

        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.JitBody));
            Assert.That(shape.Target, Is.EqualTo(entryAddress));
            Assert.That(shape.Reason, Is.Null);
        });
    }

    // The real NR API stubs on FW x64: push rbp; push rdi; sub rsp,imm8 (observed "55 57 48 83 EC 48 ..").
    [Test]
    public void CheckEntryShape_FrameworkX64PrologueWithSavedRegister_ReturnsBody()
    {
        var entry = Entry();
        new byte[] { 0x55, 0x57, 0x48, 0x83, 0xEC, 0x48 }.CopyTo(entry, 0);

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x2000, isNetFramework: true, Architecture.X64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.JitBody));
    }

    [Test]
    public void CheckEntryShape_FrameworkX64PrologueRexSavedRegisterAndLea_ReturnsBody()
    {
        var entry = Entry(); // push rbp; push r13; lea rbp,[rsp+disp]
        new byte[] { 0x55, 0x41, 0x55, 0x48, 0x8D, 0x6C, 0x24, 0x50 }.CopyTo(entry, 0);

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x2000, isNetFramework: true, Architecture.X64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.JitBody));
    }

    // push rbp; mov rbp,rsp (observed on a real stub as "55 48 8B EC ..").
    [Test]
    public void CheckEntryShape_FrameworkX64MovRbpRsp_ReturnsBody()
    {
        var entry = Entry();
        new byte[] { 0x55, 0x48, 0x8B, 0xEC }.CopyTo(entry, 0);

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x2000, isNetFramework: true, Architecture.X64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.JitBody));
    }

    [Test]
    public void CheckEntryShape_FrameworkX64PushRbpButNoFrameSetup_Rejected()
    {
        var entry = Entry(); // push rbp then non-prologue bytes
        new byte[] { 0x55, 0x90, 0x90, 0x90, 0x90, 0x90 }.CopyTo(entry, 0);

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x2000, isNetFramework: true, Architecture.X64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
    }

    [Test]
    public void CheckEntryShape_FrameworkX86Prologue_ReturnsBodyAtEntry()
    {
        const long entryAddress = 0x3000;
        var entry = Entry(); // push ebp; mov ebp,esp
        entry[0] = 0x55;
        entry[1] = 0x8B;
        entry[2] = 0xEC;

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, entryAddress, isNetFramework: true, Architecture.X86);

        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.JitBody));
            Assert.That(shape.Target, Is.EqualTo(entryAddress));
        });
    }

    [Test]
    public void CheckEntryShape_FrameworkX64WrongPrologue_Rejected()
    {
        var shape = DistroApiRedirectGates.CheckEntryShape(Entry(), 0x2000, isNetFramework: true, Architecture.X64);

        Assert.That(shape.Reason, Does.StartWith("unrecognised .NET Framework entry:"));
    }

    [Test]
    public void CheckEntryShape_FrameworkX86WrongPrologue_Rejected()
    {
        var shape = DistroApiRedirectGates.CheckEntryShape(Entry(), 0x3000, isNetFramework: true, Architecture.X86);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
    }

    [Test]
    public void CheckEntryShape_Null_RejectedBytesUnavailable()
    {
        var shape = DistroApiRedirectGates.CheckEntryShape(null, 0x1000, isNetFramework: false, Architecture.X64);

        Assert.That(shape.Reason, Is.EqualTo("entry bytes unavailable"));
    }

    [Test]
    public void CheckEntryShape_TooShort_RejectedBytesUnavailable()
    {
        var shape = DistroApiRedirectGates.CheckEntryShape(new byte[DistroApiRedirectGates.EntryBytesNeeded - 1], 0x1000, isNetFramework: false, Architecture.X64);

        Assert.That(shape.Reason, Is.EqualTo("entry bytes unavailable"));
    }

    // --- Gate 5: CheckWriteSafety ---

    [Test]
    public void CheckWriteSafety_SlotAlignedAndResolved_ReturnsNull()
    {
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Slot(0x5000), 0x1000, slotValue: 0x9999, Architecture.X64);

        Assert.That(result, Is.Null);
    }

    [Test]
    public void CheckWriteSafety_SlotNotAligned_Rejected()
    {
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Slot(0x5001), 0x1000, slotValue: 0x9999, Architecture.X64);

        Assert.That(result, Is.EqualTo("precode slot not pointer-aligned"));
    }

    [Test]
    public void CheckWriteSafety_SlotStillPointingAtFixup_Rejected()
    {
        const long entryAddress = 0x1000;
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Slot(0x5000), entryAddress, slotValue: entryAddress + 6, Architecture.X64);

        Assert.That(result, Is.EqualTo("precode slot not yet resolved to compiled code"));
    }

    [Test]
    public void CheckWriteSafety_BodyBigEnoughAndAligned_ReturnsNull()
    {
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Body(0x2000), 0x2000, slotValue: 0, Architecture.X64);

        Assert.That(result, Is.Null);
    }

    [Test]
    public void CheckWriteSafety_BodyX86_ReturnsNull()
    {
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Body(0x2000), 0x2000, slotValue: 0, Architecture.X86);

        Assert.That(result, Is.Null);
    }

    [Test]
    public void CheckWriteSafety_BodyOddAddress_Rejected()
    {
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Body(0x2001), 0x2001, slotValue: 0, Architecture.X64);

        Assert.That(result, Is.EqualTo("body entry alignment does not allow an atomic 2-byte write"));
    }

    [Test]
    public void CheckWriteSafety_NoRecognisedShape_Rejected()
    {
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Rejected("x"), 0x1000, slotValue: 0, Architecture.X64);

        Assert.That(result, Is.EqualTo("no recognised entry shape"));
    }

    private static byte[] Entry() => new byte[DistroApiRedirectGates.EntryBytesNeeded];
}
