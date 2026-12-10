// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using NewRelic.Agent.Extensions.Logging;
using NewRelic.Reflection;

namespace NewRelic.Agent.Extensions.Helpers.IbmMq;

public enum IbmMqMemberKind
{
    Field,
    Property
}

/// <summary>
/// Reads one IBM MQ field or property through a delegate cached per runtime type.
/// A member that cannot be read is logged once per runtime type, then reported as not available.
/// </summary>
public sealed class IbmMqMemberAccessor<TResult>
{
    private readonly ConcurrentDictionary<Type, Func<object, TResult>> _accessors = new ConcurrentDictionary<Type, Func<object, TResult>>();
    private readonly Func<Type, Func<object, TResult>> _accessorFactory;
    private readonly string _declaringTypeFullName;
    private readonly string _memberName;
    private readonly IbmMqMemberKind _kind;

    public IbmMqMemberAccessor(string declaringTypeFullName, string memberName, IbmMqMemberKind kind)
    {
        _declaringTypeFullName = declaringTypeFullName;
        _memberName = memberName;
        _kind = kind;
        _accessorFactory = BuildAccessor;
    }

    public bool TryGet(object instance, out TResult value)
    {
        value = default;
        if (instance == null)
        {
            return false;
        }

        var accessor = _accessors.GetOrAdd(instance.GetType(), _accessorFactory);
        if (accessor == null)
        {
            return false;
        }

        try
        {
            value = accessor(instance);
            return true;
        }
        catch (Exception)
        {
            value = default;
            return false;
        }
    }

    private Func<object, TResult> BuildAccessor(Type runtimeType)
    {
        string reason;
        try
        {
            var declaringType = FindDeclaringType(runtimeType);
            if (declaringType != null)
            {
                return _kind == IbmMqMemberKind.Field
                    ? VisibilityBypasser.Instance.GenerateFieldReadAccessor<TResult>(declaringType, _memberName)
                    : VisibilityBypasser.Instance.GeneratePropertyAccessor<TResult>(declaringType, _memberName);
            }

            reason = "the declaring type is not in the type hierarchy";
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }

        Log.Debug("IBM MQ member {0}.{1} cannot be read on runtime type {2}: {3}", _declaringTypeFullName, _memberName, runtimeType.AssemblyQualifiedName, reason);
        return null;
    }

    private Type FindDeclaringType(Type runtimeType)
    {
        for (var type = runtimeType; type != null; type = type.BaseType)
        {
            if (type.FullName == _declaringTypeFullName)
            {
                return type;
            }
        }

        return null;
    }
}
