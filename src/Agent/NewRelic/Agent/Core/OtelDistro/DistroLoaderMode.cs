// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The process's effective loader-optimization mode for gate 2 (code sharing). Unlike
/// <see cref="System.LoaderOptimization"/> this carries an explicit <c>Unknown</c> (the gate fails closed on it,
/// refusing to patch) and no flag bits (<c>DisallowBindings</c> is irrelevant to domain-neutrality). The three
/// concrete values mean the same as the matching <c>LoaderOptimization</c> members.
/// </summary>
public enum DistroLoaderMode
{
    SingleDomain,
    MultiDomain,
    MultiDomainHost,
    Unknown,
}

/// <summary>
/// Where an effective loader mode was read from. Named in the refuse / breadcrumb log so a future failure of the
/// heuristic is traceable from logs. <c>AppDomain</c> is the loading domain's own explicit report; the others are
/// the process-wide fallback consulted only when the domain reports <c>NotSpecified</c>.
/// </summary>
public enum DistroLoaderModeSource
{
    AppDomain,
    Env,
    RegistryHkcu,
    RegistryHklm,
    MainAttribute,
    Default,
    Unknown,
}

/// <summary>
/// A resolved loader mode plus where it came from. Used both for the process-wide fallback (env / registry / entry
/// exe <c>[LoaderOptimization]</c> / default) and for the per-domain effective mode handed to the caller for logging.
/// </summary>
public readonly struct DistroLoaderModeFallback
{
    public DistroLoaderModeFallback(DistroLoaderMode mode, DistroLoaderModeSource source)
    {
        Mode = mode;
        Source = source;
    }

    public DistroLoaderMode Mode { get; }

    public DistroLoaderModeSource Source { get; }
}
