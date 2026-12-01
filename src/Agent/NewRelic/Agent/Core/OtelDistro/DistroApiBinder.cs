// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>One API stub and its Core twin; <see cref="Twin"/> is null when the agent has no twin (stub stays).</summary>
public sealed class DistroApiBinding
{
    public DistroApiBinding(MethodInfo stub, MethodInfo twin)
    {
        Stub = stub;
        Twin = twin;
    }

    public MethodInfo Stub { get; }

    public MethodInfo Twin { get; }
}

/// <summary>
/// The agent-mode profiler's binding rule, applied at run time: every method of <c>NewRelic.Api.Agent.NewRelic</c>
/// except <c>.cctor</c> and <c>GetAgent</c> (public statics plus the private static <c>InitializePublicAgent</c>)
/// binds to the public static non-generic method on Core <c>AgentApi</c> with the same name, the same parameter types
/// (by full name) and the same return type (by full name). Types are compared by name, not identity, because the
/// customer's API assembly is not the one Core was built against. No match leaves the stub as it is.
/// </summary>
public static class DistroApiBinder
{
    public const string ApiAssemblyName = "NewRelic.Api.Agent";
    public const string ApiTypeName = "NewRelic.Api.Agent.NewRelic";
    public const string InitializePublicAgentName = "InitializePublicAgent";
    public const string GetAgentName = "GetAgent";

    public static IReadOnlyList<DistroApiBinding> Bind(Type apiType, Type twinType)
    {
        var twins = twinType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        var stubs = apiType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);

        var bindings = new List<DistroApiBinding>();
        foreach (var stub in stubs)
        {
            if (!IsCandidate(stub))
            {
                continue;
            }

            bindings.Add(new DistroApiBinding(stub, FindTwin(stub, twins)));
        }

        bindings.Sort((left, right) =>
        {
            var byName = string.CompareOrdinal(left.Stub.Name, right.Stub.Name);
            return byName != 0 ? byName : string.CompareOrdinal(SignatureKey(left.Stub), SignatureKey(right.Stub));
        });
        return bindings;
    }

    private static bool IsCandidate(MethodInfo stub)
    {
        if (stub.Name == GetAgentName || stub.IsSpecialName)
        {
            return false;
        }

        return stub.IsPublic || stub.Name == InitializePublicAgentName;
    }

    private static MethodInfo FindTwin(MethodInfo stub, MethodInfo[] twins)
    {
        var stubKey = SignatureKey(stub);
        foreach (var twin in twins)
        {
            if (twin.Name == stub.Name && !twin.IsGenericMethodDefinition && SignatureKey(twin) == stubKey)
            {
                return twin;
            }
        }

        return null;
    }

    // "ReturnType(Param1,Param2)" by full type name; a generic parameter type has a null FullName, so it uses Name.
    private static string SignatureKey(MethodInfo method)
    {
        var parameters = method.GetParameters();
        var names = new string[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            names[i] = TypeKey(parameters[i].ParameterType);
        }

        return TypeKey(method.ReturnType) + "(" + string.Join(",", names) + ")";
    }

    private static string TypeKey(Type type) => type.FullName ?? type.Name;
}
