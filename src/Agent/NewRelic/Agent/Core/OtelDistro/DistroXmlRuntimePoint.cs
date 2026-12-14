// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// An enabled, emittable (<see cref="NewRelic.Agent.Core.OtelDistro.Xml.XmlPointEligibility"/>) customer instrumentation
/// XML point whose key is not one of the distro's compiled instrumentation sites: the distro did not compile this method
/// at build time, so it is resolved against loaded assemblies at run time instead (a later task). An overload-wide point
/// (<see cref="ParameterTypeNames"/> null) expands to one run-time point per arity 0..8 at resolution time, not here.
/// </summary>
public sealed class DistroXmlRuntimePoint
{
    public string File { get; }

    public string AssemblyName { get; }

    public string TypeName { get; }

    public string MethodName { get; }

    /// <summary>The XML point's parameter types; null for an overload-wide match (no parameters attribute).</summary>
    public IReadOnlyList<string> ParameterTypeNames { get; }

    public string TracerFactoryName { get; }

    /// <summary>Null when the XML names no metric.</summary>
    public string MetricName { get; }

    /// <summary>
    /// The record flags a compiled site would carry, folded with the point's transaction-naming priority and level
    /// (<see cref="NewRelic.Agent.Core.OtelDistro.Xml.TracerArgumentEncoder.Encode"/>), exactly as the generator derives
    /// a compiled record's tracer arguments.
    /// </summary>
    public uint TracerArguments { get; }

    public int TransactionNamingPriority { get; }

    public string MinVersion { get; }

    public string MaxVersion { get; }

    /// <summary>
    /// <see cref="NewRelic.Agent.Core.OtelDistro.Xml.FunctionIdHasher.Compute(string, string, string, string, string)"/>
    /// of the point's target method shape; the same value a compiled record for this exact method shape would carry.
    /// </summary>
    public ulong MethodKeyHash { get; }

    /// <summary>
    /// <see cref="NewRelic.Agent.Core.OtelDistro.Xml.PointKeyHasher.Compute"/> of the point; every copy of the point
    /// (e.g. every arity of an overload-wide point, once expanded) shares this value.
    /// </summary>
    public ulong PointKey { get; }

    /// <summary>True when the point is one of NR's log-forwarding wrappers (it records a log line).</summary>
    public bool LogForwarding { get; }

    public DistroXmlRuntimePoint(
        string file,
        string assemblyName,
        string typeName,
        string methodName,
        IReadOnlyList<string> parameterTypeNames,
        string tracerFactoryName,
        string metricName,
        uint tracerArguments,
        int transactionNamingPriority,
        string minVersion,
        string maxVersion,
        ulong methodKeyHash,
        ulong pointKey,
        bool logForwarding)
    {
        File = file;
        AssemblyName = assemblyName;
        TypeName = typeName;
        MethodName = methodName;
        ParameterTypeNames = parameterTypeNames;
        TracerFactoryName = tracerFactoryName;
        MetricName = metricName;
        TracerArguments = tracerArguments;
        TransactionNamingPriority = transactionNamingPriority;
        MinVersion = minVersion;
        MaxVersion = maxVersion;
        MethodKeyHash = methodKeyHash;
        PointKey = pointKey;
        LogForwarding = logForwarding;
    }
}
