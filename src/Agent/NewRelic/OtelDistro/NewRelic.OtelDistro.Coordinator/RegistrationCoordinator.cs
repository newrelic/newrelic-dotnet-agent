// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace NewRelic.OtelDistro.Coordinator;

/// <summary>
/// Sends each distinct definition to OTel native at most once per process, however many callers
/// (AppDomains) ask. Cross-domain callers reach one instance through remoting.
/// </summary>
public sealed class RegistrationCoordinator : MarshalByRefObject
{
    private readonly object _lock = new object();
    // Guards only the in-memory attribute batch maps. Separate from _lock: batch methods never call native and never wait on ReJIT.
    private readonly object _batchLock = new object();
    private readonly Dictionary<string, IdentityBatches> _batches = new Dictionary<string, IdentityBatches>(StringComparer.Ordinal);
    private readonly HashSet<string> _sent = new HashSet<string>(StringComparer.Ordinal);
    // Guards only _attributeSent and is never held across native: the attribute path runs on AssemblyLoad and JIT-time
    // AssemblyResolve threads, so it must not wait behind a site registration's ReJIT under _lock.
    private readonly object _attributeLock = new object();
    private readonly HashSet<string> _attributeSent = new HashSet<string>(StringComparer.Ordinal);
    private readonly INativeRegistrar _native;
    private readonly int _processId;
    // The last definitions id number handed out (Interlocked): both Register paths share it, so ids never repeat.
    private int _lastId;

    /// <summary>Creates a coordinator over the real native registrar for the current process.</summary>
    public RegistrationCoordinator() : this(new OtelNativeRegistrar(), CurrentProcessId())
    {
#if NETFRAMEWORK
        // Created by CreateInstanceFrom in the default domain, this assembly is in the LoadFrom context there; the
        // [Serializable] arguments of cross-domain calls are deserialized by name, which needs this resolver to bind.
        CoordinatorHost.InstallAssemblyResolver(typeof(RegistrationCoordinator).Assembly);
#endif
    }

    /// <summary>Creates a coordinator over the given registrar.</summary>
    public RegistrationCoordinator(INativeRegistrar native, int processId)
    {
        _native = native;
        _processId = processId;
    }

    private static int CurrentProcessId()
    {
        using (var process = Process.GetCurrentProcess())
        {
            return process.Id;
        }
    }

    /// <summary>Identity (assembly full name) of the coordinator code, so callers can tell which copy answered.</summary>
    public string Version => typeof(RegistrationCoordinator).Assembly.FullName;

    /// <summary>Sends the not-yet-sent definitions in the batch to native. Never throws.</summary>
    public CoordinatorResult Register(CoordinatorDefinition[] definitions)
    {
        if (definitions == null)
        {
            return new CoordinatorResult(CoordinatorOutcome.Failed, 0, 0, 0, null, "no definitions");
        }

        foreach (var definition in definitions)
        {
            if (definition == null)
            {
                return new CoordinatorResult(CoordinatorOutcome.Failed, definitions.Length, 0, 0, null, "null definition");
            }
        }

        lock (_lock)
        {
            var fresh = new List<CoordinatorDefinition>();
            var batchKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var definition in definitions)
            {
                if (!_sent.Contains(definition.Key) && batchKeys.Add(definition.Key))
                {
                    fresh.Add(definition);
                }
            }

            if (fresh.Count == 0)
            {
                return new CoordinatorResult(CoordinatorOutcome.AllPresent, definitions.Length, 0, 0, null, null);
            }

            var id = NextId();
            int taken;
            try
            {
                taken = _native.Register(id, fresh.ToArray(), uint.MaxValue);
            }
            catch (Exception ex)
            {
                return new CoordinatorResult(CoordinatorOutcome.Failed, definitions.Length, 0, 0, id, ex.GetType().Name + ": " + ex.Message);
            }

            if (taken <= 0)
            {
                return new CoordinatorResult(CoordinatorOutcome.Failed, definitions.Length, 0, taken, id,
                    "OTel native took " + taken + " of " + fresh.Count);
            }

            foreach (var definition in fresh)
            {
                _sent.Add(definition.Key);
            }

            return new CoordinatorResult(CoordinatorOutcome.Sent, definitions.Length, fresh.Count, taken, id, null);
        }
    }

    /// <summary>
    /// Sends one attribute companion batch's definitions to native. Unlike <see cref="Register"/>, no lock is held across
    /// the native call (it blocks on ReJIT, and this runs from <c>AssemblyLoad</c> and JIT-time <c>AssemblyResolve</c> on
    /// any thread). No cross-caller dedupe is needed: exactly one AppDomain gets <c>IsNew</c> for a batch, and every key
    /// names the batch's companion. Keys already sent through this entry are still dropped (under a short lock that never
    /// spans native). Never throws.
    /// </summary>
    public CoordinatorResult RegisterAttributeDefinitions(CoordinatorDefinition[] definitions)
    {
        string id = null;
        try
        {
            if (definitions == null)
            {
                return new CoordinatorResult(CoordinatorOutcome.Failed, 0, 0, 0, null, "no definitions");
            }

            foreach (var definition in definitions)
            {
                if (definition == null)
                {
                    return new CoordinatorResult(CoordinatorOutcome.Failed, definitions.Length, 0, 0, null, "null definition");
                }
            }

            var fresh = new List<CoordinatorDefinition>();
            lock (_attributeLock)
            {
                var batchKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var definition in definitions)
                {
                    if (!_attributeSent.Contains(definition.Key) && batchKeys.Add(definition.Key))
                    {
                        fresh.Add(definition);
                    }
                }
            }

            if (fresh.Count == 0)
            {
                return new CoordinatorResult(CoordinatorOutcome.AllPresent, definitions.Length, 0, 0, null, null);
            }

            id = NextId();
            var taken = _native.Register(id, fresh.ToArray(), uint.MaxValue);
            if (taken <= 0)
            {
                return new CoordinatorResult(CoordinatorOutcome.Failed, definitions.Length, 0, taken, id,
                    "OTel native took " + taken + " of " + fresh.Count);
            }

            lock (_attributeLock)
            {
                foreach (var definition in fresh)
                {
                    _attributeSent.Add(definition.Key);
                }
            }

            return new CoordinatorResult(CoordinatorOutcome.Sent, definitions.Length, fresh.Count, taken, id, null);
        }
        catch (Exception ex)
        {
            // Reached only after the null check above returned for a null array (in practice: native threw).
            return new CoordinatorResult(CoordinatorOutcome.Failed, definitions.Length, 0, 0, id, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private string NextId() => "NR-" + _processId + "-" + Interlocked.Increment(ref _lastId);

    /// <summary>
    /// Assigns attribute methods to process-wide batches for one assembly identity. Keys already assigned keep their batch;
    /// all new keys go into ONE new batch (the next number for the identity, from 1) in the order given. Returns every batch
    /// holding at least one requested key by ascending batch number, each with its full method list; only a batch this call
    /// created has <c>IsNew</c>. Never calls native, never throws: null or empty input returns an empty result.
    /// </summary>
    public CoordinatorAttributeBatches AssignAttributeBatch(string identityHash, CoordinatorAttributeMethod[] methods)
    {
        try
        {
            if (string.IsNullOrEmpty(identityHash) || methods == null)
            {
                return new CoordinatorAttributeBatches(null);
            }

            // Copy outside the lock: nothing the caller controls runs while it is held.
            var requested = new List<CoordinatorAttributeMethod>(methods.Length);
            var requestedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var method in methods)
            {
                if (method != null && method.MethodKey != null && requestedKeys.Add(method.MethodKey))
                {
                    requested.Add(new CoordinatorAttributeMethod(method.MethodKey, method.Arity, method.TypeName, method.MethodName,
                        (string[])method.ParameterTypeNames.Clone()));
                }
            }

            if (requested.Count == 0)
            {
                return new CoordinatorAttributeBatches(null);
            }

            lock (_batchLock)
            {
                if (!_batches.TryGetValue(identityHash, out var identity))
                {
                    identity = new IdentityBatches();
                    _batches.Add(identityHash, identity);
                }

                var existing = new SortedSet<int>();
                var fresh = new List<CoordinatorAttributeMethod>();
                foreach (var method in requested)
                {
                    if (identity.BatchByKey.TryGetValue(method.MethodKey, out var number))
                    {
                        existing.Add(number);
                    }
                    else
                    {
                        fresh.Add(method);
                    }
                }

                var newNumber = 0;
                if (fresh.Count > 0)
                {
                    identity.Batches.Add(fresh.ToArray());
                    newNumber = identity.Batches.Count;
                    foreach (var method in fresh)
                    {
                        identity.BatchByKey.Add(method.MethodKey, newNumber);
                    }
                }

                var result = new List<CoordinatorAttributeBatch>(existing.Count + 1);
                foreach (var number in existing)
                {
                    result.Add(new CoordinatorAttributeBatch(number, CopyOf(identity.Batches[number - 1]), false));
                }

                if (newNumber != 0)
                {
                    result.Add(new CoordinatorAttributeBatch(newNumber, CopyOf(identity.Batches[newNumber - 1]), true));
                }

                return new CoordinatorAttributeBatches(result.ToArray());
            }
        }
        catch (Exception)
        {
            return new CoordinatorAttributeBatches(null);
        }
    }

    /// <summary>The full method list of one batch, or null when the identity or batch is unknown (or on bad input). Never throws.</summary>
    public CoordinatorAttributeMethod[] GetAttributeBatch(string identityHash, int batch)
    {
        try
        {
            if (string.IsNullOrEmpty(identityHash))
            {
                return null;
            }

            lock (_batchLock)
            {
                if (!_batches.TryGetValue(identityHash, out var identity) || batch < 1 || batch > identity.Batches.Count)
                {
                    return null;
                }

                return CopyOf(identity.Batches[batch - 1]);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static CoordinatorAttributeMethod[] CopyOf(CoordinatorAttributeMethod[] methods) => (CoordinatorAttributeMethod[])methods.Clone();

    private sealed class IdentityBatches
    {
        public Dictionary<string, int> BatchByKey { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

        // Index = batch number - 1. Each array is written once, when the batch is created, and never changed.
        public List<CoordinatorAttributeMethod[]> Batches { get; } = new List<CoordinatorAttributeMethod[]>();
    }

    /// <summary>Lives for the life of the process; remoting must never expire it.</summary>
#pragma warning disable CS0672 // On .NET (Core) the base member is obsolete; .NET Framework remoting is the only consumer of this override.
    public override object InitializeLifetimeService()
#pragma warning restore CS0672
    {
        return null;
    }
}
