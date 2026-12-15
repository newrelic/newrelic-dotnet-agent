// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

// Gate 4 (entry-shape recognition) and gate 5 (write safety). .NET x64 / arm64 FixupPrecode and .NET Framework x64/x86
// JIT prologues. x64 and x86 byte patterns are the ones the throwaway check observed (RESULTS.md); the arm64
// FixupPrecode shape is from dotnet/runtime src/coreclr/vm/arm64/thunktemplates.S, verified for .NET 8/9/10.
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

    // --- Gate 4: CheckEntryShape, .NET arm64 FixupPrecode ---

    // ldr x11,<slot>; br x11; ldr x12,<MethodDesc> (the .NET 8/9 fixup path). Slot resolves to a positive displacement.
    [Test]
    public void CheckEntryShape_NetArm64Precode_PositiveDisplacement_ReturnsSlot()
    {
        const long entryAddress = 0x4000;
        const int displacement = 0x8000;
        var entry = BuildArm64FixupPrecode(register: 11, slotDisplacement: displacement, thirdInstruction: Arm64Ldr(12, 0x4000));

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, entryAddress, isNetFramework: false, Architecture.Arm64);

        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.PrecodeSlot));
            Assert.That(shape.Target, Is.EqualTo(entryAddress + displacement));
            Assert.That(shape.Reason, Is.Null);
        });
    }

    // A literal load can reach backwards: the slot sits before the code. Proves the signed displacement decode.
    [Test]
    public void CheckEntryShape_NetArm64Precode_NegativeDisplacement_ReturnsSlot()
    {
        const long entryAddress = 0x100000;
        const int displacement = -0x8000;
        var entry = BuildArm64FixupPrecode(register: 11, slotDisplacement: displacement, thirdInstruction: Arm64Ldr(12, 0x4000));

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, entryAddress, isNetFramework: false, Architecture.Arm64);

        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.PrecodeSlot));
            Assert.That(shape.Target, Is.EqualTo(entryAddress + displacement));
        });
    }

    // .NET 10 inserts a dmb ishld barrier as the fixup path's first instruction instead of the MethodDesc load.
    [Test]
    public void CheckEntryShape_NetArm64Precode_DmbIshldFixupPath_ReturnsSlot()
    {
        const long entryAddress = 0x4000;
        const int displacement = 0x8000;
        var entry = BuildArm64FixupPrecode(register: 11, slotDisplacement: displacement, thirdInstruction: Arm64DmbIshld);

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, entryAddress, isNetFramework: false, Architecture.Arm64);

        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.PrecodeSlot));
            Assert.That(shape.Target, Is.EqualTo(entryAddress + displacement));
        });
    }

    // The register the literal loads and the branch targets can be any GPR, as long as they agree.
    [Test]
    public void CheckEntryShape_NetArm64Precode_OtherRegister_ReturnsSlot()
    {
        const long entryAddress = 0x4000;
        const int displacement = 0x4000;
        var entry = BuildArm64FixupPrecode(register: 16, slotDisplacement: displacement, thirdInstruction: Arm64Ldr(12, 0x4000));

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, entryAddress, isNetFramework: false, Architecture.Arm64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.PrecodeSlot));
    }

    // StubPrecode: ldr x10,<Target>; ldr x12,<SecretParam>; br x10. The second instruction is a load, not a branch.
    [Test]
    public void CheckEntryShape_NetArm64StubPrecode_Rejected()
    {
        var entry = Entry();
        WriteWord(entry, 0, Arm64Ldr(10, 0x8000));
        WriteWord(entry, 4, Arm64Ldr(12, 0x8000));
        WriteWord(entry, 8, Arm64Br(10));

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x4000, isNetFramework: false, Architecture.Arm64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
    }

    // The branch must target the register the literal loaded; ldr x11 then br x10 is not a FixupPrecode.
    [Test]
    public void CheckEntryShape_NetArm64RegisterMismatch_Rejected()
    {
        var entry = Entry();
        WriteWord(entry, 0, Arm64Ldr(11, 0x8000));
        WriteWord(entry, 4, Arm64Br(10));
        WriteWord(entry, 8, Arm64Ldr(12, 0x8000));

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x4000, isNetFramework: false, Architecture.Arm64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
    }

    // A third instruction that is neither a literal load nor dmb ishld (here a nop) is rejected.
    [Test]
    public void CheckEntryShape_NetArm64WrongThirdInstruction_Rejected()
    {
        var entry = Entry();
        WriteWord(entry, 0, Arm64Ldr(11, 0x8000));
        WriteWord(entry, 4, Arm64Br(11));
        WriteWord(entry, 8, 0xD503201Fu); // nop

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x4000, isNetFramework: false, Architecture.Arm64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
    }

    [Test]
    public void CheckEntryShape_NetArm64AllZeros_Rejected()
    {
        var shape = DistroApiRedirectGates.CheckEntryShape(Entry(), 0x4000, isNetFramework: false, Architecture.Arm64);

        Assert.Multiple(() =>
        {
            Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
            Assert.That(shape.Reason, Does.StartWith("unrecognised .NET entry: 00 00"));
        });
    }

    // Cross-arch: the x64 FixupPrecode bytes are not a valid arm64 precode.
    [Test]
    public void CheckEntryShape_X64BytesOnArm64_Rejected()
    {
        var entry = Entry();
        entry[0] = 0xFF;
        entry[1] = 0x25;
        entry[6] = 0x4C;
        entry[7] = 0x8B;
        entry[8] = 0x15;
        entry[13] = 0xFF;
        entry[14] = 0x25;

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x4000, isNetFramework: false, Architecture.Arm64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
    }

    // Cross-arch: a genuine arm64 precode read under the X64 branch does not match the x64 byte pattern.
    [Test]
    public void CheckEntryShape_Arm64BytesOnX64_Rejected()
    {
        var entry = BuildArm64FixupPrecode(register: 11, slotDisplacement: 0x8000, thirdInstruction: Arm64Ldr(12, 0x4000));

        var shape = DistroApiRedirectGates.CheckEntryShape(entry, 0x4000, isNetFramework: false, Architecture.X64);

        Assert.That(shape.Kind, Is.EqualTo(DistroApiEntryKind.None));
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

    // --- Gate 5: CheckWriteSafety, arm64 ---

    [Test]
    public void CheckWriteSafety_Arm64SlotAlignedAndResolved_ReturnsNull()
    {
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Slot(0x5000), 0x4000, slotValue: 0x9999, Architecture.Arm64);

        Assert.That(result, Is.Null);
    }

    [Test]
    public void CheckWriteSafety_Arm64SlotNotAligned_Rejected()
    {
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Slot(0x5004), 0x4000, slotValue: 0x9999, Architecture.Arm64);

        Assert.That(result, Is.EqualTo("precode slot not pointer-aligned"));
    }

    // On arm64 the fixup path is at entry + 8, so a slot still holding that address means the stub is not resolved.
    [Test]
    public void CheckWriteSafety_Arm64SlotStillPointingAtFixup_Rejected()
    {
        const long entryAddress = 0x4000;
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Slot(0x5000), entryAddress,
            slotValue: entryAddress + DistroApiRedirectGates.Arm64FixupCodeOffset, Architecture.Arm64);

        Assert.That(result, Is.EqualTo("precode slot not yet resolved to compiled code"));
    }

    // The offset is arch-specific: the x64 fixup offset (6) is a resolved target on arm64, so it must not be rejected.
    [Test]
    public void CheckWriteSafety_Arm64SlotAtX64FixupOffset_NotRejected()
    {
        const long entryAddress = 0x4000;
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Slot(0x5000), entryAddress,
            slotValue: entryAddress + DistroApiRedirectGates.X64FixupCodeOffset, Architecture.Arm64);

        Assert.That(result, Is.Null);
    }

    // The converse: the arm64 fixup offset (8) is a resolved target on x64, so it must not be rejected there.
    [Test]
    public void CheckWriteSafety_X64SlotAtArm64FixupOffset_NotRejected()
    {
        const long entryAddress = 0x4000;
        var result = DistroApiRedirectGates.CheckWriteSafety(DistroApiEntryShape.Slot(0x5000), entryAddress,
            slotValue: entryAddress + DistroApiRedirectGates.Arm64FixupCodeOffset, Architecture.X64);

        Assert.That(result, Is.Null);
    }

    private static byte[] Entry() => new byte[DistroApiRedirectGates.EntryBytesNeeded];

    // Builds an arm64 FixupPrecode entry: ldr Xr,<slot>; br Xr; <fixup-path instruction>.
    private static byte[] BuildArm64FixupPrecode(int register, int slotDisplacement, uint thirdInstruction)
    {
        var entry = Entry();
        WriteWord(entry, 0, Arm64Ldr(register, slotDisplacement));
        WriteWord(entry, 4, Arm64Br(register));
        WriteWord(entry, 8, thirdInstruction);
        return entry;
    }

    // AArch64 LDR (literal), 64-bit GPR. byteDisplacement is word-scaled into imm19 (bits 23..5); Rt in bits 4..0.
    private static uint Arm64Ldr(int rt, int byteDisplacement)
    {
        var imm19 = (uint)((byteDisplacement / 4) & 0x7FFFF);
        return 0x58000000u | (imm19 << 5) | (uint)(rt & 0x1F);
    }

    // AArch64 BR Xn: 0xD61F0000 with the register in bits 9..5.
    private static uint Arm64Br(int rn) => 0xD61F0000u | ((uint)(rn & 0x1F) << 5);

    private const uint Arm64DmbIshld = 0xD50339BFu;

    private static void WriteWord(byte[] entry, int offset, uint word) => BitConverter.GetBytes(word).CopyTo(entry, offset);
}
