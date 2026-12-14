// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// One concrete method <see cref="DistroXmlPointResolver.Resolve"/> matched a <see cref="DistroXmlRuntimePoint"/>
/// against in a loaded assembly's metadata. <see cref="SkipReason"/> is null when the method can be instrumented;
/// otherwise the point matched a real method but it cannot be targeted (the part-2 load-time eligibility rules), and
/// neither <see cref="Definition"/> nor <see cref="Site"/> should ever be registered or turned on for it.
/// </summary>
public sealed class DistroResolvedXmlPoint
{
    public DistroXmlRuntimePoint Point { get; }

    /// <summary><c>assembly|type|method|params</c> of the matched method (<see cref="DistroAttributeNames.MethodKey"/>).</summary>
    public string MethodKey { get; }

    /// <summary>The matched method's parameter count (the length of <see cref="ParameterTypeNames"/>).</summary>
    public int Arity { get; }

    /// <summary>The matched method's parameters, in the spelling OTel's native signature comparison uses.</summary>
    public string[] ParameterTypeNames { get; }

    /// <summary>The CallTarget definition for the matched method, targeting <see cref="Point"/>'s version range.</summary>
    public DistroCallTargetDefinition Definition { get; }

    /// <summary>The instrumentation site for the matched method, carrying <see cref="Point"/>'s tracer settings.</summary>
    public DistroInstrumentationSite Site { get; }

    /// <summary>Why the matched method cannot be instrumented, or null when it can.</summary>
    public string SkipReason { get; }

    public DistroResolvedXmlPoint(
        DistroXmlRuntimePoint point,
        string methodKey,
        int arity,
        string[] parameterTypeNames,
        DistroCallTargetDefinition definition,
        DistroInstrumentationSite site,
        string skipReason)
    {
        Point = point;
        MethodKey = methodKey;
        Arity = arity;
        ParameterTypeNames = parameterTypeNames;
        Definition = definition;
        Site = site;
        SkipReason = skipReason;
    }
}
