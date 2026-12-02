// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NewRelic.Agent.Core.OtelDistro.Xml;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// One OTel CallTarget integration type for <see cref="DistroCompanionWriter"/> to emit: the integration for one attributed
/// customer method.
/// </summary>
public sealed class DistroCompanionType
{
    /// <param name="typeName">The full name (namespace and name) of the integration type to emit.</param>
    /// <param name="arity">The number of parameters of the target method, 0 to <see cref="XmlPointEligibility.MaxParameters"/> (the plugin's <c>DistroCallTarget.Begin</c> overloads stop there).</param>
    /// <param name="siteIndex">The site index the integration passes to the call target, emitted as an IL constant.</param>
    public DistroCompanionType(string typeName, int arity, int siteIndex)
    {
        if (typeName == null)
        {
            throw new ArgumentNullException(nameof(typeName));
        }

        if (typeName.Length == 0)
        {
            throw new ArgumentException("The type name is empty.", nameof(typeName));
        }

        if (arity < 0 || arity > XmlPointEligibility.MaxParameters)
        {
            throw new ArgumentOutOfRangeException(nameof(arity), arity, "The arity must be between 0 and " + XmlPointEligibility.MaxParameters + ".");
        }

        TypeName = typeName;
        Arity = arity;
        SiteIndex = siteIndex;
    }

    public string TypeName { get; }

    public int Arity { get; }

    public int SiteIndex { get; }
}
