// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The class the integration methods of a companion written by <see cref="DistroCompanionWriter"/> forward to: the plugin's
/// <c>NewRelic.OtelDistro.Plugin.DistroCallTarget</c> in production. It must have the plugin's <c>Begin</c> (arity 0 to 8)
/// and <c>End</c> signatures.
/// </summary>
public sealed class DistroCallTargetReference
{
    /// <param name="assemblyFullName">The display name of the assembly that defines the class.</param>
    /// <param name="typeFullName">The namespace-qualified name of a top-level class.</param>
    public DistroCallTargetReference(string assemblyFullName, string typeFullName)
    {
        AssemblyFullName = assemblyFullName ?? throw new ArgumentNullException(nameof(assemblyFullName));
        TypeFullName = typeFullName ?? throw new ArgumentNullException(nameof(typeFullName));
    }

    public string AssemblyFullName { get; }

    public string TypeFullName { get; }
}
