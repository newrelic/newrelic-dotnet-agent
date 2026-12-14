// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The single, per-AppDomain builder and cache for the run-time "companion" integration assemblies that both the
/// <c>[Transaction]</c>/<c>[Trace]</c> attribute instrumenter (<see cref="DistroAttributeInstrumenter"/>) and the customer
/// custom-instrumentation XML run-time instrumenter (<see cref="DistroXmlRuntimeInstrumenter"/>) share.
/// </summary>
/// <remarks>
/// <para>For a given companion name there is exactly ONE build in the AppDomain, whichever instrumenter or resolve hook
/// triggers it first: one <see cref="DistroRuntimeSites.AppendRange"/> of the batch's sites, one
/// <c>method key -&gt; global site index</c> map (<see cref="DistroCompanionBuild.IndexByKey"/>), one companion
/// <see cref="DistroCompanionWriter.Write"/> and one host <see cref="IDistroCompanionHost.Load"/>. Both the XML on-switch
/// and the attribute path find a method's site through that one map, so the loaded companion's baked global indices are
/// exactly the ones each path turns on, whatever hook built it.</para>
/// <para><b>All-off scaffold.</b> The build is path-agnostic: every batch method is appended as a no-op (off) site. Each
/// caller then turns on the sites it owns in this domain through <see cref="DistroCompanionBuild.IndexByKey"/> (the XML
/// instrumenter on its eligible points, the attribute instrumenter on its attributed view methods).</para>
/// <para><b>Locks and re-entrancy.</b> A short lock over the name map hands out one entry per name; a per-entry lock then
/// serializes building that one companion (it covers only appending sites, writing and <see cref="IDistroCompanionHost.Load"/>,
/// exactly as the part-2 attribute instrumenter did). No lock is held across native registration (each caller registers
/// outside this cache). A <c>Load</c> that raises <c>AssemblyLoad</c> on the handling thread is deferred by the caller's
/// own busy guard. A re-entrant request for a companion currently being built returns a build with a null assembly and a
/// reason, never a second load.</para>
/// <para><b>Deterministic failure.</b> A failed <c>Write</c>/<c>Load</c> is cached: companion generation is deterministic,
/// so a retry would fail identically. The caller's point-level retry (a pending XML point, a skipped attribute method) is
/// unaffected. Never throws from <see cref="GetOrBuild"/> or <see cref="TryGetBuilt"/>.</para>
/// </remarks>
public sealed class DistroCompanionCache
{
    private readonly IDistroCompanionHost _host;
    private readonly DistroRuntimeSites _runtimeSites;
    private readonly DistroSiteDirectory _directory;
    private readonly DistroCallTargetReference _callTarget;
    private readonly string _otelAssemblyFullName;
    private readonly DistroStrongNameSigner _signer;

    private readonly object _gate = new object();
    private readonly Dictionary<string, CompanionEntry> _companions = new Dictionary<string, CompanionEntry>(StringComparer.Ordinal);

    /// <param name="host">The plugin's runtime and OTel access (companion load).</param>
    /// <param name="runtimeSites">Where companion sites are appended.</param>
    /// <param name="directory">The global site index space the companion types bake in.</param>
    /// <param name="callTarget">The plugin's <c>DistroCallTarget</c>.</param>
    /// <param name="otelAssemblyFullName">The assembly defining <c>CallTargetState</c>/<c>CallTargetReturn</c>.</param>
    /// <param name="signerOrNull">Strong-names companions (the plugin passes one on .NET Framework only); null writes them unsigned.</param>
    public DistroCompanionCache(
        IDistroCompanionHost host,
        DistroRuntimeSites runtimeSites,
        DistroSiteDirectory directory,
        DistroCallTargetReference callTarget,
        string otelAssemblyFullName,
        DistroStrongNameSigner signerOrNull)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _runtimeSites = runtimeSites ?? throw new ArgumentNullException(nameof(runtimeSites));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _callTarget = callTarget ?? throw new ArgumentNullException(nameof(callTarget));
        _otelAssemblyFullName = otelAssemblyFullName ?? throw new ArgumentNullException(nameof(otelAssemblyFullName));
        _signer = signerOrNull;
    }

    /// <summary>
    /// A no-op (off) site for a batch method: its function id and argument signature match the method so its rewritten
    /// body binds, but it carries a placeholder tracer factory and no metric, and is turned on (replaced with the real
    /// site, or its state flipped) by whichever instrumenter owns it. The assembly name is the first field of the method
    /// key (<c>assembly|type|method|params</c>), as <see cref="DistroAttributeNames.MethodKey(DistroAttributedMethod)"/>
    /// writes it.
    /// </summary>
    public static DistroInstrumentationSite OffSite(DistroAttributeBatchMethod method)
    {
        var bar = method.MethodKey.IndexOf('|');
        var assemblyName = bar > 0 ? method.MethodKey.Substring(0, bar) : method.MethodKey;
        return new DistroInstrumentationSite(
            NoOpSiteTracerFactory,
            null,
            0u,
            assemblyName,
            method.TypeName,
            method.MethodName,
            string.Join(",", method.ParameterTypeNames),
            DistroAttributeNames.FunctionId(method.MethodKey),
            0UL,
            -1,
            defaultOff: true,
            logForwarding: false);
    }

    // The tracer factory a no-op (off) site carries. Never read -- the call target gates an off site before it reaches
    // the factory -- but DistroInstrumentationSite requires a non-empty one. It is overwritten with the owning point's
    // real factory when a site is turned on.
    private const string NoOpSiteTracerFactory = "NewRelic.Agent.Core.Tracer.Factories.DefaultTracerFactory";

    /// <summary>
    /// The companion built for <paramref name="companionName"/> from <paramref name="batchMethods"/>, building it once
    /// (append all-off scaffold sites, write, load) if needed. The result carries the loaded assembly (null when the
    /// build failed, the companion was previously built here with other methods, or it is being built re-entrantly), the
    /// shared <c>method key -&gt; global site index</c> map, whether this call performed the build, and the failure reason
    /// if any. Never throws.
    /// </summary>
    public DistroCompanionBuild GetOrBuild(string companionName, IReadOnlyList<DistroAttributeBatchMethod> batchMethods)
    {
        try
        {
            var keys = new string[batchMethods.Count];
            for (var i = 0; i < keys.Length; i++)
            {
                keys[i] = batchMethods[i].MethodKey;
            }

            CompanionEntry entry;
            lock (_gate)
            {
                if (!_companions.TryGetValue(companionName, out entry))
                {
                    entry = new CompanionEntry();
                    _companions.Add(companionName, entry);
                }
            }

            // Serializes building this one companion. Write and Load run under it; Load may raise AssemblyLoad (deferred
            // by the caller's busy guard) or AssemblyResolve for the companion's references (not companion names, so no
            // lock here is taken for them).
            lock (entry)
            {
                if (entry.Building)
                {
                    // The lock is re-entrant: this thread is inside this companion's own Write/Load. Building it again
                    // would load a second copy; the outer build finishes it.
                    return new DistroCompanionBuild(null, false, "requested again while it is being built", null);
                }

                if (entry.Attempted)
                {
                    if (!SameKeys(entry.Keys, keys))
                    {
                        return new DistroCompanionBuild(null, false, "already built here with other methods; batch numbers changed when the coordinator became unavailable", null);
                    }

                    return new DistroCompanionBuild(entry.Assembly, false, entry.Failure, entry.IndexByKey);
                }

                // First attempt: append the all-off scaffold once (one copy for the whole batch; the generated
                // companion types bake in the GLOBAL index), then write and load.
                var count = batchMethods.Count;
                var sites = new (DistroInstrumentationSite Site, bool On)[count];
                for (var i = 0; i < count; i++)
                {
                    sites[i] = (OffSite(batchMethods[i]), false);
                }

                var first = _runtimeSites.AppendRange(sites);
                entry.IndexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
                entry.Types = new DistroCompanionType[count];
                for (var i = 0; i < count; i++)
                {
                    var globalIndex = _directory.ToGlobalIndex(first + i);
                    entry.IndexByKey[batchMethods[i].MethodKey] = globalIndex;
                    entry.Types[i] = new DistroCompanionType(DistroAttributeNames.IntegrationTypeName(batchMethods[i].MethodKey), batchMethods[i].Arity, globalIndex);
                }

                entry.Keys = keys;
                entry.Building = true;
                try
                {
                    var image = DistroCompanionWriter.Write(companionName, entry.Types, _callTarget, _otelAssemblyFullName, _signer);
                    entry.Assembly = _host.Load(image);
                    entry.Failure = entry.Assembly == null ? "the host did not load it" : null;
                }
                catch (Exception ex)
                {
                    entry.Assembly = null;
                    entry.Failure = ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    entry.Building = false;
                    entry.Attempted = true;
                }

                return new DistroCompanionBuild(entry.Assembly, true, entry.Failure, entry.IndexByKey);
            }
        }
        catch (Exception ex)
        {
            return new DistroCompanionBuild(null, true, ex.GetType().Name + ": " + ex.Message, null);
        }
    }

    /// <summary>
    /// The already-loaded companion named <paramref name="companionName"/>, when one was built successfully here, without
    /// looking up its batch. False (with a null assembly) when it is not built, or was attempted and failed. Never throws.
    /// </summary>
    public bool TryGetBuilt(string companionName, out Assembly assembly)
    {
        lock (_gate)
        {
            if (_companions.TryGetValue(companionName, out var entry) && entry.Assembly != null)
            {
                assembly = entry.Assembly;
                return true;
            }
        }

        assembly = null;
        return false;
    }

    private static bool SameKeys(string[] a, string[] b)
    {
        if (a == null || b == null || a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>One companion name in this AppDomain: appended, written and loaded once, then fixed.</summary>
    private sealed class CompanionEntry
    {
        public volatile bool Attempted;

        public bool Building { get; set; }

        public string[] Keys { get; set; }

        public Assembly Assembly { get; set; }

        public string Failure { get; set; }

        public Dictionary<string, int> IndexByKey { get; set; }

        public DistroCompanionType[] Types { get; set; }
    }
}
