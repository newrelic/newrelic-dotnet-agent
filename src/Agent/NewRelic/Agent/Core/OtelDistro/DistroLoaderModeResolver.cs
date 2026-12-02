// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
#if NETFRAMEWORK
using System.Diagnostics;
using System.Reflection;
#endif

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Resolves the process's effective loader-optimization mode for gate 2 (code sharing) on .NET Framework. The probes
/// (NR-636746, 2026-12-02) proved that what actually governs whether a GAC'd assembly is loaded domain-neutral is:
/// the loading domain's own explicit <c>LoaderOptimization</c> when it set one; otherwise, for a domain reporting
/// <c>NotSpecified</c> (a plain child domain, or the default domain of a process configured by env/registry), the
/// process-wide setting from, in precedence order, the <c>COMPlus_LoaderOptimization</c> environment variable, the
/// <c>LoaderOptimization</c> registry value under HKCU/HKLM <c>SOFTWARE\Microsoft\.NETFramework</c>, the entry exe's
/// <c>[LoaderOptimization]</c> attribute, and finally <c>SingleDomain</c> as the default.
///
/// The parse helpers are pure (no live state) so every branch is unit tested on every TFM. The live readers are
/// .NET Framework only, wrapped so they never throw (every failure resolves to <c>Unknown</c>, which the gate treats
/// as fail-closed) and cached once per AppDomain. Known gaps (documented, not handled): native CLR hosts passing
/// <c>STARTUP_LOADER_OPTIMIZATION_*</c> through the hosting API (invisible here, resolve as <c>Unknown</c> when their
/// domains report <c>NotSpecified</c>); the unproven HKCU-vs-HKLM precedence (when both are set and differ, the more-
/// sharing one is taken, which fails closed); and any other CLR config source (e.g. app-config <c>&lt;runtime&gt;</c>
/// knobs) not probed. See Jira NR-636746.
/// </summary>
public static class DistroLoaderModeResolver
{
    /// <summary>
    /// Parses the <c>COMPlus_LoaderOptimization</c> value. Unset / empty / whitespace returns <c>null</c> ("not set",
    /// move to the next source). CLRConfig reads COMPlus values as hexadecimal, so the value is parsed as hex (<c>1</c>,
    /// <c>2</c>, <c>3</c> are identical either way); <c>1/2/3</c> map to SingleDomain/MultiDomain/MultiDomainHost and
    /// anything else (out of range or unparsable) is <c>Unknown</c> (fail closed).
    /// </summary>
    public static DistroLoaderModeFallback? ParseEnv(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return new DistroLoaderModeFallback(ParseHexMode(value), DistroLoaderModeSource.Env);
    }

    /// <summary>
    /// Parses the HKCU and HKLM <c>LoaderOptimization</c> registry values (each as returned by
    /// <c>Registry.GetValue</c>). Only an <c>int</c> (REG_DWORD) counts; any other type (REG_SZ included, which the CLR
    /// ignores) or <c>null</c> means that hive is not set. An int in 1-3 maps to its mode; an int outside 1-3 is
    /// <c>Unknown</c>. Neither hive set returns <c>null</c>. Both set: HKCU-vs-HKLM precedence is unproven, so the
    /// more-sharing reading wins (MultiDomain > MultiDomainHost > SingleDomain), and an <c>Unknown</c> from either hive
    /// also wins (fail closed).
    /// </summary>
    public static DistroLoaderModeFallback? ParseRegistry(object hkcuValue, object hklmValue)
    {
        var hkcu = ClassifyRegistry(hkcuValue, DistroLoaderModeSource.RegistryHkcu);
        var hklm = ClassifyRegistry(hklmValue, DistroLoaderModeSource.RegistryHklm);

        if (hkcu == null)
        {
            return hklm;
        }

        if (hklm == null)
        {
            return hkcu;
        }

        // Both hives set: take the reading that leads to the most refusing (most-sharing) decision.
        return RefuseSeverity(hkcu.Value.Mode) >= RefuseSeverity(hklm.Value.Mode) ? hkcu.Value : hklm.Value;
    }

    /// <summary>
    /// Maps the entry exe's <c>[LoaderOptimization]</c> read: a failed read (native exe, no entry point, unresolvable
    /// attribute) is <c>Unknown</c>; an absent attribute defaults to <c>SingleDomain</c>; a present value maps by its
    /// domain bits (<c>NotSpecified</c> on the attribute means single-domain).
    /// </summary>
    public static DistroLoaderModeFallback ParseMainAttribute(bool readFailed, LoaderOptimization? attributeValue)
    {
        if (readFailed)
        {
            return new DistroLoaderModeFallback(DistroLoaderMode.Unknown, DistroLoaderModeSource.Unknown);
        }

        if (attributeValue == null)
        {
            return new DistroLoaderModeFallback(DistroLoaderMode.SingleDomain, DistroLoaderModeSource.Default);
        }

        return new DistroLoaderModeFallback(MapLoaderOptimization(attributeValue.Value), DistroLoaderModeSource.MainAttribute);
    }

    /// <summary>Applies the source precedence: env &gt; registry &gt; entry-exe attribute (which already carries the
    /// absent-&gt;default and failed-&gt;Unknown outcomes).</summary>
    public static DistroLoaderModeFallback Combine(DistroLoaderModeFallback? env, DistroLoaderModeFallback? registry, DistroLoaderModeFallback mainAttribute) =>
        env ?? registry ?? mainAttribute;

    /// <summary>
    /// The per-domain effective mode: the loading domain's own value when it reported an explicit one (1/2/3,
    /// including the <c>Main</c> attribute on the default domain and children that pass the parent's setup through),
    /// otherwise the process-wide <paramref name="fallback"/>.
    /// </summary>
    public static DistroLoaderModeFallback ResolveEffective(LoaderOptimization domainReported, DistroLoaderModeFallback fallback)
    {
        // Only the domain bits (0-1) decide; DisallowBindings (4) rides along and is masked off.
        switch ((LoaderOptimization)((int)domainReported & 3))
        {
            case LoaderOptimization.SingleDomain:
                return new DistroLoaderModeFallback(DistroLoaderMode.SingleDomain, DistroLoaderModeSource.AppDomain);
            case LoaderOptimization.MultiDomain:
                return new DistroLoaderModeFallback(DistroLoaderMode.MultiDomain, DistroLoaderModeSource.AppDomain);
            case LoaderOptimization.MultiDomainHost:
                return new DistroLoaderModeFallback(DistroLoaderMode.MultiDomainHost, DistroLoaderModeSource.AppDomain);
            default:
                return fallback; // NotSpecified: the domain set nothing explicit, so consult the process-wide fallback.
        }
    }

    private static DistroLoaderModeFallback? ClassifyRegistry(object value, DistroLoaderModeSource source)
    {
        if (value is int i)
        {
            return new DistroLoaderModeFallback(MapRegistryOrEnvMode(i), source);
        }

        return null;
    }

    private static DistroLoaderMode ParseHexMode(string value)
    {
        var text = value.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text.Substring(2);
        }

        return int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n)
            ? MapRegistryOrEnvMode(n)
            : DistroLoaderMode.Unknown;
    }

    // Env/registry raw numbers: only 1/2/3 are meaningful; anything else is garbage -> Unknown (fail closed).
    private static DistroLoaderMode MapRegistryOrEnvMode(int n)
    {
        switch (n)
        {
            case 1:
                return DistroLoaderMode.SingleDomain;
            case 2:
                return DistroLoaderMode.MultiDomain;
            case 3:
                return DistroLoaderMode.MultiDomainHost;
            default:
                return DistroLoaderMode.Unknown;
        }
    }

    // The [LoaderOptimization] attribute always carries a valid enum; NotSpecified (0) means single-domain.
    private static DistroLoaderMode MapLoaderOptimization(LoaderOptimization value)
    {
        switch ((LoaderOptimization)((int)value & 3))
        {
            case LoaderOptimization.MultiDomain:
                return DistroLoaderMode.MultiDomain;
            case LoaderOptimization.MultiDomainHost:
                return DistroLoaderMode.MultiDomainHost;
            default:
                return DistroLoaderMode.SingleDomain; // SingleDomain or NotSpecified
        }
    }

    // How strongly a mode pushes the gate toward refusing, used to break an HKCU/HKLM disagreement conservatively.
    private static int RefuseSeverity(DistroLoaderMode mode)
    {
        switch (mode)
        {
            case DistroLoaderMode.Unknown:
                return 3;
            case DistroLoaderMode.MultiDomain:
                return 2;
            case DistroLoaderMode.MultiDomainHost:
                return 1;
            default:
                return 0; // SingleDomain
        }
    }

#if NETFRAMEWORK
    private const string EnvVariable = "COMPlus_LoaderOptimization";
    private const string RegistrySubKey = @"SOFTWARE\Microsoft\.NETFramework";
    private const string RegistryValueName = "LoaderOptimization";
    private const string LoaderOptimizationAttributeFullName = "System.LoaderOptimizationAttribute";

    private static readonly Lazy<DistroLoaderModeFallback> LazyProcessFallback =
        new Lazy<DistroLoaderModeFallback>(ReadProcessFallback);

    /// <summary>
    /// The process-wide fallback, resolved once per AppDomain (a static <see cref="Lazy{T}"/> is per-domain on .NET
    /// Framework) and cached. Reads only non-API state (env, registry, the entry exe reflection-only), so it never
    /// recurses into the redirect running inside the AssemblyLoad handler, and never throws.
    /// </summary>
    public static DistroLoaderModeFallback ProcessFallback => LazyProcessFallback.Value;

    private static DistroLoaderModeFallback ReadProcessFallback()
    {
        try
        {
            return Combine(ReadEnv(), ReadRegistry(), ReadMainAttribute());
        }
        catch (Exception)
        {
            return new DistroLoaderModeFallback(DistroLoaderMode.Unknown, DistroLoaderModeSource.Unknown);
        }
    }

    private static DistroLoaderModeFallback? ReadEnv()
    {
        try
        {
            return ParseEnv(System.Environment.GetEnvironmentVariable(EnvVariable));
        }
        catch (Exception)
        {
            return new DistroLoaderModeFallback(DistroLoaderMode.Unknown, DistroLoaderModeSource.Env);
        }
    }

    private static DistroLoaderModeFallback? ReadRegistry()
    {
        try
        {
            // The process's own registry view (WOW64 redirection handled by the API), matching how the CLR reads it.
            var hkcu = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\" + RegistrySubKey, RegistryValueName, null);
            var hklm = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + RegistrySubKey, RegistryValueName, null);
            return ParseRegistry(hkcu, hklm);
        }
        catch (Exception)
        {
            return new DistroLoaderModeFallback(DistroLoaderMode.Unknown, DistroLoaderModeSource.Unknown);
        }
    }

    private static DistroLoaderModeFallback ReadMainAttribute()
    {
        try
        {
            var exePath = Process.GetCurrentProcess().MainModule.FileName;
            var entry = Assembly.ReflectionOnlyLoadFrom(exePath).EntryPoint;
            if (entry == null)
            {
                return ParseMainAttribute(true, null);
            }

            foreach (var attribute in CustomAttributeData.GetCustomAttributes(entry))
            {
                if (attribute.Constructor?.DeclaringType?.FullName == LoaderOptimizationAttributeFullName
                    && attribute.ConstructorArguments.Count > 0)
                {
                    var raw = Convert.ToInt32(attribute.ConstructorArguments[0].Value, CultureInfo.InvariantCulture);
                    return ParseMainAttribute(false, (LoaderOptimization)raw);
                }
            }

            return ParseMainAttribute(false, null);
        }
        catch (Exception)
        {
            return ParseMainAttribute(true, null);
        }
    }
#endif
}
