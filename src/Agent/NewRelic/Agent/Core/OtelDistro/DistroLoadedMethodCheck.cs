// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Checks an attributed method on the LOADED assembly, after <see cref="DistroAttributeScanner"/> passed it, for what OTel
/// CallTarget cannot target and metadata alone cannot see: a ref struct defined in a third assembly looks like a plain
/// struct until its type is loaded. Uses the same reasons as the scanner. Never throws.
/// </summary>
/// <remarks>
/// A method of a generic declaring type is deliberately kept. OTel passes the first non-generic base (or object) as
/// <c>TTarget</c>, so <see cref="DistroMethodResolver"/> finds the declaring type by name instead, and the attribute site's
/// argument signature (the scanner's parameter type names) picks the right overload among the open type's methods
/// (proven by <c>DistroAttributeInstrumenterTests.GenericDeclaringType_ResolvesToTheRightOverload</c>).
/// </remarks>
public static class DistroLoadedMethodCheck
{
    private const string IsByRefLikeAttributeName = "System.Runtime.CompilerServices.IsByRefLikeAttribute";
    private const string MismatchReason = "the loaded assembly does not match its scanned image";

    // Type.IsByRefLike exists on .NET (Core 2.1+) only; Core is built for net462/netstandard2.0, so it is found by
    // reflection. Without it (.NET Framework) the compiler-emitted IsByRefLikeAttribute is the marker.
    private static readonly PropertyInfo _isByRefLikeProperty = typeof(Type).GetProperty("IsByRefLike", BindingFlags.Public | BindingFlags.Instance);

    /// <summary>
    /// Finds the loaded method by the scanned metadata token and checks it: null when it can be instrumented, otherwise
    /// why not (including when the loaded method does not match the scanned one, or cannot be loaded).
    /// </summary>
    public static string Verify(Assembly assembly, DistroAttributedMethod method)
    {
        try
        {
            var loaded = assembly.ManifestModule.ResolveMethod(method.MetadataToken);
            if (loaded.Name != method.MethodName || loaded.DeclaringType?.FullName != method.TypeName || loaded.GetParameters().Length != method.Arity)
            {
                return MismatchReason;
            }

            return GetSkipReason(loaded);
        }
        catch (Exception ex)
        {
            // An unresolvable token, or a parameter type whose assembly cannot be loaded: not targetable safely.
            return "the loaded method could not be checked (" + DistroAttributeDiagnostics.Describe(ex) + ")";
        }
    }

    /// <summary>Null when OTel can target <paramref name="method"/>; otherwise why not. May throw on a type that cannot load.</summary>
    public static string GetSkipReason(MethodBase method)
    {
        if (IsByRefLike(method.DeclaringType))
        {
            return "declaring type is a ref struct";
        }

        foreach (var parameter in method.GetParameters())
        {
            var reason = TypeReason(parameter.ParameterType, "parameter");
            if (reason != null)
            {
                return reason;
            }
        }

        return method is MethodInfo info ? TypeReason(info.ReturnType, "return type") : null;
    }

    private static string TypeReason(Type type, string what)
    {
        var element = type.IsByRef ? type.GetElementType() : type;
        if (element.IsPointer)
        {
            return "pointer " + what;
        }

        return IsByRefLike(element) ? "ref struct " + what : null;
    }

    private static bool IsByRefLike(Type type)
    {
        if (_isByRefLikeProperty != null)
        {
            return (bool)_isByRefLikeProperty.GetValue(type, null);
        }

        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        return HasAttributeNamed(definition.GetCustomAttributesData(), IsByRefLikeAttributeName);
    }

    private static bool HasAttributeNamed(IList<CustomAttributeData> attributes, string fullName)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.AttributeType.FullName == fullName)
            {
                return true;
            }
        }

        return false;
    }
}
