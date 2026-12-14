// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Instruments customer custom-instrumentation XML points that have no compiled shipped site, at run time, through the
/// part-2 companion + coordinator path. <see cref="ApplyDesired"/> (the spike-02 watcher thread) diffs the whole current
/// set of enabled run-time points against what is applied and does add / remove / edit / re-add;
/// <see cref="OnAssemblyLoaded"/> (any loader thread) resolves the pending points whose target assembly just loaded.
/// <see cref="Resolve"/> hands a built companion back to the plugin's <c>AssemblyResolve</c> hook. Neither public member
/// ever throws.
/// </summary>
/// <remarks>
/// <para><b>Diff identity.</b> The applied/pending state is keyed by a point's <see cref="DistroXmlRuntimePoint.MethodKeyHash"/>
/// (the target method's identity). An overload-wide point expands to several resolved methods, all applied, removed or
/// edited together under that key. Edit = same method key, a different <see cref="DistroXmlRuntimePoint.PointKey"/>:
/// every applied site under the key is swapped to the new values, its on-state kept, and nothing is re-registered (the
/// companion IL baked the global site index, and OTel keeps the first native definition per module/method).</para>
/// <para><b>Precedence.</b> The gate (NR shipped &gt; OTel built-in &gt; customer) is re-checked on every add and re-add,
/// so an owner disabled later makes a previously-suppressed point eligible. A point that loses stays pending-suppressed
/// and is re-checked on each later <see cref="ApplyDesired"/>.</para>
/// <para><b>Retry, no residue.</b> A build or registration failure leaves the point pending so the next pass or load
/// retries it. The shared <see cref="DistroCompanionCache"/> appends a companion's sites once and remembers the global
/// indices and emitted types; a companion build failure is deterministic and cached (not re-written), so a later pass
/// re-reads that cached result -- no re-append -- while a failed native registration is retried by this instrumenter
/// against the already-built companion.</para>
/// <para><b>Locks.</b> <c>_gate</c> covers only the in-memory maps and is never held across a native
/// <see cref="IDistroCompanionHost.Register"/>, the coordinator, or the wrapper cache clear. The shared
/// <see cref="DistroCompanionCache"/> serializes building one companion under its own per-companion lock (which also
/// covers the companion <see cref="IDistroCompanionHost.Load"/>). Loading a companion raises <c>AssemblyLoad</c> on
/// the handling thread; a thread-static guard defers those loads and drains them after the current work, outside every
/// lock (same pattern as <see cref="DistroAttributeInstrumenter"/>).</para>
/// </remarks>
public sealed partial class DistroXmlRuntimeInstrumenter
{
    private readonly IDistroCompanionHost _host;
    private readonly IDistroAttributeBatches _localFallback;
    private readonly DistroCompanionCache _cache;
    private readonly DistroSiteDirectory _directory;
    private readonly DistroXmlPrecedenceGate _precedence;
    private readonly Action _clearWrapperCaches;

    private readonly object _gate = new object();
    private readonly Dictionary<ulong, AppliedPoint> _applied = new Dictionary<ulong, AppliedPoint>();
    private readonly Dictionary<ulong, DistroXmlRuntimePoint> _pending = new Dictionary<ulong, DistroXmlRuntimePoint>();

    // Companion names this AppDomain's customer-XML path has registered its own native definitions for, so a retry or
    // re-add does not re-register. The shared cache builds the companion once; registration is this instrumenter's own.
    private readonly Dictionary<string, bool> _registered = new Dictionary<string, bool>(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Assembly>> _loadedByName = new Dictionary<string, List<Assembly>>(StringComparer.Ordinal);

    [ThreadStatic]
    private static bool _busy;

    [ThreadStatic]
    private static List<KeyValuePair<DistroXmlRuntimeInstrumenter, Assembly>> _deferred;

    // Swapped once, to _localFallback, when the process-wide coordinator fails.
    private IDistroAttributeBatches _batches;

    /// <param name="host">The plugin's runtime and OTel access (companion load, PE image, native registration).</param>
    /// <param name="batches">The process-wide batch coordinator, or the local one when there is none.</param>
    /// <param name="localFallback">This AppDomain's registry, used for good once <paramref name="batches"/> fails.</param>
    /// <param name="runtimeSites">Where run-time sites are appended, replaced and toggled.</param>
    /// <param name="directory">The global site index space the companion types bake in.</param>
    /// <param name="callTarget">The plugin's <c>DistroCallTarget</c>.</param>
    /// <param name="otelAssemblyFullName">The assembly defining <c>CallTargetState</c>/<c>CallTargetReturn</c>.</param>
    /// <param name="signerOrNull">Strong-names companions (the plugin passes one on .NET Framework only); null writes them unsigned.</param>
    /// <param name="gate">The precedence gate (NR shipped &gt; OTel built-in &gt; customer).</param>
    /// <param name="clearWrapperCaches">The process-wide wrapper-cache clear, called once per pass that changed any site.</param>
    public DistroXmlRuntimeInstrumenter(
        IDistroCompanionHost host,
        IDistroAttributeBatches batches,
        IDistroAttributeBatches localFallback,
        DistroRuntimeSites runtimeSites,
        DistroSiteDirectory directory,
        DistroCallTargetReference callTarget,
        string otelAssemblyFullName,
        DistroStrongNameSigner signerOrNull,
        DistroXmlPrecedenceGate gate,
        Action clearWrapperCaches)
        : this(
            host,
            batches,
            localFallback,
            new DistroCompanionCache(host, runtimeSites, directory, callTarget, otelAssemblyFullName, signerOrNull),
            directory,
            gate,
            clearWrapperCaches)
    {
    }

    /// <summary>
    /// Shares one <see cref="DistroCompanionCache"/> with the attribute instrumenter: both build and find a
    /// companion's sites through the one map the cache holds, so whichever resolve hook triggers the build first, each
    /// path turns on the same sites.
    /// </summary>
    /// <param name="host">The plugin's runtime and OTel access (companion load, PE image, native registration).</param>
    /// <param name="batches">The process-wide batch coordinator, or the local one when there is none.</param>
    /// <param name="localFallback">This AppDomain's registry, used for good once <paramref name="batches"/> fails.</param>
    /// <param name="cache">The shared per-AppDomain companion builder/cache.</param>
    /// <param name="directory">The global site index space the sites are replaced and toggled in.</param>
    /// <param name="gate">The precedence gate (NR shipped &gt; OTel built-in &gt; customer).</param>
    /// <param name="clearWrapperCaches">The process-wide wrapper-cache clear, called once per pass that changed any site.</param>
    public DistroXmlRuntimeInstrumenter(
        IDistroCompanionHost host,
        IDistroAttributeBatches batches,
        IDistroAttributeBatches localFallback,
        DistroCompanionCache cache,
        DistroSiteDirectory directory,
        DistroXmlPrecedenceGate gate,
        Action clearWrapperCaches)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _batches = batches ?? throw new ArgumentNullException(nameof(batches));
        _localFallback = localFallback ?? throw new ArgumentNullException(nameof(localFallback));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _precedence = gate ?? throw new ArgumentNullException(nameof(gate));
        _clearWrapperCaches = clearWrapperCaches ?? throw new ArgumentNullException(nameof(clearWrapperCaches));
    }

    /// <summary>
    /// Records <paramref name="assembly"/> as loaded and resolves the pending run-time points that target it. Ignores
    /// null and dynamic assemblies. Never throws.
    /// </summary>
    public void OnAssemblyLoaded(Assembly assembly)
    {
        try
        {
            if (assembly == null || assembly.IsDynamic)
            {
                return;
            }

            if (_busy)
            {
                // Raised by our own companion load on this thread: handle it after the current work, outside every lock.
                (_deferred ??= new List<KeyValuePair<DistroXmlRuntimeInstrumenter, Assembly>>()).Add(new KeyValuePair<DistroXmlRuntimeInstrumenter, Assembly>(this, assembly));
                return;
            }

            // The top-level load runs directly (its failure surfaces to the catch below); loads deferred from our own
            // companion load are drained safely so one failure does not abort the rest.
            RunGuarded(() =>
            {
                HandleLoad(assembly);
                return true;
            });
        }
        catch (Exception ex)
        {
            DistroXmlRuntimeDiagnostics.ReportAssemblyLoadFailed(DistroXmlRuntimeDiagnostics.Describe(ex));
        }
    }

    /// <summary>
    /// Diffs <paramref name="desired"/> (the whole current set of enabled run-time points) against what is applied and
    /// performs add / remove / edit / re-add, returning the counts. Never throws.
    /// </summary>
    public DistroXmlRuntimeApplyResult ApplyDesired(IReadOnlyList<DistroXmlRuntimePoint> desired)
    {
        try
        {
            return RunGuarded(() => ApplyDesiredCore(desired));
        }
        catch (Exception ex)
        {
            DistroXmlRuntimeDiagnostics.ReportApplyFailed(DistroXmlRuntimeDiagnostics.Describe(ex));
            return new DistroXmlRuntimeApplyResult(0, 0, 0, 0, 0, 0);
        }
    }

    /// <summary>
    /// The companion named <paramref name="requestedAssemblyName"/> (simple or display name): the one this instrumenter
    /// already built, or one built on demand from the coordinator batch that identifies its methods, with
    /// every site off until this AppDomain's own <see cref="ApplyDesired"/> turns the applicable ones on -- so a method
    /// another AppDomain registered natively still binds here to a no-op site (the part-2 cross-AppDomain rule). Null when
    /// the name is not a companion name, the batch is unknown, or the companion cannot be built. Never throws.
    /// </summary>
    public Assembly Resolve(string requestedAssemblyName)
    {
        try
        {
            if (!DistroAttributeNames.TryParseCompanionName(requestedAssemblyName, out var identityHash, out var batchNumber))
            {
                return null;
            }

            var companionName = DistroAttributeNames.CompanionName(identityHash, batchNumber);
            if (_cache.TryGetBuilt(companionName, out var cached))
            {
                return cached;
            }

            return RunGuarded(() => ResolveCore(identityHash, batchNumber, companionName));
        }
        catch (Exception ex)
        {
            // Runs from the CLR's AssemblyResolve callback, where an escaping exception would be fatal.
            DistroXmlRuntimeDiagnostics.ReportApplyFailed("companion " + requestedAssemblyName + " not built on request: " + DistroXmlRuntimeDiagnostics.Describe(ex));
            return null;
        }
    }

    // ---- re-entrancy guard (mirrors DistroAttributeInstrumenter) ----

    private T RunGuarded<T>(Func<T> work)
    {
        _busy = true;
        try
        {
            return work();
        }
        finally
        {
            var deferred = _deferred;
            while (deferred != null && deferred.Count > 0)
            {
                var next = deferred[0];
                deferred.RemoveAt(0);
                next.Key.HandleLoadSafely(next.Value);
            }

            _busy = false;
        }
    }

    // ---- assembly load ----

    private void HandleLoadSafely(Assembly assembly)
    {
        try
        {
            HandleLoad(assembly);
        }
        catch (Exception ex)
        {
            DistroXmlRuntimeDiagnostics.ReportAssemblyLoadFailed(DistroXmlRuntimeDiagnostics.Describe(ex));
        }
    }

    private void HandleLoad(Assembly assembly)
    {
        var simpleName = assembly.GetName().Name;
        List<DistroXmlRuntimePoint> pendingForName = null;
        lock (_gate)
        {
            if (!_loadedByName.TryGetValue(simpleName, out var loaded))
            {
                loaded = new List<Assembly>();
                _loadedByName.Add(simpleName, loaded);
            }

            if (!loaded.Contains(assembly))
            {
                loaded.Add(assembly);
            }

            foreach (var entry in _pending)
            {
                if (string.Equals(entry.Value.AssemblyName, simpleName, StringComparison.Ordinal))
                {
                    (pendingForName ??= new List<DistroXmlRuntimePoint>()).Add(entry.Value);
                }
            }
        }

        if (pendingForName == null)
        {
            return;
        }

        var counts = ApplyAddsForAssembly(assembly, pendingForName);
        if (counts.Added > 0)
        {
            _clearWrapperCaches();
        }

        if (counts.Added + counts.Suppressed + counts.Skipped > 0)
        {
            DistroXmlRuntimeDiagnostics.ReportApplied(counts.Added, 0, 0, counts.Suppressed, counts.Skipped);
        }
    }

    // ---- apply desired (diff) ----

    private DistroXmlRuntimeApplyResult ApplyDesiredCore(IReadOnlyList<DistroXmlRuntimePoint> desired)
    {
        var desiredByKey = Reduce(desired);

        var added = 0;
        var removed = 0;
        var edited = 0;
        var suppressed = 0;
        var skipped = 0;

        var addsByAssembly = new Dictionary<string, List<DistroXmlRuntimePoint>>(StringComparer.Ordinal);
        var unloadedAdds = new List<DistroXmlRuntimePoint>();

        lock (_gate)
        {
            // Pending points no longer desired cost nothing more.
            RemovePendingNotIn(desiredByKey);

            // Removes: an applied-and-on point no longer desired goes to the managed-off state (the native rewrite stays).
            foreach (var kv in _applied)
            {
                if (kv.Value.On && !desiredByKey.ContainsKey(kv.Key))
                {
                    SetOnAll(kv.Value, false);
                    kv.Value.On = false;
                    removed++;
                }
            }

            foreach (var kv in desiredByKey)
            {
                var point = kv.Value;
                if (_applied.TryGetValue(kv.Key, out var ap))
                {
                    _pending.Remove(kv.Key);
                    var pointKeyChanged = ap.PointKey != point.PointKey;
                    if (ap.On)
                    {
                        if (pointKeyChanged)
                        {
                            SwapAll(ap, point);
                            ap.PointKey = point.PointKey;
                            edited++;
                        }
                    }
                    else
                    {
                        // Was removed or re-add-suppressed; re-check precedence before turning it back on.
                        var decision = ReCheckPrecedence(ap, point);
                        if (decision.Allowed)
                        {
                            if (pointKeyChanged)
                            {
                                SwapAll(ap, point);
                                ap.PointKey = point.PointKey;
                            }

                            SetOnAll(ap, true);
                            ap.On = true;
                            added++;
                        }
                        else
                        {
                            WarnOwner(ap, point, decision);
                            suppressed++;
                        }
                    }

                    continue;
                }

                // A new method key: resolve it against a loaded build of its assembly, or keep it pending.
                if (_loadedByName.ContainsKey(point.AssemblyName))
                {
                    if (!addsByAssembly.TryGetValue(point.AssemblyName, out var list))
                    {
                        list = new List<DistroXmlRuntimePoint>();
                        addsByAssembly.Add(point.AssemblyName, list);
                    }

                    list.Add(point);
                }
                else
                {
                    unloadedAdds.Add(point);
                }
            }

            foreach (var point in unloadedAdds)
            {
                _pending[point.MethodKeyHash] = point;
            }
        }

        foreach (var pair in addsByAssembly)
        {
            var remaining = pair.Value;
            foreach (var assembly in LoadedSnapshot(pair.Key))
            {
                var counts = ApplyAddsForAssembly(assembly, remaining);
                added += counts.Added;
                suppressed += counts.Suppressed;
                skipped += counts.Skipped;
                remaining = counts.Unmatched;
            }

            // Points no build of the assembly matched stay pending (a later build or edit may name the method).
            lock (_gate)
            {
                foreach (var point in remaining)
                {
                    _pending[point.MethodKeyHash] = point;
                }
            }
        }

        var changed = added > 0 || removed > 0 || edited > 0;
        if (changed)
        {
            _clearWrapperCaches();
        }

        if (added + removed + edited + suppressed + skipped > 0)
        {
            DistroXmlRuntimeDiagnostics.ReportApplied(added, removed, edited, suppressed, skipped);
        }

        int pending;
        lock (_gate)
        {
            pending = _pending.Count;
        }

        return new DistroXmlRuntimeApplyResult(added, removed, edited, suppressed, skipped, pending);
    }

    // Reduces the desired list to one point per method key, logging a dropped point when two collide (parameters-named
    // first, then the lower point key, matching agent mode's own preference).
    private static Dictionary<ulong, DistroXmlRuntimePoint> Reduce(IReadOnlyList<DistroXmlRuntimePoint> desired)
    {
        var byKey = new Dictionary<ulong, DistroXmlRuntimePoint>();
        if (desired == null)
        {
            return byKey;
        }

        foreach (var point in desired)
        {
            if (point == null)
            {
                continue;
            }

            if (!byKey.TryGetValue(point.MethodKeyHash, out var existing))
            {
                byKey[point.MethodKeyHash] = point;
                continue;
            }

            var winner = Prefer(existing, point);
            var loser = ReferenceEquals(winner, existing) ? point : existing;
            byKey[point.MethodKeyHash] = winner;
            DistroXmlRuntimeDiagnostics.ReportTieDropped(loser.TypeName, loser.MethodName, ParamsOf(loser));
        }

        return byKey;
    }

    private static DistroXmlRuntimePoint Prefer(DistroXmlRuntimePoint a, DistroXmlRuntimePoint b)
    {
        var aNamed = a.ParameterTypeNames != null;
        var bNamed = b.ParameterTypeNames != null;
        if (aNamed != bNamed)
        {
            return aNamed ? a : b;
        }

        return a.PointKey <= b.PointKey ? a : b;
    }

    // ---- site edits ----

    private void SwapAll(AppliedPoint applied, DistroXmlRuntimePoint point)
    {
        foreach (var globalIndex in applied.GlobalIndices)
        {
            // Defensive only: an applied point's own indices are always live run-time sites, so this never misses.
            if (!_directory.TryGet(globalIndex, out var old))
            {
                continue;
            }

            var swapped = new DistroInstrumentationSite(
                point.TracerFactoryName,
                point.MetricName,
                point.TracerArguments,
                old.AssemblyName,
                old.TypeName,
                old.MethodName,
                old.ArgumentSignature,
                old.FunctionId,
                point.PointKey,
                -1,
                defaultOff: false,
                logForwarding: point.LogForwarding);
            _directory.Replace(globalIndex, swapped, applied.On);
        }
    }

    private void SetOnAll(AppliedPoint applied, bool on)
    {
        foreach (var globalIndex in applied.GlobalIndices)
        {
            _directory.SetOn(globalIndex, on);
        }
    }

    private DistroPrecedenceDecision ReCheckPrecedence(AppliedPoint applied, DistroXmlRuntimePoint point)
    {
        var parameterTypeNames = Array.Empty<string>();
        if (applied.GlobalIndices.Length > 0 && _directory.TryGet(applied.GlobalIndices[0], out var site) && site.ArgumentSignature.Length > 0)
        {
            parameterTypeNames = site.ArgumentSignature.Split(',');
        }

        var gateView = new DistroResolvedXmlPoint(point, string.Empty, parameterTypeNames.Length, parameterTypeNames, null, null, null);
        return _precedence.Check(gateView);
    }

    private void WarnOwner(AppliedPoint applied, DistroXmlRuntimePoint point, DistroPrecedenceDecision decision)
    {
        var parameterTypeNames = Array.Empty<string>();
        if (applied.GlobalIndices.Length > 0 && _directory.TryGet(applied.GlobalIndices[0], out var site) && site.ArgumentSignature.Length > 0)
        {
            parameterTypeNames = site.ArgumentSignature.Split(',');
        }

        DistroXmlRuntimeDiagnostics.ReportPrecedenceSuppressed(point.TypeName, point.MethodName, parameterTypeNames, point.TracerFactoryName, decision.OwnerKind, decision.OwnerId);
    }

    // ---- state helpers ----

    private void Pend(DistroXmlRuntimePoint point)
    {
        lock (_gate)
        {
            _pending[point.MethodKeyHash] = point;
        }
    }

    private void RemovePendingNotIn(Dictionary<ulong, DistroXmlRuntimePoint> desiredByKey)
    {
        List<ulong> drop = null;
        foreach (var key in _pending.Keys)
        {
            if (!desiredByKey.ContainsKey(key))
            {
                (drop ??= new List<ulong>()).Add(key);
            }
        }

        if (drop != null)
        {
            foreach (var key in drop)
            {
                _pending.Remove(key);
            }
        }
    }

    private List<Assembly> LoadedSnapshot(string simpleName)
    {
        lock (_gate)
        {
            return _loadedByName.TryGetValue(simpleName, out var loaded) ? new List<Assembly>(loaded) : new List<Assembly>();
        }
    }

    private static string[] ParamsOf(DistroXmlRuntimePoint point)
    {
        if (point.ParameterTypeNames == null)
        {
            return Array.Empty<string>();
        }

        var result = new string[point.ParameterTypeNames.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = point.ParameterTypeNames[i];
        }

        return result;
    }

    private struct AddCounts
    {
        public int Added;
        public int Suppressed;
        public int Skipped;
        public List<DistroXmlRuntimePoint> Unmatched;
    }

    private sealed class AppliedPoint
    {
        public ulong PointKey;
        public bool On;
        public readonly int[] GlobalIndices;
        public readonly string TypeName;
        public readonly string MethodName;

        public AppliedPoint(ulong pointKey, int[] globalIndices, string typeName, string methodName)
        {
            PointKey = pointKey;
            On = true;
            GlobalIndices = globalIndices;
            TypeName = typeName;
            MethodName = methodName;
        }
    }

    private sealed class ReferenceComparer : IEqualityComparer<DistroXmlRuntimePoint>
    {
        public static readonly ReferenceComparer Instance = new ReferenceComparer();

        public bool Equals(DistroXmlRuntimePoint x, DistroXmlRuntimePoint y) => ReferenceEquals(x, y);

        public int GetHashCode(DistroXmlRuntimePoint obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
