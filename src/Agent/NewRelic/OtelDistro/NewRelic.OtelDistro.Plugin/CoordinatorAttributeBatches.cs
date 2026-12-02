// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NewRelic.Agent.Core.OtelDistro;
using NewRelic.OtelDistro.Coordinator;

namespace NewRelic.OtelDistro.Plugin;

/// <summary>
/// Adapts the process-wide <see cref="RegistrationCoordinator"/> to Core's <see cref="IDistroAttributeBatches"/> (attribute
/// batches) and registers companion definitions through it. Next to <see cref="CoordinatorSiteRegistrar"/>, the only plugin
/// type that references the coordinator assembly; the plugin reaches it through a non-inlined, guarded helper, so a missing
/// coordinator DLL never fails the plugin's own type load.
/// </summary>
/// <remarks>
/// Failures surface the way <see cref="DistroAttributeInstrumenter"/> expects: a remoting or any other exception
/// propagates out of <see cref="Assign"/>/<see cref="Get"/> (the instrumenter catches it and switches to its local
/// registry), and a null coordinator result from <see cref="Assign"/> becomes an empty list (for a non-empty request the
/// instrumenter treats that as a failure too). A null from <see cref="Get"/> stays null: an unknown batch.
/// </remarks>
internal sealed class CoordinatorAttributeBatches : IDistroAttributeBatches
{
    // Same values as DistroDefinitionsPayload: CallTargetKind.Default (direct) and the tracing category.
    private const byte DirectCallTargetKind = 0;
    private const uint TracingCategory = 1;

    private readonly RegistrationCoordinator _coordinator;

    private CoordinatorAttributeBatches(RegistrationCoordinator coordinator)
    {
        _coordinator = coordinator;
    }

    /// <summary>
    /// The adapter over the process's coordinator, or null with <paramref name="failure"/> set when there is none. Throws
    /// only when the coordinator assembly itself cannot be loaded (the caller turns that into a reason).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static CoordinatorAttributeBatches TryCreate(out string location, out string failure)
    {
        var coordinator = CoordinatorHost.TryGet(out location, out failure);
        return coordinator == null ? null : new CoordinatorAttributeBatches(coordinator);
    }

    public IReadOnlyList<DistroAttributeBatch> Assign(string identityHash, IReadOnlyList<DistroAttributeBatchMethod> methods)
    {
        if (methods == null)
        {
            return new DistroAttributeBatch[0];
        }

        var request = new CoordinatorAttributeMethod[methods.Count];
        for (var i = 0; i < request.Length; i++)
        {
            var m = methods[i];
            request[i] = m == null ? null : new CoordinatorAttributeMethod(m.MethodKey, m.Arity, m.TypeName, m.MethodName, m.ParameterTypeNames);
        }

        var result = _coordinator.AssignAttributeBatch(identityHash, request);
        var batches = result?.Batches;
        if (batches == null)
        {
            return new DistroAttributeBatch[0];
        }

        var mapped = new List<DistroAttributeBatch>(batches.Length);
        foreach (var batch in batches)
        {
            if (batch != null)
            {
                mapped.Add(new DistroAttributeBatch(batch.Batch, ToCore(batch.Methods), batch.IsNew));
            }
        }

        return mapped;
    }

    public DistroAttributeBatch Get(string identityHash, int batch)
    {
        var methods = _coordinator.GetAttributeBatch(identityHash, batch);
        return methods == null ? null : new DistroAttributeBatch(batch, ToCore(methods), false);
    }

    /// <summary>
    /// Sends <paramref name="definitions"/> (integration types in <paramref name="integrationAssemblyFullName"/>) to OTel native
    /// once per process through the coordinator. <see cref="DistroSiteRegistrationOutcome.Unavailable"/> when the coordinator
    /// cannot be reached or gives no result (the caller then registers natively). Never throws.
    /// </summary>
    public DistroSiteRegistration Register(IReadOnlyList<DistroCallTargetDefinition> definitions, string integrationAssemblyFullName)
    {
        try
        {
            var batch = new CoordinatorDefinition[definitions.Count];
            for (var i = 0; i < batch.Length; i++)
            {
                var d = definitions[i];
                batch[i] = new CoordinatorDefinition(
                    d.TargetAssembly,
                    d.TargetType,
                    d.TargetMethod,
                    d.TargetSignatureTypes,
                    d.MinMajor,
                    d.MinMinor,
                    d.MinPatch,
                    d.MaxMajor,
                    d.MaxMinor,
                    d.MaxPatch,
                    integrationAssemblyFullName,
                    d.IntegrationTypeName,
                    DirectCallTargetKind,
                    TracingCategory);
            }

            var result = _coordinator.RegisterAttributeDefinitions(batch);
            if (result == null)
            {
                return new DistroSiteRegistration(DistroSiteRegistrationOutcome.Unavailable, batch.Length, 0, "the registration coordinator returned no result");
            }

            switch (result.Outcome)
            {
                case CoordinatorOutcome.Sent:
                    return new DistroSiteRegistration(DistroSiteRegistrationOutcome.Sent, result.Requested, result.Sent, null);
                case CoordinatorOutcome.AllPresent:
                    return new DistroSiteRegistration(DistroSiteRegistrationOutcome.AllPresent, result.Requested, 0, null);
                default:
                    return new DistroSiteRegistration(DistroSiteRegistrationOutcome.Failed, result.Requested, 0, result.Failure ?? "the registration coordinator failed without a reason");
            }
        }
        catch (Exception ex)
        {
            // AppDomainUnloadedException / RemotingException (the default domain's coordinator is gone), or anything else.
            return new DistroSiteRegistration(DistroSiteRegistrationOutcome.Unavailable, definitions?.Count ?? 0, 0, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static DistroAttributeBatchMethod[] ToCore(CoordinatorAttributeMethod[] methods)
    {
        if (methods == null)
        {
            return new DistroAttributeBatchMethod[0];
        }

        var result = new List<DistroAttributeBatchMethod>(methods.Length);
        foreach (var m in methods)
        {
            if (m != null)
            {
                result.Add(new DistroAttributeBatchMethod(m.MethodKey, m.Arity, m.TypeName, m.MethodName, m.ParameterTypeNames));
            }
        }

        return result.ToArray();
    }
}
