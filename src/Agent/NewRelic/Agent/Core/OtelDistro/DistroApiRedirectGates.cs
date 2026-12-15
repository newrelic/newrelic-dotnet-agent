// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>Outcome of gate 2: patch (with whether the copy is GAC'd but treated as per-domain) or refuse and why.</summary>
public enum DistroCodeSharingDecision
{
    Patch,
    PatchGacPerDomain,
    RefuseMultiDomain,
    RefuseMultiDomainHostGac,
    RefuseUnknownLoaderMode,
}

/// <summary>
/// Gate 2's live result: the decision, the raw <c>LoaderOptimization</c> the loading AppDomain reported, and the
/// effective loader mode (reported value or process-wide fallback) with its source, so the caller logs the same facts
/// in the refuse / breadcrumb line instead of re-reading live (which could drift).
/// </summary>
public readonly struct DistroCodeSharingResult
{
    public DistroCodeSharingResult(DistroCodeSharingDecision decision, LoaderOptimization domainReported, DistroLoaderModeFallback effective)
    {
        Decision = decision;
        DomainReported = domainReported;
        Effective = effective;
    }

    public DistroCodeSharingDecision Decision { get; }

    public LoaderOptimization DomainReported { get; }

    public DistroLoaderModeFallback Effective { get; }
}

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
/// <item><b>Code sharing (Revision 2, NR-636746).</b> On .NET Framework the API assembly must not be domain-neutral
/// (shared across AppDomains), since shared code would send every domain into one domain's Core. Decided from the
/// AppDomain's <b>effective</b> loader optimization and the GAC flag. The effective mode is the loading domain's own
/// <c>LoaderOptimization</c> when it set an explicit one (1/2/3); otherwise, for a domain reporting
/// <c>NotSpecified</c>, the process-wide fallback resolved by <see cref="DistroLoaderModeResolver"/> (env &gt;
/// registry &gt; entry-exe <c>[LoaderOptimization]</c> &gt; <c>SingleDomain</c>). Given the effective mode:
/// <c>MultiDomain</c> refuses (every assembly domain-neutral); <c>MultiDomainHost</c> refuses a GAC'd copy and patches
/// a non-GAC copy (only GAC assemblies are domain-neutral); <c>SingleDomain</c> patches, logging a breadcrumb when the
/// copy is GAC'd (e.g. IIS, per-domain even when GAC'd); <c>Unknown</c> refuses (fail closed). Documented gaps, not
/// handled: native CLR hosts passing <c>STARTUP_LOADER_OPTIMIZATION_*</c> through the hosting API (invisible, resolve
/// as <c>Unknown</c> when their domains report <c>NotSpecified</c>); the unproven HKCU-vs-HKLM registry precedence
/// (the more-sharing value wins, failing closed); and other unprobed CLR config sources (e.g. app-config
/// <c>&lt;runtime&gt;</c> knobs). See Jira NR-636746.</item>
/// <item><b>Platform.</b> The running runtime and process architecture are ones we support: x64 and arm64 on .NET,
/// x64 and x86 on .NET Framework. Anything else (arm64 on .NET Framework, x86 on .NET, 32-bit Arm, unknown) is not
/// supported yet.</item>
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

    // Offset from a FixupPrecode's entry to its own fixup path. While the precode is unresolved its Target slot holds
    // this address (dotnet/runtime src/coreclr/vm/precode.h FixupPrecode::FixupCodeOffset, per-architecture); gate 5
    // rejects a slot still pointing there. x64 = 6, arm64 = 8 (both constant across .NET 8/9/10).
    public const int X64FixupCodeOffset = 6;
    public const int Arm64FixupCodeOffset = 8;

    // AArch64 encodings used to recognise the arm64 FixupPrecode (one 32-bit little-endian word per instruction).
    private const uint Arm64LdrLiteral64Mask = 0xFF000000u; // LDR (literal), 64-bit GPR: top byte 0x58
    private const uint Arm64LdrLiteral64Value = 0x58000000u;
    private const uint Arm64BranchToRegisterMask = 0xFFFFFC1Fu; // BR Xn: 0xD61F0000 with Rn in bits 9..5
    private const uint Arm64BranchToRegisterValue = 0xD61F0000u;
    private const uint Arm64DmbIshld = 0xD50339BFu; // dmb ishld (the .NET 10 fixup-path barrier)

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
    /// <summary>
    /// Pure decision (Revision 2, NR-636746): resolve the effective loader mode from the loading domain's reported
    /// <c>LoaderOptimization</c> and the process-wide <paramref name="fallback"/>, then map it with the GAC flag.
    /// </summary>
    public static DistroCodeSharingDecision CheckCodeSharing(bool isGac, LoaderOptimization domainReported, DistroLoaderModeFallback fallback) =>
        DecideFromEffective(isGac, DistroLoaderModeResolver.ResolveEffective(domainReported, fallback).Mode);

    /// <summary>
    /// Maps an already-resolved effective loader mode and the GAC flag to a decision. <c>MultiDomain</c> shares every
    /// assembly across AppDomains: refuse. <c>MultiDomainHost</c> shares only GAC assemblies: a GAC'd copy is refused,
    /// a non-GAC copy is per-domain and patched. <c>SingleDomain</c> is per-domain even when GAC'd (e.g. IIS): patch,
    /// with a distinct value on the GAC path so the caller logs a breadcrumb. <c>Unknown</c> (the process mode could
    /// not be determined) fails closed: refuse.
    /// </summary>
    public static DistroCodeSharingDecision DecideFromEffective(bool isGac, DistroLoaderMode mode)
    {
        switch (mode)
        {
            case DistroLoaderMode.MultiDomain:
                return DistroCodeSharingDecision.RefuseMultiDomain;
            case DistroLoaderMode.MultiDomainHost:
                return isGac ? DistroCodeSharingDecision.RefuseMultiDomainHostGac : DistroCodeSharingDecision.Patch;
            case DistroLoaderMode.SingleDomain:
                return isGac ? DistroCodeSharingDecision.PatchGacPerDomain : DistroCodeSharingDecision.Patch;
            default:
                return DistroCodeSharingDecision.RefuseUnknownLoaderMode;
        }
    }

    /// <summary>
    /// Live wrapper (.NET Framework only; .NET has neither a GAC nor domain-neutral code, so it always patches): reads
    /// the API assembly's GAC flag and the current AppDomain's reported <c>LoaderOptimization</c>, resolves the
    /// effective mode against the process-wide fallback (<see cref="DistroLoaderModeResolver"/>'s cached
    /// <c>ProcessFallback</c>, resolved once per AppDomain), applies the decision, and returns it with the reported
    /// value and effective mode so the caller
    /// logs the same facts in the refuse / breadcrumb line. Being in the GAC no longer refuses on its own: per-domain
    /// hosts such as IIS load a GAC'd copy once per AppDomain. KNOWN GAPS: see <see cref="DistroLoaderModeResolver"/>
    /// and Jira NR-636746.
    /// </summary>
    public static DistroCodeSharingResult CheckCodeSharing(Assembly apiAssembly)
    {
#if NETFRAMEWORK
        var domainReported = AppDomain.CurrentDomain.SetupInformation.LoaderOptimization;
        var effective = DistroLoaderModeResolver.ResolveEffective(domainReported, DistroLoaderModeResolver.ProcessFallback);
        var decision = DecideFromEffective(apiAssembly.GlobalAssemblyCache, effective.Mode);
        return new DistroCodeSharingResult(decision, domainReported, effective);
#else
        return new DistroCodeSharingResult(
            DistroCodeSharingDecision.Patch,
            LoaderOptimization.NotSpecified,
            new DistroLoaderModeFallback(DistroLoaderMode.SingleDomain, DistroLoaderModeSource.Default));
#endif
    }

    /// <summary>
    /// A readable name for a <c>LoaderOptimization</c> value for logs. The enum is not <c>[Flags]</c>, so a composite
    /// such as <c>SingleDomain | DisallowBindings</c> has no single name: print the domain mode (bits 0-1) and append
    /// <c>+DisallowBindings</c> when that bit (4) is set. The domain bits are named here, not via <c>ToString</c>:
    /// value 3 is both <c>MultiDomainHost</c> and the <c>[Obsolete]</c> <c>DomainMask</c>, and <c>ToString</c> would
    /// pick the latter.
    /// </summary>
    public static string DescribeLoaderOptimization(LoaderOptimization loaderOptimization)
    {
        string text;
        switch ((LoaderOptimization)((int)loaderOptimization & 3))
        {
            case LoaderOptimization.SingleDomain:
                text = nameof(LoaderOptimization.SingleDomain);
                break;
            case LoaderOptimization.MultiDomain:
                text = nameof(LoaderOptimization.MultiDomain);
                break;
            case LoaderOptimization.MultiDomainHost:
                text = nameof(LoaderOptimization.MultiDomainHost);
                break;
            default:
                text = nameof(LoaderOptimization.NotSpecified);
                break;
        }

        if (((int)loaderOptimization & 4) != 0)
        {
            text += "+DisallowBindings";
        }

        return text;
    }

    /// <summary>
    /// The refusal text for a refuse decision, naming the effective mode's source so a log reader knows where the mode
    /// came from; null for a decision that patches.
    /// </summary>
    public static string CodeSharingRefusalReason(DistroCodeSharingDecision decision, DistroLoaderModeFallback effective)
    {
        switch (decision)
        {
            case DistroCodeSharingDecision.RefuseMultiDomain:
                return "effective LoaderOptimization.MultiDomain from " + DescribeSource(effective.Source) + " (all assemblies domain-neutral)";
            case DistroCodeSharingDecision.RefuseMultiDomainHostGac:
                return "API assembly GAC'd under effective LoaderOptimization.MultiDomainHost from " + DescribeSource(effective.Source) + " (domain-neutral)";
            case DistroCodeSharingDecision.RefuseUnknownLoaderMode:
                return "the process loader-optimization mode could not be determined (" + DescribeSource(effective.Source) + ")";
            default:
                return null;
        }
    }

    /// <summary>A readable name for where an effective loader mode was read from, for the refuse / breadcrumb line.</summary>
    public static string DescribeSource(DistroLoaderModeSource source)
    {
        switch (source)
        {
            case DistroLoaderModeSource.AppDomain:
                return "the AppDomain's reported LoaderOptimization";
            case DistroLoaderModeSource.Env:
                return "the COMPlus_LoaderOptimization environment variable";
            case DistroLoaderModeSource.RegistryHkcu:
                return @"HKCU\SOFTWARE\Microsoft\.NETFramework\LoaderOptimization";
            case DistroLoaderModeSource.RegistryHklm:
                return @"HKLM\SOFTWARE\Microsoft\.NETFramework\LoaderOptimization";
            case DistroLoaderModeSource.MainAttribute:
                return "the entry assembly's [LoaderOptimization] attribute";
            case DistroLoaderModeSource.Default:
                return "no loader-optimization setting found (defaulted to SingleDomain)";
            default:
                return "an unrecognized loader-optimization setting";
        }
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
            case Architecture.Arm64:
                // .NET uses the same FixupPrecode indirection on arm64 as on x64, so the slot repoint applies. .NET
                // Framework does not run on arm64, and we have not proven anything there, so refuse it explicitly.
                return isNetFramework ? "Arm64 on .NET Framework is not supported yet" : null;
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

            if (architecture == Architecture.Arm64)
            {
                var arm64 = TryArm64FixupPrecode(entry, entryAddress);
                if (arm64 != null)
                {
                    return arm64;
                }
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

    // The .NET arm64 FixupPrecode (dotnet/runtime src/coreclr/vm/arm64/thunktemplates.S FixupPrecodeCode):
    //   ldr Xr, <Target slot>   PC-relative literal load of the target pointer into a register
    //   br  Xr                  branch to that register
    //   <fixup path>            ldr x12,<MethodDesc> on .NET 8/9, or dmb ishld on .NET 10
    // The second instruction being a branch (not a second literal load) is what tells a FixupPrecode apart from a
    // StubPrecode. The slot address is the first load's target, decoded from its signed word-scaled displacement, so
    // the OS page size (4K/16K/64K) is irrelevant. Returns a Slot shape on a match, or null so the caller rejects.
    private static DistroApiEntryShape TryArm64FixupPrecode(byte[] entry, long entryAddress)
    {
        var instruction0 = BitConverter.ToUInt32(entry, 0);
        var instruction1 = BitConverter.ToUInt32(entry, 4);
        var instruction2 = BitConverter.ToUInt32(entry, 8);

        // Instruction 0: literal load of the Target slot into register R.
        if (!TryDecodeArm64LdrLiteral64(instruction0, out var register, out var slotOffset))
        {
            return null;
        }

        // Instruction 1: branch to that same register R.
        if (!IsArm64BranchToRegister(instruction1, register))
        {
            return null;
        }

        // Instruction 2: the fixup path's first instruction. Accept either a literal load (.NET 8/9) or the dmb ishld
        // barrier (.NET 10); reject anything else.
        if (!TryDecodeArm64LdrLiteral64(instruction2, out _, out _) && instruction2 != Arm64DmbIshld)
        {
            return null;
        }

        return DistroApiEntryShape.Slot(entryAddress + slotOffset);
    }

    // AArch64 LDR (literal), 64-bit GPR. Decodes the destination register (Rt, bits 4..0) and the byte offset from
    // the instruction to the loaded pointer (imm19 at bits 23..5, signed, scaled by 4). Returns false for any other
    // instruction (StubPrecode's second load has a different Rt but the same opcode, so callers also check position).
    private static bool TryDecodeArm64LdrLiteral64(uint instruction, out int register, out long byteOffset)
    {
        register = (int)(instruction & 0x1Fu);
        byteOffset = 0;
        if ((instruction & Arm64LdrLiteral64Mask) != Arm64LdrLiteral64Value)
        {
            return false;
        }

        var imm19 = (int)((instruction >> 5) & 0x7FFFFu);
        if ((imm19 & 0x40000) != 0)
        {
            imm19 |= unchecked((int)0xFFF80000u); // sign-extend from bit 18
        }

        byteOffset = (long)imm19 * 4;
        return true;
    }

    // AArch64 BR Xn to a specific register.
    private static bool IsArm64BranchToRegister(uint instruction, int register) =>
        (instruction & Arm64BranchToRegisterMask) == Arm64BranchToRegisterValue
        && (int)((instruction >> 5) & 0x1Fu) == register;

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
                // overwrite our target when it finishes preparing it. The fixup path sits at a different offset per
                // architecture (x64 = 6, arm64 = 8).
                var fixupCodeOffset = architecture == Architecture.Arm64 ? Arm64FixupCodeOffset : X64FixupCodeOffset;
                if (slotValue == entryAddress + fixupCodeOffset)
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
