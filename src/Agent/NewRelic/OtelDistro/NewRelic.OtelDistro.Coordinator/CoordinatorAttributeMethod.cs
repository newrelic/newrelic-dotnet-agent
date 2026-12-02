// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.OtelDistro.Coordinator;

/// <summary>
/// One <c>[Transaction]</c>/<c>[Trace]</c> method, as plain serializable data: enough for any AppDomain to emit the no-op
/// integration type and the native definition for it without rescanning (mirrors the agent's DistroAttributeBatchMethod).
/// </summary>
[Serializable]
public sealed class CoordinatorAttributeMethod
{
    /// <summary>Creates a method entry. A null <paramref name="parameterTypeNames"/> becomes empty.</summary>
    public CoordinatorAttributeMethod(string methodKey, int arity, string typeName, string methodName, string[] parameterTypeNames)
    {
        MethodKey = methodKey;
        Arity = arity;
        TypeName = typeName;
        MethodName = methodName;
        ParameterTypeNames = parameterTypeNames ?? new string[0];
    }

    /// <summary>Identity of the method: what batch assignment de-duplicates on.</summary>
    public string MethodKey { get; }

    /// <summary>Number of parameters.</summary>
    public int Arity { get; }

    /// <summary>The declaring type's metadata full name.</summary>
    public string TypeName { get; }

    /// <summary>The method name.</summary>
    public string MethodName { get; }

    /// <summary>One entry per parameter, in the spelling OTel's native signature comparison uses.</summary>
    public string[] ParameterTypeNames { get; }
}
