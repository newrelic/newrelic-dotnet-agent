// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Decides, for one <c>NewRelic.Api.Agent.NewRelic</c> stub, whether the distro may redirect it to its Core
/// <c>AgentApi</c> twin. A redirect replaces how the stub is entered, so it is only safe when we know exactly what
/// the runtime produced for that stub. Every gate below must pass; the first one that fails leaves the stub
/// untouched (it runs as it does without an agent, <c>Trace.WriteLine</c> included) and returns the reason, which
/// the caller logs at Warn and counts in a supportability metric. A failed gate never throws and never patches part
/// of a stub.
///
/// Gates, in order:
/// <list type="number">
/// <item><b>Attributes.</b> The stub has both <c>NoInlining</c> and <c>NoOptimization</c>. Without
/// <c>NoInlining</c> a caller may have the stub's body inlined, which a redirect cannot reach. Without
/// <c>NoOptimization</c> CoreCLR may tier-compile the stub later and replace the code we redirected. API versions
/// that shipped without the attribute (e.g. <c>SetTransactionUri</c>) fail here and stay plain stubs.</item>
/// <item><b>Code sharing.</b> On .NET Framework the API assembly is not domain-neutral (loaded from the GAC or
/// shared across AppDomains). Shared code would send every domain into one domain's Core.</item>
/// <item><b>Platform.</b> The running runtime and process architecture are ones we have proven: x64 on .NET and
/// .NET Framework, x86 on .NET Framework. Anything else (arm64, x86 on .NET, unknown) is not supported yet.</item>
/// <item><b>Entry shape.</b> The stub's entry point, read after <c>RuntimeHelpers.PrepareMethod</c>, matches a
/// shape we recognise for that runtime and architecture: on .NET the runtime's indirection stub with its target
/// slot; on .NET Framework the JIT-compiled body with a known prologue. We match strictly: an unrecognised
/// shape (new runtime version, ReadyToRun or NGEN variant, another tool's hook already in place) is a skip, not a
/// guess.</item>
/// <item><b>Write safety.</b> The write we would make can be done without a caller ever seeing a half-written
/// entry: on .NET the slot is pointer-aligned so one atomic store repoints it; on .NET Framework the body is long
/// enough for the jump and the write order keeps every intermediate state runnable.</item>
/// </list>
///
/// These methods only read; they decide and return the reason (null = pass). Applying the redirect is a separate
/// step that runs only on a pass. The byte-level recognisers are pure functions over a copy of the entry bytes, so
/// unit tests cover each accepted shape and each rejection without touching live code.
/// </summary>
public static class DistroApiRedirectGates
{
    public const int EntryBytesNeeded = 16;
    public const int X64JumpLength = 12;  // mov rax,imm64; jmp rax
    public const int X86JumpLength = 7;   // mov eax,imm32; jmp eax

    // GATE 1
    public static string CheckAttributes(MethodInfo stub)
    {
        const MethodImplAttributes required = MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization;

        var flags = stub.MethodImplementationFlags;
        if ((flags & required) == required)
        {
            return null;
        }

        var missing = new List<string>(2);
        if ((flags & MethodImplAttributes.NoInlining) == 0)
        {
            missing.Add(nameof(MethodImplAttributes.NoInlining));
        }

        if ((flags & MethodImplAttributes.NoOptimization) == 0)
        {
            missing.Add(nameof(MethodImplAttributes.NoOptimization));
        }

        return "missing MethodImpl " + string.Join(" | ", missing);
    }

    // GATE 2
    public static string CheckCodeSharing(Assembly apiAssembly)
    {
#if NETFRAMEWORK
        if (apiAssembly.GlobalAssemblyCache)
        {
            return "API assembly loaded from the GAC (may be domain-neutral)";
        }

        if (AppDomain.CurrentDomain.SetupInformation.LoaderOptimization == LoaderOptimization.MultiDomain)
        {
            return "LoaderOptimization.MultiDomain (all assemblies domain-neutral)";
        }
#endif
        return null;
    }

    // GATE 3
    public static string CheckPlatform(bool isNetFramework, Architecture processArchitecture)
    {
        switch (processArchitecture)
        {
            case Architecture.X64:
                return null;
            case Architecture.X86:
                return isNetFramework ? null : "x86 on .NET is not supported yet";
            default:
                return processArchitecture + " is not supported yet";
        }
    }

    public static string CheckPlatform() =>
        CheckPlatform(
            RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal),
            RuntimeInformation.ProcessArchitecture);

    // GATE 4
    // Pure: 'entry' is a copy of the first bytes at 'entryAddress' (at least EntryBytesNeeded).
    public static DistroApiEntryShape CheckEntryShape(byte[] entry, long entryAddress, bool isNetFramework, Architecture architecture)
    {
        if (entry == null || entry.Length < EntryBytesNeeded)
        {
            return DistroApiEntryShape.Rejected("entry bytes unavailable");
        }

        if (!isNetFramework)
        {
            // .NET x64 FixupPrecode: jmp [rip+disp32]; mov r10,[rip+disp32]; jmp [rip+disp32]
            if (architecture == Architecture.X64
                && entry[0] == 0xFF && entry[1] == 0x25
                && entry[6] == 0x4C && entry[7] == 0x8B && entry[8] == 0x15
                && entry[13] == 0xFF && entry[14] == 0x25)
            {
                var disp = BitConverter.ToInt32(entry, 2);
                return DistroApiEntryShape.Slot(entryAddress + 6 + disp);
            }

            return DistroApiEntryShape.Rejected("unrecognised .NET entry: " + Hex(entry, 16));
        }

        // .NET Framework: a frame-pointer prologue. push rbp/ebp, then zero or more saved registers, then the stack
        // adjustment. Real API stubs vary (e.g. "55 48 83 EC .." and "55 57 48 83 EC .."), so recognise the family,
        // not one fixed sequence. Methods with a try/catch (every API stub) always set up an rbp/ebp frame.
        if (IsFrameworkFramePrologue(entry, architecture))
        {
            return DistroApiEntryShape.Body(entryAddress);
        }

        return DistroApiEntryShape.Rejected("unrecognised .NET Framework entry: " + Hex(entry, 16));
    }

    // True when 'entry' begins a standard .NET Framework frame-pointer prologue: push rbp/ebp (0x55), then any run of
    // register pushes (0x50-0x57, optionally REX.B-prefixed 0x41 on x64), then the stack set-up: x64 "48 83 EC"/
    // "48 81 EC" (sub rsp,imm) or "48 8D 6C 24" (lea rbp,[rsp+imm]); x86 "8B EC" (mov ebp,esp) or "83 EC" (sub esp,imm).
    private static bool IsFrameworkFramePrologue(byte[] entry, Architecture architecture)
    {
        if (entry[0] != 0x55)
        {
            return false;
        }

        var i = 1;
        while (i < entry.Length - 3)
        {
            var b = entry[i];
            if (architecture == Architecture.X64 && b == 0x41 && i + 1 < entry.Length && entry[i + 1] >= 0x50 && entry[i + 1] <= 0x57)
            {
                i += 2; // REX.B push r8-r15
                continue;
            }

            if (b >= 0x50 && b <= 0x57)
            {
                i += 1; // push rax-rdi / eax-edi
                continue;
            }

            break;
        }

        if (i > entry.Length - 3)
        {
            return false;
        }

        if (architecture == Architecture.X64)
        {
            // The standard REX.W rbp-frame set-ups: sub rsp,imm8 (83 EC) / sub rsp,imm32 (81 EC) /
            // mov rbp,rsp (8B EC) / lea rbp,[rsp+disp8] (8D 6C) / lea rbp,[rsp+disp32] (8D AC).
            return entry[i] == 0x48 && ((entry[i + 1] == 0x83 && entry[i + 2] == 0xEC)
                || (entry[i + 1] == 0x81 && entry[i + 2] == 0xEC)
                || (entry[i + 1] == 0x8B && entry[i + 2] == 0xEC)
                || (entry[i + 1] == 0x8D && entry[i + 2] == 0x6C)
                || (entry[i + 1] == 0x8D && entry[i + 2] == 0xAC));
        }

        // x86: mov ebp,esp / sub esp,imm
        return (entry[i] == 0x8B && entry[i + 1] == 0xEC) || (entry[i] == 0x83 && entry[i + 1] == 0xEC);
    }

    private static string Hex(byte[] bytes, int count)
    {
        var n = Math.Min(count, bytes.Length);
        var sb = new StringBuilder(n * 3);
        for (var i = 0; i < n; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(bytes[i].ToString("X2"));
        }

        return sb.ToString();
    }

    // GATE 5
    // Pure. 'shape' is gate 4's result for this stub. 'slotValue' is the slot's current contents (PrecodeSlot only).
    // The redirect only ever targets our own API stubs, whose JIT body (a try/catch around Trace.WriteLine) is always
    // far longer than the 12-byte jump, so there is no native-size gate here: .NET exposes no native method length,
    // and the IL size is not a usable proxy (every stub is ~11 IL bytes but tens of native bytes).
    public static string CheckWriteSafety(DistroApiEntryShape shape, long entryAddress, long slotValue, Architecture architecture)
    {
        switch (shape.Kind)
        {
            case DistroApiEntryKind.PrecodeSlot:
                // One aligned pointer-size store is atomic: callers see the old target or the new one, never a mix.
                if ((shape.Target & (IntPtr.Size - 1)) != 0)
                {
                    return "precode slot not pointer-aligned";
                }

                // Still pointing at the precode's own fixup path means the stub was not prepared; the runtime would
                // overwrite our target when it finishes preparing it.
                if (slotValue == entryAddress + 6)
                {
                    return "precode slot not yet resolved to compiled code";
                }

                return null;

            case DistroApiEntryKind.JitBody:
                // Safe order (writer): 1) 2-byte self-loop at the entry, 2) jump tail, 3) jump head over the
                // self-loop. A thread entering mid-write spins on step 1 until step 3 lands. Steps 1 and 3 are a
                // 2-byte store that must be atomic: an even address never straddles an 8-byte boundary, so the odd
                // check is the whole condition.
                if ((shape.Target & 1) != 0)
                {
                    return "body entry alignment does not allow an atomic 2-byte write";
                }

                return null;

            default:
                return "no recognised entry shape";
        }
    }
}
