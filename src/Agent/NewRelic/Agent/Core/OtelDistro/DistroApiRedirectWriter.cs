// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Runtime.InteropServices;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Applies a redirect that the gates (<see cref="DistroApiRedirectGates"/>) already approved. Makes no decisions and
/// never calls the gates: it is told where to write (gate 4's <see cref="DistroApiEntryShape"/>) and where to jump
/// (the twin's entry), and does it through <see cref="IDistroNativeMemory"/>. Reference implementation:
/// <c>C:\dev\other\otel-distro-spike03\detour-check\DetourApp\Detour.cs</c>.
/// </summary>
public sealed class DistroApiRedirectWriter
{
    private readonly IDistroNativeMemory _memory;

    public DistroApiRedirectWriter(IDistroNativeMemory memory)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
    }

    /// <summary>
    /// Applies the redirect. Returns null when applied, else the reason (nothing, or nothing harmful, was written).
    /// Never throws. PrecodeSlot: one pointer write after an <see cref="IDistroNativeMemory.IsWritable"/> check.
    /// JitBody: make writable, write the three steps of <see cref="PlanBodyWrite"/> in order, restore, flush.
    /// </summary>
    public string Apply(DistroApiEntryShape shape, long twinEntry, Architecture architecture)
    {
        try
        {
            switch (shape.Kind)
            {
                case DistroApiEntryKind.PrecodeSlot:
                    return ApplySlot(shape.Target, twinEntry);
                case DistroApiEntryKind.JitBody:
                    return ApplyBody(shape.Target, twinEntry, architecture);
                default:
                    return "no recognised entry shape";
            }
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    // .NET: repoint the precode's slot. One aligned pointer store (gate 5), on a page that must already be writable:
    // a write to a read-only page would crash the process, not throw.
    private string ApplySlot(long slot, long twinEntry)
    {
        if (!_memory.IsWritable(slot, IntPtr.Size))
        {
            return "precode slot page not writable";
        }

        _memory.WritePointer(slot, twinEntry);
        return null;
    }

    // .NET Framework: overwrite the body entry with the jump, in PlanBodyWrite's order.
    private string ApplyBody(long body, long twinEntry, Architecture architecture)
    {
        var steps = PlanBodyWrite(twinEntry, architecture);
        var length = steps[1].Offset + steps[1].Bytes.Length;
        var original = _memory.Read(body, length);

        try
        {
            using (_memory.MakeWritable(body, length))
            {
                // Recovery runs inside this same writable window: a failed re-protect must never leave the EB FE
                // self-loop at the entry, which would hang every caller.
                var done = 0;
                try
                {
                    foreach (var step in steps)
                    {
                        _memory.Write(body + step.Offset, step.Bytes);
                        done++;
                    }
                }
                catch (Exception ex)
                {
                    Recover(body, steps, original, done);
                    return "body write failed after " + done + " of 3 steps: " + ex.GetType().Name + ": " + ex.Message;
                }
            }
        }
        catch (Exception ex)
        {
            // MakeWritable failed: nothing was written, the entry is untouched.
            return "could not make the stub body writable: " + ex.GetType().Name + ": " + ex.Message;
        }

        _memory.FlushInstructionCache(body, length);
        return null;
    }

    // Called inside the writable window to leave the entry runnable after a failed body write. 0 done: nothing was
    // written. 1 done: only the self-loop landed, so put the original first 2 bytes back. 2 done: the tail is the
    // jump's, so finish with the head (the old prologue cannot run over a new tail). No MakeWritable here: the window
    // is still open, so recovery cannot be blocked by a protection change.
    private void Recover(long body, DistroApiWriteStep[] steps, byte[] original, int done)
    {
        try
        {
            if (done == 1)
            {
                _memory.Write(body, new[] { original[0], original[1] });
            }
            else if (done == 2)
            {
                _memory.Write(body + steps[2].Offset, steps[2].Bytes);
            }

            _memory.FlushInstructionCache(body, original.Length);
        }
        catch (Exception)
        {
            // Nothing more can be done safely; the caller logs the original failure.
        }
    }

    /// <summary>
    /// Pure. The three ordered body writes described in gate 5's comment: 1) 2-byte self-loop at offset 0,
    /// 2) the jump's tail at offset 2, 3) the jump's first 2 bytes at offset 0.
    /// </summary>
    public static DistroApiWriteStep[] PlanBodyWrite(long twinEntry, Architecture architecture)
    {
        var jump = BuildJump(twinEntry, architecture);

        // 1) Self-loop: "jmp -2" (EB FE). A thread entering the body from here on spins in place until step 3.
        var selfLoop = new byte[] { 0xEB, 0xFE };

        // 2) Everything after the first 2 bytes. Nothing can execute these bytes yet: entry is parked on step 1.
        var tail = new byte[jump.Length - 2];
        Array.Copy(jump, 2, tail, 0, tail.Length);

        // 3) The jump's first 2 bytes over the self-loop, one 2-byte store. The spinning thread now runs the full jump.
        var head = new byte[] { jump[0], jump[1] };

        return new[]
        {
            new DistroApiWriteStep(0, selfLoop),
            new DistroApiWriteStep(2, tail),
            new DistroApiWriteStep(0, head)
        };
    }

    // Absolute jump to 'target'. Identical stub and twin signatures make a plain jump correct: same args in, same
    // return out.
    private static byte[] BuildJump(long target, Architecture architecture)
    {
        if (architecture == Architecture.X64)
        {
            // mov rax, imm64 ; jmp rax
            var b = new byte[DistroApiRedirectGates.X64JumpLength];
            b[0] = 0x48;
            b[1] = 0xB8;
            BitConverter.GetBytes(target).CopyTo(b, 2);
            b[10] = 0xFF;
            b[11] = 0xE0;
            return b;
        }

        if (architecture == Architecture.X86)
        {
            // mov eax, imm32 ; jmp eax
            var b = new byte[DistroApiRedirectGates.X86JumpLength];
            b[0] = 0xB8;
            BitConverter.GetBytes((int)target).CopyTo(b, 1);
            b[5] = 0xFF;
            b[6] = 0xE0;
            return b;
        }

        throw new PlatformNotSupportedException("No jump encoding for " + architecture);
    }
}

/// <summary>One write of <see cref="DistroApiRedirectWriter.PlanBodyWrite"/>: bytes at an offset from the body start.</summary>
public sealed class DistroApiWriteStep
{
    public DistroApiWriteStep(int offset, byte[] bytes)
    {
        Offset = offset;
        Bytes = bytes;
    }

    public int Offset { get; }

    public byte[] Bytes { get; }
}
