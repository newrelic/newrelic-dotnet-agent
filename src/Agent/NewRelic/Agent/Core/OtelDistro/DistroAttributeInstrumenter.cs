// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Makes NR <c>[Transaction]</c>/<c>[Trace]</c> attributes work in OTel distro mode, one AppDomain at a time. Per loaded
/// assembly (<see cref="OnAssemblyLoaded"/>): filter -> scan -> check each method on the loaded assembly -> assign the
/// methods to process-wide batches -> per batch: append run-time sites, write and load the batch's companion -> register
/// native definitions for the batches this call created. <see cref="Resolve"/> builds, on request, a companion for a batch
/// another AppDomain registered. Neither ever throws.
/// </summary>
/// <remarks>
/// <para><b>Batches and the two-builds rule.</b> A companion is per (assembly identity, batch number) and holds one
/// integration type for EVERY method of the batch, whichever build of the identity this AppDomain loaded, because native
/// definitions are process-wide and a rewritten method must always bind. A method attributed and instrumentable in this
/// AppDomain's build gets an on site; any other batch method gets an off site (default tracer factory, flags 0), which
/// the call path gates off before any tracer runs.</para>
/// <para><b>Order.</b> The companion is loaded before its definitions are registered, because registration blocks on
/// native ReJIT and the first rewritten call must find it loaded.</para>
/// <para><b>Locks and re-entrancy.</b> <c>_gate</c> covers only in-memory maps. A per-companion lock serializes building
/// one companion (it covers only appending sites, writing and <see cref="IDistroCompanionHost.Load"/>). No lock is held
/// across <see cref="IDistroCompanionHost.Register"/> or the batch registry (remoting). Loads caused by our own work on the
/// handling thread (a companion, a parameter type's assembly) raise <c>AssemblyLoad</c> re-entrantly: a thread-static
/// guard defers them, and they are handled after the current work, outside every lock (companions are dropped by the
/// <c>NewRelic.</c> prefix filter first).</para>
/// <para><b>Coordinator failure.</b> When the process-wide registry throws (or assigns nothing for a non-empty request),
/// this AppDomain switches to its local registry for good, with one Warn. Batches the coordinator assigned before the
/// switch keep their numbers and companions here; a later local batch that reuses one of those numbers with other
/// methods is not built or registered (its methods are Warned), since it would bind to the wrong types. Across
/// AppDomains a local registry cannot keep different builds of one identity consistent; that residue is the cost of
/// losing the coordinator.</para>
/// <para><b>Version-pinned definitions.</b> Every definition's version range is the identity's own version (min = max =
/// major.minor.build), since OTel keeps the first definition registered per (module, method) and a companion is per
/// identity: another version of the same simple name (two IIS apps in one pool, two load contexts in one process) gets its
/// own identity, batches and definitions. Residue: OTel compares major.minor.build only, so two identities that differ
/// only in revision or public key token still share one definition per method (the first registered wins; with the
/// coordinator both identities' companions are built, but the other identity's methods bind to the first identity's
/// types and sites). With the local registry, two different builds of one same-version identity in two AppDomains stay
/// the cross-domain residue described under coordinator failure.</para>
/// <para><b>Build failures.</b> A companion that cannot be written or loaded here (deterministic, so never retried) leaves
/// the methods another AppDomain registered for that batch rewritten but unbound in this AppDomain (the Review Focus 4
/// residue of never throwing on a failed build).</para>
/// </remarks>
public sealed class DistroAttributeInstrumenter
{
    /// <summary>The tracer factory the profiler sets for attribute points; Core routes <c>[Transaction]</c> from it.</summary>
    public const string TracerFactoryName = "NewRelic.Agent.Core.Tracer.Factories.DefaultTracerFactory";

    private const string AgentApiAssemblyName = "NewRelic.Api.Agent";

    private static readonly object HandledMarker = new object();

    private readonly IDistroCompanionHost _host;
    private readonly IDistroAttributeBatches _localFallback;
    private readonly DistroRuntimeSites _runtimeSites;
    private readonly DistroSiteDirectory _directory;
    private readonly DistroCallTargetReference _callTarget;
    private readonly string _otelAssemblyFullName;
    private readonly DistroStrongNameSigner _signer;
    private readonly bool _strongNamedTargetsNeedSigner;

    private readonly object _gate = new object();
    private readonly ConditionalWeakTable<Assembly, object> _handled = new ConditionalWeakTable<Assembly, object>();
    private readonly Dictionary<string, AssemblyView> _viewsByIdentity = new Dictionary<string, AssemblyView>(StringComparer.Ordinal);
    private readonly Dictionary<string, CompanionEntry> _companions = new Dictionary<string, CompanionEntry>(StringComparer.Ordinal);

    [ThreadStatic]
    private static bool _busy;

    [ThreadStatic]
    private static List<KeyValuePair<DistroAttributeInstrumenter, Assembly>> _deferred;

    // Swapped once, to _localFallback, when the process-wide registry fails.
    private IDistroAttributeBatches _batches;

    /// <param name="host">The plugin's runtime and OTel access.</param>
    /// <param name="batches">The process-wide batch registry (the coordinator), or the local one when there is none.</param>
    /// <param name="localFallback">This AppDomain's registry, used for good once <paramref name="batches"/> fails.</param>
    /// <param name="runtimeSites">Where attribute sites are appended.</param>
    /// <param name="directory">The global site index space the companion types bake in (ruling R2).</param>
    /// <param name="callTarget">The plugin's <c>DistroCallTarget</c>.</param>
    /// <param name="otelAssemblyFullName">The assembly defining <c>CallTargetState</c>/<c>CallTargetReturn</c>.</param>
    /// <param name="signerOrNull">Strong-names companions (the plugin passes one on .NET Framework only); null writes them unsigned.</param>
    public DistroAttributeInstrumenter(
        IDistroCompanionHost host,
        IDistroAttributeBatches batches,
        IDistroAttributeBatches localFallback,
        DistroRuntimeSites runtimeSites,
        DistroSiteDirectory directory,
        DistroCallTargetReference callTarget,
        string otelAssemblyFullName,
        DistroStrongNameSigner signerOrNull)
        : this(host, batches, localFallback, runtimeSites, directory, callTarget, otelAssemblyFullName, signerOrNull, strongNamedTargetsNeedSigner: false)
    {
    }

    /// <param name="host">The plugin's runtime and OTel access.</param>
    /// <param name="batches">The process-wide batch registry (the coordinator), or the local one when there is none.</param>
    /// <param name="localFallback">This AppDomain's registry, used for good once <paramref name="batches"/> fails.</param>
    /// <param name="runtimeSites">Where attribute sites are appended.</param>
    /// <param name="directory">The global site index space the companion types bake in (ruling R2).</param>
    /// <param name="callTarget">The plugin's <c>DistroCallTarget</c>.</param>
    /// <param name="otelAssemblyFullName">The assembly defining <c>CallTargetState</c>/<c>CallTargetReturn</c>.</param>
    /// <param name="signerOrNull">Strong-names companions; null writes them unsigned.</param>
    /// <param name="strongNamedTargetsNeedSigner">
    /// True on .NET Framework, where a strong-named assembly's rewritten method cannot bind an unsigned companion
    /// (0x80131044, a throw at JIT): with no signer, strong-named assemblies are then not instrumented at all.
    /// </param>
    public DistroAttributeInstrumenter(
        IDistroCompanionHost host,
        IDistroAttributeBatches batches,
        IDistroAttributeBatches localFallback,
        DistroRuntimeSites runtimeSites,
        DistroSiteDirectory directory,
        DistroCallTargetReference callTarget,
        string otelAssemblyFullName,
        DistroStrongNameSigner signerOrNull,
        bool strongNamedTargetsNeedSigner)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _batches = batches ?? throw new ArgumentNullException(nameof(batches));
        _localFallback = localFallback ?? throw new ArgumentNullException(nameof(localFallback));
        _runtimeSites = runtimeSites ?? throw new ArgumentNullException(nameof(runtimeSites));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _callTarget = callTarget ?? throw new ArgumentNullException(nameof(callTarget));
        _otelAssemblyFullName = otelAssemblyFullName ?? throw new ArgumentNullException(nameof(otelAssemblyFullName));
        _signer = signerOrNull;
        _strongNamedTargetsNeedSigner = strongNamedTargetsNeedSigner;
    }

    /// <summary>The embedded companion key, or null (one Warn) when it cannot be loaded. Never throws.</summary>
    public static DistroStrongNameSigner TryLoadEmbeddedSigner() => TryCreateSigner(DistroStrongNameSigner.FromEmbeddedKey);

    /// <summary>Runs <paramref name="factory"/>; on any failure returns null (unsigned companions) with one Warn. Never throws.</summary>
    public static DistroStrongNameSigner TryCreateSigner(Func<DistroStrongNameSigner> factory)
    {
        try
        {
            if (factory == null)
            {
                throw new ArgumentNullException(nameof(factory));
            }

            return factory();
        }
        catch (Exception ex)
        {
            DistroAttributeDiagnostics.ReportSignerUnavailable(DistroAttributeDiagnostics.Describe(ex));
            return null;
        }
    }

    /// <summary>
    /// Handles an <c>AssemblyLoad</c> (or one assembly of the already-loaded set): instruments its attributed methods once.
    /// Ignores null, dynamic and <c>System.</c>/<c>Microsoft.</c>/<c>NewRelic.</c> assemblies. Never throws.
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
                // Raised by our own work on this thread. A cheap name check first, so our companions are simply dropped.
                if (DistroAttributeScanner.MayHaveAttributes(assembly.GetName().Name))
                {
                    (_deferred ??= new List<KeyValuePair<DistroAttributeInstrumenter, Assembly>>()).Add(new KeyValuePair<DistroAttributeInstrumenter, Assembly>(this, assembly));
                }

                return;
            }

            RunGuarded(() =>
            {
                HandleSafely(assembly);
                return true;
            });
        }
        catch (Exception ex)
        {
            DistroAttributeDiagnostics.ReportHandlerFailed(DistroAttributeDiagnostics.Describe(ex));
        }
    }

    /// <summary>
    /// The companion named <paramref name="requestedAssemblyName"/> (simple or display name), built from this AppDomain's
    /// loaded assembly of that identity when not built yet (every site off when none is loaded); null when the name is not
    /// a companion name, the batch is unknown, or it cannot be built. Never throws.
    /// </summary>
    public Assembly Resolve(string requestedAssemblyName)
    {
        try
        {
            if (!DistroAttributeNames.TryParseCompanionName(requestedAssemblyName, out var identityHash, out var batchNumber))
            {
                return null;
            }

            return RunGuarded(() => ResolveCore(identityHash, batchNumber));
        }
        catch (Exception ex)
        {
            DistroAttributeDiagnostics.ReportCompanionNotBuilt(requestedAssemblyName, DistroAttributeDiagnostics.Describe(ex));
            return null;
        }
    }

    private static T RunGuarded<T>(Func<T> work)
    {
        if (_busy)
        {
            return work();
        }

        _busy = true;
        try
        {
            return work();
        }
        finally
        {
            // Loads our work caused, handled now: still on this thread, after every lock was released.
            var deferred = _deferred;
            while (deferred != null && deferred.Count > 0)
            {
                var next = deferred[0];
                deferred.RemoveAt(0);
                next.Key.HandleSafely(next.Value);
            }

            _busy = false;
        }
    }

    private void HandleSafely(Assembly assembly)
    {
        try
        {
            Handle(assembly);
        }
        catch (Exception ex)
        {
            DistroAttributeDiagnostics.ReportHandlerFailed(DistroAttributeDiagnostics.Describe(ex));
        }
    }

    private void Handle(Assembly assembly)
    {
        var name = assembly.GetName();
        if (!DistroAttributeScanner.MayHaveAttributes(name.Name))
        {
            return;
        }

        lock (_gate)
        {
            if (_handled.TryGetValue(assembly, out _))
            {
                return;
            }

            _handled.Add(assembly, HandledMarker);
        }

        var identityHash = DistroAttributeNames.IdentityHash(name);
        var displayName = name.FullName;

        if (_strongNamedTargetsNeedSigner && _signer == null && IsStrongNamed(name))
        {
            // M5: its rewritten methods could not bind an unsigned companion. Warn only when it references the agent API.
            const string reason = "it is strong-named and attribute companions cannot be strong-named here (no signing key), so its rewritten methods could not bind them";
            if (ReferencesAgentApi(assembly))
            {
                DistroAttributeDiagnostics.ReportNotScanned(displayName, reason);
            }
            else
            {
                DistroAttributeDiagnostics.ReportNotScannedUnlikelyAttributed(displayName, reason);
            }

            return;
        }

        var scanWatch = Stopwatch.StartNew();
        var scanned = ScanLoaded(assembly, displayName);
        if (scanned == null || scanned.Count == 0)
        {
            return;
        }

        var view = BuildView(assembly, scanned, out var skipped);
        scanWatch.Stop();
        lock (_gate)
        {
            if (!_viewsByIdentity.ContainsKey(identityHash))
            {
                _viewsByIdentity.Add(identityHash, view);
            }
        }

        var skippedCount = skipped.Count;
        foreach (var skip in skipped)
        {
            DistroAttributeDiagnostics.ReportMethodNotInstrumented(skip.Key.TypeName, skip.Key.MethodName, skip.Key.ParameterTypeNames, skip.Value);
        }

        var instrumented = 0;
        var companionNames = new List<string>();
        var buildWatch = new Stopwatch();
        var registerWatch = new Stopwatch();
        if (view.Methods.Count > 0)
        {
            var requested = new List<DistroAttributeBatchMethod>(view.Methods.Count);
            foreach (var method in view.Methods)
            {
                requested.Add(new DistroAttributeBatchMethod(DistroAttributeNames.MethodKey(method), method.Arity, method.TypeName, method.MethodName, method.ParameterTypeNames));
            }

            registerWatch.Start();
            var batches = AssignBatches(identityHash, requested);
            registerWatch.Stop();

            var assigned = new HashSet<string>(StringComparer.Ordinal);
            var instrumentedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var batch in batches)
            {
                var ours = new List<DistroAttributedMethod>();
                foreach (var batchMethod in batch.Methods)
                {
                    assigned.Add(batchMethod.MethodKey);
                    if (view.ByKey.TryGetValue(batchMethod.MethodKey, out var method))
                    {
                        ours.Add(method);
                    }
                }

                var companionName = DistroAttributeNames.CompanionName(identityHash, batch.Batch);
                buildWatch.Start();
                var companion = GetOrBuild(identityHash, batch, view, out var built, out var failure, out var onKeys);
                buildWatch.Stop();
                if (companion == null)
                {
                    if (built)
                    {
                        DistroAttributeDiagnostics.ReportCompanionNotBuilt(companionName, failure);
                    }

                    var reason = "companion " + companionName + " not available" + (built ? string.Empty : " (" + failure + ")");
                    skippedCount += Skip(ours, reason);
                    continue;
                }

                companionNames.Add(companionName);
                if (batch.IsNew)
                {
                    registerWatch.Start();
                    var registered = Register(ours, name.Version, companion.FullName, out var registerFailure);
                    registerWatch.Stop();
                    if (!registered)
                    {
                        skippedCount += Skip(ours, "registration failed: " + registerFailure);
                        continue;
                    }
                }

                // Instrumented means on in this AppDomain's companion. A companion built here before this assembly was
                // scanned (on request, with no loaded build to read) has these sites off for good.
                var off = new List<DistroAttributedMethod>();
                foreach (var method in ours)
                {
                    var key = DistroAttributeNames.MethodKey(method);
                    if (onKeys.Contains(key))
                    {
                        instrumented++;
                        instrumentedKeys.Add(key);
                    }
                    else
                    {
                        off.Add(method);
                    }
                }

                skippedCount += Skip(off, "companion " + companionName + " was built before this assembly was scanned; its site is off");
            }

            foreach (var method in view.Methods)
            {
                if (!assigned.Contains(DistroAttributeNames.MethodKey(method)))
                {
                    skippedCount++;
                    DistroAttributeDiagnostics.ReportMethodNotInstrumented(method.TypeName, method.MethodName, method.ParameterTypeNames, "not assigned to a companion batch");
                }
            }

            foreach (var method in view.Shared)
            {
                if (instrumentedKeys.Contains(DistroAttributeNames.MethodKey(method)))
                {
                    instrumented++;
                    DistroAttributeDiagnostics.ReportMethodSharedDefinition(method.TypeName, method.MethodName, method.ParameterTypeNames);
                }
                else
                {
                    skippedCount++;
                    DistroAttributeDiagnostics.ReportMethodNotInstrumented(method.TypeName, method.MethodName, method.ParameterTypeNames, "shares the definition of an overload that was not instrumented");
                }
            }
        }

        DistroAttributeDiagnostics.ReportAssembly(
            displayName,
            instrumented,
            skippedCount,
            companionNames.Count == 0 ? "none" : string.Join(",", companionNames),
            scanWatch.Elapsed.TotalMilliseconds,
            buildWatch.Elapsed.TotalMilliseconds,
            registerWatch.Elapsed.TotalMilliseconds);
    }

    private static bool IsStrongNamed(AssemblyName name)
    {
        var token = name.GetPublicKeyToken();
        return token != null && token.Length > 0;
    }

    private static int Skip(List<DistroAttributedMethod> methods, string reason)
    {
        foreach (var method in methods)
        {
            DistroAttributeDiagnostics.ReportMethodNotInstrumented(method.TypeName, method.MethodName, method.ParameterTypeNames, reason);
        }

        return methods.Count;
    }

    private Assembly ResolveCore(string identityHash, int batchNumber)
    {
        var companionName = DistroAttributeNames.CompanionName(identityHash, batchNumber);
        lock (_gate)
        {
            if (_companions.TryGetValue(companionName, out var cached) && cached.Done)
            {
                return cached.Assembly;
            }
        }

        var batch = GetBatch(identityHash, batchNumber);
        if (batch == null)
        {
            return null;
        }

        var companion = GetOrBuild(identityHash, batch, GetOrCreateView(identityHash), out var built, out var failure, out _);
        if (built)
        {
            if (companion == null)
            {
                DistroAttributeDiagnostics.ReportCompanionNotBuilt(companionName, failure);
            }
            else
            {
                DistroAttributeDiagnostics.ReportCompanionBuiltOnRequest(companionName, CountOn(companionName), batch.Methods.Count);
            }
        }

        return companion;
    }

    private int CountOn(string companionName)
    {
        lock (_gate)
        {
            return _companions[companionName].OnKeys.Count;
        }
    }

    // ---- scanning ----

    private IReadOnlyList<DistroAttributedMethod> ScanLoaded(Assembly assembly, string displayName)
    {
        Stream image;
        try
        {
            image = _host.OpenImage(assembly);
        }
        catch (Exception ex)
        {
            DistroAttributeDiagnostics.ReportNotScanned(displayName, "no readable image (" + DistroAttributeDiagnostics.Describe(ex) + ")");
            return null;
        }

        if (image == null)
        {
            // Ruling R11: Warn only when the assembly references the NR agent API (it likely has attributed methods we
            // cannot see); otherwise Debug. OTel's Loader is byte-loaded in every .NET Framework process.
            if (ReferencesAgentApi(assembly))
            {
                DistroAttributeDiagnostics.ReportNotScanned(displayName, "no readable image");
            }
            else
            {
                DistroAttributeDiagnostics.ReportNotScannedUnlikelyAttributed(displayName, "no readable image");
            }

            return null;
        }

        try
        {
            using (image)
            {
                return DistroAttributeScanner.Scan(image);
            }
        }
        catch (Exception ex)
        {
            DistroAttributeDiagnostics.ReportNotScanned(displayName, DistroAttributeDiagnostics.Describe(ex));
            return null;
        }
    }

    // Whether the assembly references an assembly named NewRelic.Api.Agent (manifest metadata only, nothing is loaded).
    // True when the references cannot be read: the Warn is the safe side.
    private static bool ReferencesAgentApi(Assembly assembly)
    {
        try
        {
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (string.Equals(reference.Name, AgentApiAssemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    // The instrumentable methods of this AppDomain's build, in scan order; everything else with its reason.
    // Methods that share another attributed overload's definition go to view.Shared, not to the instrumentable list.
    private static AssemblyView BuildView(Assembly assembly, IReadOnlyList<DistroAttributedMethod> scanned, out List<KeyValuePair<DistroAttributedMethod, string>> skipped)
    {
        var view = new AssemblyView();
        var typeNames = new HashSet<string>(StringComparer.Ordinal);
        skipped = new List<KeyValuePair<DistroAttributedMethod, string>>();

        // Load-time check first, for every method the scan let through. The one definition of a key rewrites every member
        // sharing it, so when ANY member fails, the whole key is dropped (owner too): a rewritten ref-struct method could
        // fail at JIT in the customer app.
        var loadReasons = new string[scanned.Count];
        var membersByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var failedKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < scanned.Count; i++)
        {
            var method = scanned[i];
            if (method.SkipReason != null)
            {
                continue;
            }

            var key = DistroAttributeNames.MethodKey(method);
            membersByKey[key] = membersByKey.TryGetValue(key, out var members) ? members + 1 : 1;
            loadReasons[i] = DistroLoadedMethodCheck.Verify(assembly, method);
            if (loadReasons[i] != null && !failedKeys.ContainsKey(key))
            {
                failedKeys.Add(key, loadReasons[i]);
            }
        }

        for (var i = 0; i < scanned.Count; i++)
        {
            var method = scanned[i];
            var reason = method.SkipReason ?? loadReasons[i];
            var key = DistroAttributeNames.MethodKey(method);
            if (method.SkipReason == null && membersByKey[key] > 1 && failedKeys.TryGetValue(key, out var groupReason))
            {
                reason = "overloads share a printed signature (" + string.Join(",", method.ParameterTypeNames) + "); not instrumented ("
                    + (loadReasons[i] ?? "another overload: " + groupReason) + ")";
            }

            if (reason == null && method.SharesDefinition)
            {
                view.Shared.Add(method);
                continue;
            }

            // Same keys never get here (the scanner groups them), so only a 64-bit hash collision of two keys does.
            if (reason == null && !typeNames.Add(DistroAttributeNames.IntegrationTypeName(key)))
            {
                reason = "integration type name collides with another attributed method's (hash collision)";
            }

            if (reason != null)
            {
                skipped.Add(new KeyValuePair<DistroAttributedMethod, string>(method, reason));
                continue;
            }

            view.Methods.Add(method);
            view.ByKey.Add(key, method);
        }

        return view;
    }

    private AssemblyView GetOrCreateView(string identityHash)
    {
        lock (_gate)
        {
            if (_viewsByIdentity.TryGetValue(identityHash, out var existing))
            {
                return existing;
            }
        }

        Assembly assembly;
        try
        {
            assembly = _host.FindLoaded(identityHash);
        }
        catch (Exception)
        {
            // Treated as not loaded here: every site off still binds.
            assembly = null;
        }

        if (assembly == null)
        {
            return null;
        }

        var scanned = ScanLoaded(assembly, assembly.GetName().FullName);
        if (scanned == null)
        {
            return null;
        }

        var view = BuildView(assembly, scanned, out _);
        lock (_gate)
        {
            if (_viewsByIdentity.TryGetValue(identityHash, out var raced))
            {
                return raced;
            }

            _viewsByIdentity.Add(identityHash, view);
            return view;
        }
    }

    // ---- batches ----

    private IReadOnlyList<DistroAttributeBatch> AssignBatches(string identityHash, IReadOnlyList<DistroAttributeBatchMethod> methods)
    {
        var active = Volatile.Read(ref _batches);
        if (active != _localFallback)
        {
            string reason;
            try
            {
                var result = active.Assign(identityHash, methods);
                if (result != null && result.Count > 0)
                {
                    return result;
                }

                reason = "it assigned no batches";
            }
            catch (Exception ex)
            {
                reason = DistroAttributeDiagnostics.Describe(ex);
            }

            SwitchToLocal(reason);
        }

        return _localFallback.Assign(identityHash, methods);
    }

    private DistroAttributeBatch GetBatch(string identityHash, int batchNumber)
    {
        var active = Volatile.Read(ref _batches);
        if (active != _localFallback)
        {
            try
            {
                return active.Get(identityHash, batchNumber);
            }
            catch (Exception ex)
            {
                SwitchToLocal(DistroAttributeDiagnostics.Describe(ex));
            }
        }

        return _localFallback.Get(identityHash, batchNumber);
    }

    private void SwitchToLocal(string reason)
    {
        if (Interlocked.Exchange(ref _batches, _localFallback) != _localFallback)
        {
            DistroAttributeDiagnostics.ReportCoordinatorUnavailable(reason);
        }
    }

    // ---- companions ----

    // Returns this AppDomain's companion for the batch, building it (once per name) when needed. built: this call did the
    // build. failure: why there is no companion.
    private Assembly GetOrBuild(string identityHash, DistroAttributeBatch batch, AssemblyView view, out bool built, out string failure, out HashSet<string> onKeys)
    {
        var companionName = DistroAttributeNames.CompanionName(identityHash, batch.Batch);
        var keys = new string[batch.Methods.Count];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = batch.Methods[i].MethodKey;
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

        // Serializes building this one companion. Write and Load run under it; Load may raise AssemblyLoad (deferred by
        // the guard) or AssemblyResolve for the companion's references (not companion names, so no lock is taken).
        lock (entry)
        {
            built = false;
            onKeys = entry.OnKeys;
            if (entry.Building)
            {
                // The lock is re-entrant: this thread is inside this companion's own Write/Load. Building it again
                // would load a second copy; the outer build finishes it.
                failure = "requested again while it is being built";
                return null;
            }

            if (!entry.Done)
            {
                entry.Building = true;
                try
                {
                    Build(entry, companionName, batch, view);
                }
                finally
                {
                    entry.Building = false;
                }

                entry.Keys = keys;
                entry.Done = true;
                built = true;
            }
            else if (!SameKeys(entry.Keys, keys))
            {
                failure = "already built here with other methods; batch numbers changed when the coordinator became unavailable";
                return null;
            }

            failure = entry.Failure;
            onKeys = entry.OnKeys;
            return entry.Assembly;
        }
    }

    private void Build(CompanionEntry entry, string companionName, DistroAttributeBatch batch, AssemblyView view)
    {
        try
        {
            var count = batch.Methods.Count;
            var sites = new (DistroInstrumentationSite Site, bool On)[count];
            for (var i = 0; i < count; i++)
            {
                var batchMethod = batch.Methods[i];
                if (view != null && view.ByKey.TryGetValue(batchMethod.MethodKey, out var attributed))
                {
                    sites[i] = (OnSite(attributed, batchMethod.MethodKey), true);
                    entry.OnKeys.Add(batchMethod.MethodKey);
                }
                else
                {
                    sites[i] = (OffSite(batchMethod), false);
                }
            }

            // Ruling R9: one copy for the whole batch. Ruling R2: the types bake in the GLOBAL index.
            var first = _runtimeSites.AppendRange(sites);
            var types = new DistroCompanionType[count];
            for (var i = 0; i < count; i++)
            {
                var batchMethod = batch.Methods[i];
                types[i] = new DistroCompanionType(DistroAttributeNames.IntegrationTypeName(batchMethod.MethodKey), batchMethod.Arity, _directory.ToGlobalIndex(first + i));
            }

            var image = DistroCompanionWriter.Write(companionName, types, _callTarget, _otelAssemblyFullName, _signer);
            entry.Assembly = _host.Load(image);
            if (entry.Assembly == null)
            {
                entry.Failure = "the host did not load it";
            }
        }
        catch (Exception ex)
        {
            entry.Assembly = null;
            entry.Failure = DistroAttributeDiagnostics.Describe(ex);
        }
    }

    private static DistroInstrumentationSite OnSite(DistroAttributedMethod method, string methodKey) =>
        new DistroInstrumentationSite(
            TracerFactoryName,
            null,
            method.TracerFlags,
            method.AssemblyName,
            method.TypeName,
            method.MethodName,
            string.Join(",", method.ParameterTypeNames),
            DistroAttributeNames.FunctionId(methodKey),
            0,
            -1,
            defaultOff: false,
            logForwarding: false);

    // A batch method this AppDomain's build does not attribute: present so the rewritten method binds, gated off.
    private static DistroInstrumentationSite OffSite(DistroAttributeBatchMethod method)
    {
        var bar = method.MethodKey.IndexOf('|');
        return new DistroInstrumentationSite(
            TracerFactoryName,
            null,
            0u,
            bar > 0 ? method.MethodKey.Substring(0, bar) : method.MethodKey,
            method.TypeName,
            method.MethodName,
            string.Join(",", method.ParameterTypeNames),
            DistroAttributeNames.FunctionId(method.MethodKey),
            0,
            -1,
            defaultOff: true,
            logForwarding: false);
    }

    // I1: each definition matches only this identity's version (major.minor.build; OTel ignores the revision). OTel keeps
    // the FIRST definition registered per (module, method), so a version-agnostic one would claim the methods of every
    // other version of the same simple name for this identity's companion.
    private bool Register(List<DistroAttributedMethod> methods, Version version, string companionFullName, out string failure)
    {
        try
        {
            // A loaded assembly's version always has four parts, each 0..65535 (metadata stores them as ushort).
            var major = (ushort)version.Major;
            var minor = (ushort)version.Minor;
            var build = (ushort)version.Build;
            var definitions = new DistroCallTargetDefinition[methods.Count];
            for (var i = 0; i < definitions.Length; i++)
            {
                var method = methods[i];
                var signature = new string[method.ParameterTypeNames.Length + 1];
                signature[0] = "_";
                Array.Copy(method.ParameterTypeNames, 0, signature, 1, method.ParameterTypeNames.Length);
                definitions[i] = new DistroCallTargetDefinition(method.AssemblyName, method.TypeName, method.MethodName, signature, DistroAttributeNames.IntegrationTypeName(DistroAttributeNames.MethodKey(method)),
                    major, minor, build, major, minor, build);
            }

            if (_host.Register(definitions, companionFullName, out failure))
            {
                return true;
            }

            failure ??= "no reason given";
            return false;
        }
        catch (Exception ex)
        {
            failure = DistroAttributeDiagnostics.Describe(ex);
            return false;
        }
    }

    private static bool SameKeys(string[] a, string[] b)
    {
        if (a.Length != b.Length)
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

    /// <summary>This AppDomain's instrumentable attributed methods of one loaded build, by method key.</summary>
    private sealed class AssemblyView
    {
        public List<DistroAttributedMethod> Methods { get; } = new List<DistroAttributedMethod>();

        /// <summary>Attributed overloads instrumented under another method's shared definition (same method key).</summary>
        public List<DistroAttributedMethod> Shared { get; } = new List<DistroAttributedMethod>();

        public Dictionary<string, DistroAttributedMethod> ByKey { get; } = new Dictionary<string, DistroAttributedMethod>(StringComparer.Ordinal);
    }

    /// <summary>One companion name in this AppDomain: built once, then fixed.</summary>
    private sealed class CompanionEntry
    {
        public volatile bool Done;

        public bool Building { get; set; }

        public string[] Keys { get; set; }

        public Assembly Assembly { get; set; }

        public string Failure { get; set; }

        public HashSet<string> OnKeys { get; } = new HashSet<string>(StringComparer.Ordinal);
    }
}
