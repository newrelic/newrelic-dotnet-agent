// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using NewRelic.Agent.Extensions.Logging;
using NewRelic.Reflection;

namespace NewRelic.Agent.Extensions.Helpers.IbmMq;

/// <summary>
/// Reads and writes distributed trace headers as string message properties on an IBM MQ message.
/// Delegates are cached per runtime type. A message that cannot be read or written is logged once, then ignored.
/// </summary>
public sealed class IbmMqMessageProperties
{
    public static readonly IbmMqMessageProperties Classic = new IbmMqMessageProperties(namesAreAMethod: true);
    public static readonly IbmMqMessageProperties Xms = new IbmMqMessageProperties(namesAreAMethod: false);

    private static readonly string[] NoValues = new string[0];

    private readonly ConcurrentDictionary<Type, Accessors> _accessors = new ConcurrentDictionary<Type, Accessors>();
    private readonly ConcurrentDictionary<Type, bool> _loggedSetFailures = new ConcurrentDictionary<Type, bool>();
    private readonly Func<Type, Accessors> _accessorsFactory;
    private readonly bool _namesAreAMethod;

    private IbmMqMessageProperties(bool namesAreAMethod)
    {
        _namesAreAMethod = namesAreAMethod;
        _accessorsFactory = BuildAccessors;
    }

    public IbmMqHeaderCarrier CreateCarrier(object message)
    {
        return new IbmMqHeaderCarrier(message);
    }

    public IEnumerable<string> GetHeaderValues(IbmMqHeaderCarrier carrier, string key)
    {
        var message = carrier?.Message;
        if (message == null)
        {
            return NoValues;
        }

        var accessors = _accessors.GetOrAdd(message.GetType(), _accessorsFactory);
        if (accessors == null)
        {
            return NoValues;
        }

        try
        {
            carrier.PropertyNames ??= ReadPropertyNames(accessors, message);
            foreach (var name in carrier.PropertyNames)
            {
                if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                {
                    var value = accessors.GetString(message, name);
                    return value == null ? NoValues : new[] { value };
                }
            }
        }
        catch (Exception)
        {
            // A header that cannot be read is treated as absent.
        }

        return NoValues;
    }

    public void SetHeader(object message, string key, string value)
    {
        if (message == null)
        {
            return;
        }

        var runtimeType = message.GetType();
        var accessors = _accessors.GetOrAdd(runtimeType, _accessorsFactory);
        if (accessors == null)
        {
            return;
        }

        try
        {
            accessors.SetString(message, key, value);
        }
        catch (Exception ex)
        {
            if (_loggedSetFailures.TryAdd(runtimeType, true))
            {
                Log.Debug("IBM MQ message property {0} cannot be set on runtime type {1}: {2}", key, runtimeType.AssemblyQualifiedName, ex.Message);
            }
        }
    }

    private static List<string> ReadPropertyNames(Accessors accessors, object message)
    {
        var result = new List<string>();
        try
        {
            var names = accessors.GetNames(message);
            while (names != null && names.MoveNext())
            {
                if (names.Current is string name)
                {
                    result.Add(name);
                }
            }
        }
        catch (Exception)
        {
            // Names that cannot be listed are treated as absent, and the list is not read again for this message.
        }

        return result;
    }

    private Accessors BuildAccessors(Type runtimeType)
    {
        try
        {
            var bypasser = VisibilityBypasser.Instance;
            Func<object, IEnumerator> getNames;
            if (_namesAreAMethod)
            {
                var getPropertyNames = bypasser.GenerateOneParameterMethodCaller<string, IEnumerator>(runtimeType, "GetPropertyNames");
                getNames = message => getPropertyNames(message, "%");
            }
            else
            {
                getNames = bypasser.GeneratePropertyAccessor<IEnumerator>(runtimeType, "PropertyNames");
            }

            return new Accessors(
                getNames,
                bypasser.GenerateOneParameterMethodCaller<string, string>(runtimeType, "GetStringProperty"),
                bypasser.GenerateTwoParameterVoidMethodCaller<string, string>(runtimeType, "SetStringProperty"));
        }
        catch (Exception ex)
        {
            Log.Debug("IBM MQ message properties cannot be accessed on runtime type {0}: {1}", runtimeType.AssemblyQualifiedName, ex.Message);
            return null;
        }
    }

    private sealed class Accessors
    {
        public readonly Func<object, IEnumerator> GetNames;
        public readonly Func<object, string, string> GetString;
        public readonly Action<object, string, string> SetString;

        public Accessors(Func<object, IEnumerator> getNames, Func<object, string, string> getString, Action<object, string, string> setString)
        {
            GetNames = getNames;
            GetString = getString;
            SetString = setString;
        }
    }
}
