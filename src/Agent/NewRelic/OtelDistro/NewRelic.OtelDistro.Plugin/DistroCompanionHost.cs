// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
#if !NETFRAMEWORK
using System.Runtime.Loader;
#endif
using System.Threading;
using NewRelic.Agent.Core.OtelDistro;

namespace NewRelic.OtelDistro.Plugin;

/// <summary>
/// Registers attribute companion definitions through the process-wide coordinator; null when there is none. A result of
/// <see cref="DistroSiteRegistrationOutcome.Unavailable"/> sends the call to the native fallback.
/// </summary>
internal delegate DistroSiteRegistration DistroCompanionCoordinatorRegister(IReadOnlyList<DistroCallTargetDefinition> definitions, string integrationAssemblyFullName);

/// <summary>
/// The plugin's side of <see cref="DistroAttributeInstrumenter"/>: loads companion images into this AppDomain (never to
/// disk), opens customer images for scanning, finds a loaded assembly by identity hash, and registers definitions with OTel
/// native (through the coordinator when there is one, else directly under a per-AppDomain id). Holds no lock.
/// </summary>
internal sealed class DistroCompanionHost : IDistroCompanionHost
{
    private const string LogPrefix = "[NewRelic.OtelDistro.Plugin]";

    private readonly DistroCompanionCoordinatorRegister _coordinatorRegister;

    // 1 once the coordinator has been reported unavailable for attribute registration (logged once).
    private int _coordinatorUnavailableLogged;

    /// <param name="coordinatorRegisterOrNull">Coordinator registration, or null to register natively only.</param>
    public DistroCompanionHost(DistroCompanionCoordinatorRegister coordinatorRegisterOrNull)
    {
        _coordinatorRegister = coordinatorRegisterOrNull;
    }

    public Assembly Load(byte[] image)
    {
#if NETFRAMEWORK
        return Assembly.Load(image);
#else
        return AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(image, writable: false));
#endif
    }

    public Stream OpenImage(Assembly assembly)
    {
        var location = assembly.Location;
        if (string.IsNullOrEmpty(location))
        {
            return null;
        }

        return new FileStream(location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    public Assembly FindLoaded(string identityHash)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                if (assembly.IsDynamic)
                {
                    continue;
                }

                var name = assembly.GetName();
                if (DistroAttributeScanner.MayHaveAttributes(name.Name) && string.Equals(DistroAttributeNames.IdentityHash(name), identityHash, StringComparison.Ordinal))
                {
                    return assembly;
                }
            }
            catch (Exception)
            {
                // An assembly whose name cannot be read is not the one.
            }
        }

        return null;
    }

    public bool Register(IReadOnlyList<DistroCallTargetDefinition> definitions, string integrationAssemblyFullName, out string failure)
    {
        if (_coordinatorRegister != null)
        {
            var result = _coordinatorRegister(definitions, integrationAssemblyFullName);
            switch (result.Outcome)
            {
                case DistroSiteRegistrationOutcome.Sent:
                case DistroSiteRegistrationOutcome.AllPresent:
                    failure = null;
                    return true;
                case DistroSiteRegistrationOutcome.Failed:
                    failure = result.Failure;
                    return false;
                default:
                    if (Interlocked.Exchange(ref _coordinatorUnavailableLogged, 1) == 0)
                    {
                        Log($"Registration coordinator unavailable for attribute companions ({result.Failure}); registering them in this AppDomain directly.");
                    }

                    break;
            }
        }

        // Fallback: the per-AppDomain id (as for run-time XML sites), so OTel native takes each domain's registration.
        var functionIds = new List<ulong>(definitions.Count);
        foreach (var definition in definitions)
        {
            functionIds.Add(DistroAttributeNames.FunctionId(MethodKeyOf(definition)));
        }

        var definitionsId = DistroPayloadId.ForAppDomain(functionIds, AppDomain.CurrentDomain.Id);
        if (!OtelRuntimeRegistration.TryRegister(definitions, integrationAssemblyFullName, definitionsId, out var registered, out failure))
        {
            return false;
        }

        if (registered < definitions.Count)
        {
            Log(string.Format(CultureInfo.InvariantCulture, "OTel attribute registration partial: OTel took {0} of {1} definitions (id {2}).", registered, definitions.Count, definitionsId));
        }

        return true;
    }

    // The definition's method key: what DistroAttributeNames.MethodKey gives for the method it was built from (target
    // assembly, type and method, then the parameter types after the return-type slot).
    private static string MethodKeyOf(DistroCallTargetDefinition definition)
    {
        var signature = definition.TargetSignatureTypes;
        var parameters = new string[signature.Length - 1];
        Array.Copy(signature, 1, parameters, 0, parameters.Length);
        return definition.TargetAssembly + "|" + definition.TargetType + "|" + definition.TargetMethod + "|" + string.Join(",", parameters);
    }

    private static void Log(string message)
    {
        Console.Error.WriteLine($"{LogPrefix} {message}");
    }
}
