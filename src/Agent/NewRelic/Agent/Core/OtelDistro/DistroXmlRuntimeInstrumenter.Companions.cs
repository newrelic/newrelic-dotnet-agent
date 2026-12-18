// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The companion + coordinator side of <see cref="DistroXmlRuntimeInstrumenter"/>: resolving a loaded assembly's points,
/// the precedence partition, building and registering one companion per point's eligible methods, and the batch
/// coordinator with its local fallback. The diff/state/apply side is in the main partial.
/// </summary>
public sealed partial class DistroXmlRuntimeInstrumenter
{
    // ---- add (resolve + register) ----

    private AddCounts ApplyAddsForAssembly(Assembly assembly, List<DistroXmlRuntimePoint> points)
    {
        var counts = new AddCounts { Unmatched = new List<DistroXmlRuntimePoint>() };

        var resolved = ResolveAgainst(assembly, points);
        if (resolved == null)
        {
            // No readable image: every point stays pending (retry on the next load or apply).
            counts.Unmatched.AddRange(points);
            return counts;
        }

        var resolvedByPoint = GroupByPoint(resolved);
        var identityHash = DistroAttributeNames.IdentityHash(assembly.GetName());

        // Partition each matched point into its eligible methods (per-point unsupported / precedence accounting). A
        // point with no eligible method is settled here (pend-if-suppressed, else drop); every point that has at least
        // one eligible method is coalesced, with all the others for this assembly this pass, into ONE batch below -- one
        // companion per returned batch and ONE native registration per batch, as the attribute path does.
        var eligibleByPoint = new Dictionary<DistroXmlRuntimePoint, List<DistroResolvedXmlPoint>>(ReferenceComparer.Instance);
        foreach (var point in points)
        {
            if (!resolvedByPoint.TryGetValue(point, out var methods))
            {
                // Not in this build of the assembly; may match another identity or a later build.
                counts.Unmatched.Add(point);
                continue;
            }

            var eligible = new List<DistroResolvedXmlPoint>();
            var suppressedAny = false;
            foreach (var method in methods)
            {
                if (method.SkipReason != null)
                {
                    DistroXmlRuntimeDiagnostics.ReportUnsupported(point.TypeName, method.Point.MethodName, method.ParameterTypeNames, method.SkipReason);
                    counts.Skipped++;
                    continue;
                }

                var decision = _precedence.Check(method);
                if (!decision.Allowed)
                {
                    DistroXmlRuntimeDiagnostics.ReportPrecedenceSuppressed(point.TypeName, method.Point.MethodName, method.ParameterTypeNames, point.TracerFactoryName, decision.OwnerKind, decision.OwnerId);
                    counts.Suppressed++;
                    suppressedAny = true;
                    continue;
                }

                eligible.Add(method);
            }

            if (eligible.Count == 0)
            {
                // Suppressed points stay pending so a later disable of the owner makes them eligible; purely unsupported
                // points are deterministic and drop out of pending.
                lock (_gate)
                {
                    if (suppressedAny)
                    {
                        _pending[point.MethodKeyHash] = point;
                    }
                    else
                    {
                        _pending.Remove(point.MethodKeyHash);
                    }
                }

                continue;
            }

            eligibleByPoint[point] = eligible;
        }

        if (eligibleByPoint.Count > 0)
        {
            counts.Added += ApplyPointsBatched(identityHash, eligibleByPoint);
        }

        return counts;
    }

    // Coalesces every eligible method of all the pass's allowed points for one assembly into ONE AssignBatches call, so
    // the whole set shares one companion per returned batch (built once through the shared DistroCompanionCache) and ONE
    // native registration per batch -- per-assembly batching, as for attributes, instead of one companion + one registration per
    // point. A point turns on (all its sites at once) only when every one of its methods is in a batch that
    // both built and registered; a failed batch leaves every point that has a method in it pending, with no site turned
    // on, so a later pass retries with no half-on residue. Returns the number of points newly turned on.
    private int ApplyPointsBatched(string identityHash, Dictionary<DistroXmlRuntimePoint, List<DistroResolvedXmlPoint>> eligibleByPoint)
    {
        var resolvedByKey = new Dictionary<string, DistroResolvedXmlPoint>(StringComparer.Ordinal);
        var batchMethods = new List<DistroAttributeBatchMethod>();
        foreach (var entry in eligibleByPoint)
        {
            var point = entry.Key;
            foreach (var method in entry.Value)
            {
                if (resolvedByKey.ContainsKey(method.MethodKey))
                {
                    continue;
                }

                resolvedByKey.Add(method.MethodKey, method);
                batchMethods.Add(new DistroAttributeBatchMethod(method.MethodKey, method.Arity, point.TypeName, point.MethodName, method.ParameterTypeNames));
            }
        }

        // AssignBatches never returns null (its contract), and an empty result falls through to phase 2, which pends
        // every point whose sites it could not turn on -- no separate empty-batch branch is needed.
        var batches = AssignBatches(identityHash, batchMethods);

        // Phase 1: build and register each batch once. Record the global index + real site of every method a batch
        // built, and mark every method of a failed batch so its points stay pending with nothing turned on.
        var onByKey = new Dictionary<string, OnSite>(StringComparer.Ordinal);
        var failedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in batches)
        {
            var companionName = DistroAttributeNames.CompanionName(identityHash, batch.Batch);
            var build = _cache.GetOrBuild(companionName, batch.Methods);
            if (build.Assembly == null)
            {
                if (build.Built)
                {
                    DistroXmlRuntimeDiagnostics.ReportApplyFailed("companion " + companionName + " not built: " + (build.Failure ?? "no reason given"));
                }

                FailBatch(batch, failedKeys);
                continue;
            }

            // Only this AppDomain's own eligible methods in the batch are registered (another domain registered the
            // rest); the others stay no-op sites so their rewritten methods still bind here.
            var definitions = new List<DistroCallTargetDefinition>();
            foreach (var batchMethod in batch.Methods)
            {
                if (resolvedByKey.TryGetValue(batchMethod.MethodKey, out var method))
                {
                    definitions.Add(method.Definition);
                }
            }

            if (definitions.Count > 0 && !AlreadyRegistered(companionName))
            {
                if (!RegisterDefinitions(definitions.ToArray(), build.Assembly.FullName))
                {
                    FailBatch(batch, failedKeys);
                    continue;
                }

                MarkRegistered(companionName);
            }

            foreach (var batchMethod in batch.Methods)
            {
                if (resolvedByKey.TryGetValue(batchMethod.MethodKey, out var method) && build.IndexByKey != null && build.IndexByKey.TryGetValue(batchMethod.MethodKey, out var globalIndex))
                {
                    onByKey[batchMethod.MethodKey] = new OnSite(globalIndex, method.Site);
                }
            }
        }

        // Phase 2: turn a point on only if none of its methods landed in a failed batch and at least one resolved to a
        // site. Deferring the turn-on to here keeps a point whose methods span a good and a failed batch from going
        // half-on, so the whole point stays pending and a later pass re-registers it cleanly.
        var added = 0;
        foreach (var entry in eligibleByPoint)
        {
            var point = entry.Key;
            var toTurnOn = new List<OnSite>(entry.Value.Count);
            var pointFailed = false;
            foreach (var method in entry.Value)
            {
                if (failedKeys.Contains(method.MethodKey))
                {
                    pointFailed = true;
                    break;
                }

                if (onByKey.TryGetValue(method.MethodKey, out var site))
                {
                    toTurnOn.Add(site);
                }
            }

            if (pointFailed || toTurnOn.Count == 0)
            {
                Pend(point);
                continue;
            }

            var onIndices = new int[toTurnOn.Count];
            for (var i = 0; i < toTurnOn.Count; i++)
            {
                _directory.Replace(toTurnOn[i].GlobalIndex, toTurnOn[i].Site, true);
                onIndices[i] = toTurnOn[i].GlobalIndex;
            }

            lock (_gate)
            {
                _applied[point.MethodKeyHash] = new AppliedPoint(point.PointKey, onIndices, point.TypeName, point.MethodName);
                _pending.Remove(point.MethodKeyHash);
            }

            added++;
        }

        return added;
    }

    // Marks every method of a failed batch (build or registration), so each point with a method in it stays pending and
    // none of its sites turn on. Phase 2 only consults this for the points' own methods, so marking the whole batch
    // (never any foreign keys in the flows that reach here) is harmless.
    private static void FailBatch(DistroAttributeBatch batch, HashSet<string> failedKeys)
    {
        foreach (var batchMethod in batch.Methods)
        {
            failedKeys.Add(batchMethod.MethodKey);
        }
    }

    // One resolved run-time site waiting for its point's phase-2 turn-on decision: the global index its companion baked
    // and the real (on) site to replace the no-op scaffold with.
    private readonly struct OnSite
    {
        public readonly int GlobalIndex;
        public readonly DistroInstrumentationSite Site;

        public OnSite(int globalIndex, DistroInstrumentationSite site)
        {
            GlobalIndex = globalIndex;
            Site = site;
        }
    }

    // Builds the companion a method another AppDomain registered natively points to, here, from the
    // coordinator batch that identifies its methods, with every site off (no-op) until this AppDomain's own ApplyDesired
    // turns the applicable ones on. Null when the batch is unknown or the companion cannot be built. Never throws.
    private Assembly ResolveCore(string identityHash, int batchNumber, string companionName)
    {
        var batch = GetBatch(identityHash, batchNumber);
        if (batch == null)
        {
            return null;
        }

        var build = _cache.GetOrBuild(companionName, batch.Methods);
        if (build.Assembly == null && build.Built)
        {
            DistroXmlRuntimeDiagnostics.ReportApplyFailed("companion " + companionName + " not built: " + (build.Failure ?? "no reason given"));
        }

        return build.Assembly;
    }

    private bool AlreadyRegistered(string companionName)
    {
        lock (_gate)
        {
            return _registered.TryGetValue(companionName, out var registered) && registered;
        }
    }

    private void MarkRegistered(string companionName)
    {
        lock (_gate)
        {
            _registered[companionName] = true;
        }
    }

    private IReadOnlyList<DistroResolvedXmlPoint> ResolveAgainst(Assembly assembly, IReadOnlyList<DistroXmlRuntimePoint> points)
    {
        System.IO.Stream image;
        try
        {
            image = _host.OpenImage(assembly);
        }
        catch (Exception ex)
        {
            DistroXmlRuntimeDiagnostics.ReportAssemblyLoadFailed(DistroXmlRuntimeDiagnostics.Describe(ex));
            return null;
        }

        if (image == null)
        {
            return null;
        }

        using (image)
        {
            return DistroXmlPointResolver.Resolve(points, image);
        }
    }

    private static Dictionary<DistroXmlRuntimePoint, List<DistroResolvedXmlPoint>> GroupByPoint(IReadOnlyList<DistroResolvedXmlPoint> resolved)
    {
        var byPoint = new Dictionary<DistroXmlRuntimePoint, List<DistroResolvedXmlPoint>>(ReferenceComparer.Instance);
        foreach (var method in resolved)
        {
            if (!byPoint.TryGetValue(method.Point, out var list))
            {
                list = new List<DistroResolvedXmlPoint>();
                byPoint.Add(method.Point, list);
            }

            list.Add(method);
        }

        return byPoint;
    }

    private bool RegisterDefinitions(DistroCallTargetDefinition[] definitions, string companionFullName)
    {
        try
        {
            if (_host.Register(definitions, companionFullName, out var failure))
            {
                return true;
            }

            DistroXmlRuntimeDiagnostics.ReportApplyFailed("native registration failed: " + (failure ?? "no reason given"));
            return false;
        }
        catch (Exception ex)
        {
            DistroXmlRuntimeDiagnostics.ReportApplyFailed("native registration failed: " + DistroXmlRuntimeDiagnostics.Describe(ex));
            return false;
        }
    }

    // ---- coordinator ----

    // Every batch holding at least one of the requested methods (usually one; a later AppDomain whose eligible set
    // diverges can split a point's arities across an existing and a new batch, which the caller handles per batch).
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
                reason = DistroXmlRuntimeDiagnostics.Describe(ex);
            }

            SwitchToLocal(reason);
        }

        return _localFallback.Assign(identityHash, methods);
    }

    // The coordinator's method list for one companion's batch (so another AppDomain can rebuild the companion on
    // request), falling back to the local registry if the coordinator throws. Null when the batch is unknown.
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
                SwitchToLocal(DistroXmlRuntimeDiagnostics.Describe(ex));
            }
        }

        return _localFallback.Get(identityHash, batchNumber);
    }

    private void SwitchToLocal(string reason)
    {
        if (Interlocked.Exchange(ref _batches, _localFallback) != _localFallback)
        {
            DistroXmlRuntimeDiagnostics.ReportApplyFailed("batch coordinator unavailable (" + reason + "); custom instrumentation companions are numbered in this AppDomain only from now on");
        }
    }
}
