// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// A method carrying <c>[Transaction]</c> or <c>[Trace]</c> that <see cref="DistroAttributeScanner"/> found in an
/// assembly's metadata, together with everything needed to build an OTel CallTarget definition for it.
/// </summary>
/// <remarks>
/// <see cref="TypeName"/> and <see cref="ParameterTypeNames"/> use the spelling OTel's native matcher compares, which is
/// also what the generated definitions table uses for <c>TargetType</c> and the signature types (see
/// <see cref="DistroAttributeScanner"/> for the exact format).
/// </remarks>
public sealed class DistroAttributedMethod
{
    /// <summary>The simple name of the assembly that declares the method.</summary>
    public string AssemblyName { get; }

    /// <summary>
    /// The declaring type's metadata full name, <c>Namespace.Name</c>, with a nested type written <c>Outer+Inner</c> and a
    /// generic type with its arity suffix (<c>Acme.Repo`1</c>).
    /// </summary>
    public string TypeName { get; }

    public string MethodName { get; }

    /// <summary>One entry per parameter, in the spelling OTel's native signature comparison uses.</summary>
    public string[] ParameterTypeNames { get; }

    /// <summary>The number of parameters (the length of <see cref="ParameterTypeNames"/>).</summary>
    public int Arity { get; }

    /// <summary>The <see cref="NewRelic.Agent.Core.Tracer.TracerFlags"/> bits the agent would use for the method.</summary>
    public uint TracerFlags { get; }

    /// <summary>Why OTel cannot or must not instrument the method, or null when it can be instrumented.</summary>
    public string SkipReason { get; }

    /// <summary>
    /// The method's MethodDef metadata token in the scanned image (0 when not known), so the loaded method can be found
    /// with <c>Module.ResolveMethod</c> for the reflection checks metadata alone cannot do (<see cref="DistroLoadedMethodCheck"/>).
    /// </summary>
    public int MetadataToken { get; }

    /// <summary>
    /// True when an earlier attributed method of the same type has the same name, printed parameter types and tracer
    /// flags: OTel's one definition for that printed signature rewrites both, so this method is instrumented under the
    /// earlier one's definition and site (same method key) and gets none of its own.
    /// </summary>
    public bool SharesDefinition { get; }

    public DistroAttributedMethod(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, uint tracerFlags, string skipReason)
        : this(assemblyName, typeName, methodName, parameterTypeNames, tracerFlags, skipReason, 0)
    {
    }

    public DistroAttributedMethod(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, uint tracerFlags, string skipReason, int metadataToken)
        : this(assemblyName, typeName, methodName, parameterTypeNames, tracerFlags, skipReason, metadataToken, false)
    {
    }

    public DistroAttributedMethod(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, uint tracerFlags, string skipReason, int metadataToken, bool sharesDefinition)
    {
        AssemblyName = assemblyName;
        TypeName = typeName;
        MethodName = methodName;
        ParameterTypeNames = parameterTypeNames;
        Arity = parameterTypeNames.Length;
        TracerFlags = tracerFlags;
        SkipReason = skipReason;
        MetadataToken = metadataToken;
        SharesDefinition = sharesDefinition;
    }
}
