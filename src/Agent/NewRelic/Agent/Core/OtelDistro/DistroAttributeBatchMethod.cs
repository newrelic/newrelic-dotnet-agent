// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// One <c>[Transaction]</c>/<c>[Trace]</c> method in a process-wide batch: enough for any AppDomain to emit the no-op
/// integration type and the native definition for it without rescanning.
/// </summary>
public sealed class DistroAttributeBatchMethod
{
    /// <summary>Identity of the method: what batch assignment de-duplicates on.</summary>
    public string MethodKey { get; }

    /// <summary>Number of parameters.</summary>
    public int Arity { get; }

    /// <summary>The declaring type's metadata full name.</summary>
    public string TypeName { get; }

    public string MethodName { get; }

    /// <summary>One entry per parameter, in the spelling OTel's native signature comparison uses.</summary>
    public string[] ParameterTypeNames { get; }

    public DistroAttributeBatchMethod(string methodKey, int arity, string typeName, string methodName, string[] parameterTypeNames)
    {
        MethodKey = methodKey;
        Arity = arity;
        TypeName = typeName;
        MethodName = methodName;
        ParameterTypeNames = parameterTypeNames ?? new string[0];
    }
}
