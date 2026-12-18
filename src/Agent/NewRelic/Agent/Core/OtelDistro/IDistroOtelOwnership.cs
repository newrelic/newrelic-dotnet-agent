// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Answers whether a method is already instrumented by one of OTel's own built-in integrations active in this
/// process (minus the NR-636744 disabled ids). Implemented by the plugin (<c>NewRelic.OtelDistro.Plugin</c>), which
/// matches against OTel's loaded built-in integration definitions for the current runtime; a fake drives the unit
/// tests here. See <see cref="DistroXmlPrecedenceGate"/> for how this ranks against an NR shipped site.
/// </summary>
public interface IDistroOtelOwnership
{
    /// <summary>
    /// True when an active OTel built-in integration already instruments the given method. <paramref name="ownerId"/>
    /// is set to something a human can act on (the owning integration's name) when true; null when false.
    /// </summary>
    bool IsOwnedByActiveBuiltInIntegration(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, out string ownerId);
}
