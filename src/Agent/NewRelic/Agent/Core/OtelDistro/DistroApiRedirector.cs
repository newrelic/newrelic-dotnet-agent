// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NewRelic.Agent.Extensions.Logging;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>Why a stub was not redirected; also the last segment of its supportability metric.</summary>
public enum DistroApiSkipReason
{
    NoTwin,
    Attributes,
    CodeSharing,
    Platform,
    EntryShape,
    WriteSafety,
    WriteFailed
}

/// <summary>
/// Distro mode: redirects each <c>NewRelic.Api.Agent.NewRelic</c> stub to its Core <c>AgentApi</c> twin when the API
/// assembly loads, so customer API calls behave as in agent mode and the stub body does not run. The one place that
/// decides, logs and counts: pairs stubs with twins (<see cref="DistroApiBinder"/>), asks the gates
/// (<see cref="DistroApiRedirectGates"/>) and, only on a pass, has <see cref="DistroApiRedirectWriter"/> apply it.
/// Created only after Core started (no agent = nothing patched). Every entry point catches everything.
/// </summary>
public sealed class DistroApiRedirector
{
    public const string KillSwitchVariable = "NEW_RELIC_OTEL_DISTRO_API_REDIRECT";
    public const string MetricPrefix = "Supportability/Dotnet/OtelDistro/Api/";
    public const string RedirectedMetricName = MetricPrefix + "Redirected";
    public const string DisabledMetricName = MetricPrefix + "Disabled";
    public const string SkippedMetricPrefix = MetricPrefix + "Skipped/";

    private readonly object _gate = new object();

    // Weak keys: a copy loaded into a collectible AssemblyLoadContext must still be able to unload.
    private readonly ConditionalWeakTable<Assembly, object> _seen = new ConditionalWeakTable<Assembly, object>();
    private readonly IDistroNativeMemory _memory;
    private readonly DistroApiRedirectWriter _writer;
    private readonly Type _twinType;
    private readonly bool _isNetFramework;
    private readonly Architecture _architecture;
    private readonly string _platformReason;
    private readonly Func<Assembly, DistroCodeSharingResult> _checkCodeSharing;

    public bool Enabled { get; }

    public DistroApiRedirector(IDistroEnvironmentVariables environment, IDistroNativeMemory memory, Type twinType)
        : this(environment, memory, twinType,
            RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal),
            RuntimeInformation.ProcessArchitecture)
    {
    }

    // Test seam: the runtime and architecture the gates are asked about.
    public DistroApiRedirector(IDistroEnvironmentVariables environment, IDistroNativeMemory memory, Type twinType, bool isNetFramework, Architecture architecture)
        : this(environment, memory, twinType, isNetFramework, architecture, null)
    {
    }

    // Test seam: also supplies the gate-2 code-sharing result, so the refuse / breadcrumb mapping is testable off
    // .NET Framework (where the live wrapper always returns Patch). Null uses the real gate.
    public DistroApiRedirector(IDistroEnvironmentVariables environment, IDistroNativeMemory memory, Type twinType, bool isNetFramework, Architecture architecture, Func<Assembly, DistroCodeSharingResult> checkCodeSharing)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _twinType = twinType ?? throw new ArgumentNullException(nameof(twinType));
        _writer = new DistroApiRedirectWriter(memory);
        _isNetFramework = isNetFramework;
        _architecture = architecture;
        _checkCodeSharing = checkCodeSharing ?? DistroApiRedirectGates.CheckCodeSharing;
        _platformReason = DistroApiRedirectGates.CheckPlatform(isNetFramework, architecture);

        Enabled = !IsKillSwitchOff(environment?.Get(KillSwitchVariable));
        if (!Enabled)
        {
            TryLog(() => Log.Info("OTel distro mode: agent API redirect disabled ({0}=false); API calls stay no-ops.", KillSwitchVariable));
            DistroConfigMetrics.Record(DisabledMetricName);
        }
    }

    /// <summary>Only a trimmed, case-insensitive <c>false</c> turns the redirect off.</summary>
    public static bool IsKillSwitchOff(string value) =>
        value != null && string.Equals(value.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// API copies already loaded when the distro starts (D6): their stubs may be running on other threads, so they are
    /// not patched; Warn once per copy. Later <see cref="OnAssemblyLoaded"/> calls for them are ignored.
    /// </summary>
    public void CheckAlreadyLoaded(IEnumerable<Assembly> loaded)
    {
        try
        {
            if (!Enabled || loaded == null)
            {
                return;
            }

            foreach (var assembly in loaded)
            {
                if (!IsApiAssembly(assembly) || !MarkSeen(assembly))
                {
                    continue;
                }

                // The API assembly is already loaded when the distro starts. Under IIS / .NET Framework this is the
                // common case (the app's bin assemblies load before the OTel plugin), so patch it like a later load
                // rather than skip: the slot store is atomic, the body write order is safe for threads entering the
                // stub, and this runs at distro start before the app serves requests. Redirect also re-runs the
                // InitializePublicAgent hand-off, since the class constructor already called the unpatched stub.
                var apiType = assembly.GetType(DistroApiBinder.ApiTypeName, false);
                if (apiType == null)
                {
                    continue;
                }

                TryLog(() => Log.Info("OTel distro mode: agent API {0} was already loaded at distro start; patching in place.", SafeVersion(assembly)));
                DistroConfigMetrics.Record(MetricPrefix + "AlreadyLoaded");
                Redirect(assembly, apiType);
            }
        }
        catch (Exception)
        {
            // Never into OTel start-up.
        }
    }

    /// <summary>AppDomain.AssemblyLoad: redirects the stubs of each new <c>NewRelic.Api.Agent</c> copy once.</summary>
    public void OnAssemblyLoaded(Assembly assembly)
    {
        try
        {
            if (!Enabled || !IsApiAssembly(assembly) || !MarkSeen(assembly))
            {
                return;
            }

            var apiType = assembly.GetType(DistroApiBinder.ApiTypeName, false);
            if (apiType == null)
            {
                return;
            }

            Redirect(assembly, apiType);
        }
        catch (Exception)
        {
            // Never into an assembly load.
        }
    }

    /// <summary>Redirects every bound stub of <paramref name="apiType"/>. Public so tests can drive local types.</summary>
    public void Redirect(Assembly assembly, Type apiType)
    {
        try
        {
            var version = SafeVersion(assembly);
            var assemblyReason = _platformReason;
            var assemblyReasonKind = DistroApiSkipReason.Platform;
            if (assemblyReason == null)
            {
                var codeSharing = _checkCodeSharing(assembly);
                assemblyReason = DistroApiRedirectGates.CodeSharingRefusalReason(codeSharing.Decision, codeSharing.Effective);
                assemblyReasonKind = DistroApiSkipReason.CodeSharing;
                if (codeSharing.Decision == DistroCodeSharingDecision.PatchGacPerDomain)
                {
                    var reported = DistroApiRedirectGates.DescribeLoaderOptimization(codeSharing.DomainReported);
                    var effectiveMode = codeSharing.Effective.Mode;
                    var effectiveSource = DistroApiRedirectGates.DescribeSource(codeSharing.Effective.Source);
                    TryLog(() => Log.Info("OTel distro mode: agent API {0} is GAC'd; this AppDomain reports LoaderOptimization={1} and the effective loader mode is {2} (from {3}), so it is treated as per-domain and patched. If API calls misbehave across AppDomains, suspect domain-neutral sharing.", version, reported, effectiveMode, effectiveSource));
                }
            }

            var bindings = DistroApiBinder.Bind(apiType, _twinType);
            var withTwin = 0;
            var leftAsStubs = 0;
            foreach (var binding in bindings)
            {
                if (binding.Twin == null)
                {
                    leftAsStubs++;
                    var name = binding.Stub.Name;
                    TryLog(() => Log.Debug("OTel distro mode: agent API {0} left as a stub (the agent has no twin for it).", name));
                }
                else
                {
                    withTwin++;
                }
            }

            // An assembly-wide reason (unsupported platform, shared code) blocks every twin with one cause: one Warn and
            // one metric for the copy, not 30-odd identical lines.
            if (assemblyReason != null)
            {
                TryLog(() => Log.Warn("OTel distro mode: agent API {0}: {1} method(s) not redirected ({2}): {3}", version, withTwin, assemblyReasonKind, assemblyReason));
                DistroConfigMetrics.Record(SkippedMetricPrefix + assemblyReasonKind, withTwin);
                TryLog(() => Log.Info("OTel distro mode: agent API {0}: 0 redirected, {1} left as stubs, {2} skipped ({3})",
                    version, leftAsStubs, withTwin, assemblyReasonKind));
                return;
            }

            var redirected = 0;
            var skipped = 0;
            string mechanism = null;
            MethodInfo initializeTwin = null;
            foreach (var binding in bindings)
            {
                if (binding.Twin == null)
                {
                    continue;
                }

                var detail = RedirectOne(binding, out var kind, out var applied);
                if (detail == null)
                {
                    redirected++;
                    mechanism = applied;
                    if (binding.Stub.Name == DistroApiBinder.InitializePublicAgentName)
                    {
                        initializeTwin = binding.Twin;
                    }

                    continue;
                }

                skipped++;
                var stubName = binding.Stub.Name;
                TryLog(() => Log.Warn("OTel distro mode: agent API {0} not redirected ({1}): {2}", stubName, kind, detail));
                DistroConfigMetrics.Record(SkippedMetricPrefix + kind);
            }

            // The API class constructor's call to InitializePublicAgent may have already run (on .NET Framework our
            // PrepareMethod triggers it) against the unpatched stub, so Core never got the public agent. Re-run the
            // hand-off now that the method is redirected; SetWrappedAgent is idempotent, so a second call on .NET is safe.
            if (initializeTwin != null)
            {
                HandOffPublicAgent(apiType, initializeTwin);
            }

            DistroConfigMetrics.Record(RedirectedMetricName, redirected);
            TryLog(() => Log.Info("OTel distro mode: agent API {0}: {1} redirected ({2}), {3} left as stubs, {4} skipped",
                version, redirected, mechanism ?? "none", leftAsStubs, skipped));
        }
        catch (Exception ex)
        {
            TryLog(() => Log.Warn("OTel distro mode: agent API redirect failed: {0}", ex.GetType().Name + ": " + ex.Message));
        }
    }

    // Null = redirected (mechanism in 'applied'); else the reason, with its kind.
    private string RedirectOne(DistroApiBinding binding, out DistroApiSkipReason kind, out string applied)
    {
        applied = null;
        var stub = binding.Stub;

        kind = DistroApiSkipReason.Attributes;
        var reason = DistroApiRedirectGates.CheckAttributes(stub);
        if (reason != null)
        {
            return reason;
        }

        kind = DistroApiSkipReason.WriteFailed;
        try
        {
            RuntimeHelpers.PrepareMethod(stub.MethodHandle);
            RuntimeHelpers.PrepareMethod(binding.Twin.MethodHandle);
            var entryAddress = stub.MethodHandle.GetFunctionPointer().ToInt64();
            var twinEntry = binding.Twin.MethodHandle.GetFunctionPointer().ToInt64();

            kind = DistroApiSkipReason.EntryShape;
            var entry = _memory.Read(entryAddress, DistroApiRedirectGates.EntryBytesNeeded);
            var shape = DistroApiRedirectGates.CheckEntryShape(entry, entryAddress, _isNetFramework, _architecture);
            if (shape.Reason != null)
            {
                return shape.Reason;
            }

            // NGEN (D13): a normal JIT body lives in a code heap, but an NGEN native image's body sits inside the
            // module's mapped PE image, with the same prologue gate 4 accepts. Do not patch an image page.
            if (_isNetFramework && shape.Kind == DistroApiEntryKind.JitBody && IsInModuleImage(stub.Module, shape.Target))
            {
                return "NGEN native image (body is inside the module image); not patched";
            }

            kind = DistroApiSkipReason.WriteSafety;
            long slotValue = 0;
            if (shape.Kind == DistroApiEntryKind.PrecodeSlot)
            {
                // Read the slot only after confirming the page is committed and writable: an unmapped or read-only
                // read here would be an uncatchable access violation, not an exception.
                if (!_memory.IsWritable(shape.Target, IntPtr.Size))
                {
                    return "precode slot page not writable";
                }

                slotValue = _memory.ReadPointer(shape.Target);
            }

            reason = DistroApiRedirectGates.CheckWriteSafety(shape, entryAddress, slotValue, _architecture);
            if (reason != null)
            {
                return reason;
            }

            kind = DistroApiSkipReason.WriteFailed;
            reason = _writer.Apply(shape, twinEntry, _architecture);
            if (reason != null)
            {
                return reason;
            }

            applied = shape.Kind == DistroApiEntryKind.PrecodeSlot ? "precode slot" : "body jump";
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    private bool MarkSeen(Assembly assembly)
    {
        lock (_gate)
        {
            if (_seen.TryGetValue(assembly, out _))
            {
                return false;
            }

            _seen.Add(assembly, null);
            return true;
        }
    }

    private static bool IsApiAssembly(Assembly assembly)
    {
        try
        {
            return assembly != null && string.Equals(assembly.GetName().Name, DistroApiBinder.ApiAssemblyName, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Give Core the public agent object the API class constructor created (via the excluded, unpatched GetAgent), by
    // invoking the now-redirected InitializePublicAgent twin on Core AgentApi. Never throws into assembly load.
    private static void HandOffPublicAgent(Type apiType, MethodInfo initializeTwin)
    {
        try
        {
            var getAgent = apiType.GetMethod(DistroApiBinder.GetAgentName, BindingFlags.Public | BindingFlags.Static);
            var publicAgent = getAgent?.Invoke(null, null);
            if (publicAgent != null)
            {
                initializeTwin.Invoke(null, new[] { publicAgent });
                TryLog(() => Log.Debug("OTel distro mode: handed the public agent to Core (InitializePublicAgent)."));
            }
        }
        catch (Exception ex)
        {
            TryLog(() => Log.Warn("OTel distro mode: handing the public agent to Core failed: {0}", ex.GetType().Name + ": " + ex.Message));
        }
    }

    // True when 'address' falls inside the module's mapped PE image (an NGEN native image's code), read from the
    // image's own PE headers: DOS e_lfanew at 0x3C, then SizeOfImage at optional-header offset 56. Never throws.
    private static bool IsInModuleImage(Module module, long address)
    {
#if NETFRAMEWORK
        try
        {
            var baseAddress = Marshal.GetHINSTANCE(module).ToInt64();
            if (baseAddress <= 0)
            {
                return false; // -1: not a file-based module (dynamic/in-memory)
            }

            var peHeader = baseAddress + Marshal.ReadInt32((IntPtr)(baseAddress + 0x3C));
            var sizeOfImage = (long)(uint)Marshal.ReadInt32((IntPtr)(peHeader + 24 + 56));
            return address >= baseAddress && address < baseAddress + sizeOfImage;
        }
        catch (Exception)
        {
            return false;
        }
#else
        // NGEN native images exist only on .NET Framework; this is never reached on .NET (gate: _isNetFramework).
        return false;
#endif
    }

    private static string SafeVersion(Assembly assembly)
    {
        try
        {
            return assembly?.GetName().Version?.ToString() ?? "unknown";
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
        }
    }
}
