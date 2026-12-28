// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;

namespace NewRelic.Agent.IntegrationTests.Shared;

/// <summary>
/// Connection settings for the IBM MQ test queue manager. A missing "IbmMqTests" category or key
/// falls back to the local UnboundedServices docker compose defaults.
/// </summary>
public static class IbmMqConfiguration
{
    private const string Category = "IbmMqTests";

    private static string _host;
    private static int? _port;
    private static string _channel;
    private static string _user;
    private static string _password;
    private static string _queueManagerName;

    public static string Host => _host ?? (_host = GetSetting("Host", "127.0.0.1"));

    public static int Port
    {
        get
        {
            if (_port == null)
            {
                _port = int.Parse(GetSetting("Port", "1414"), CultureInfo.InvariantCulture);
            }

            return _port.Value;
        }
    }

    public static string Channel => _channel ?? (_channel = GetSetting("Channel", "DEV.APP.SVRCONN"));

    public static string User => _user ?? (_user = GetSetting("User", "app"));

    public static string Password => _password ?? (_password = GetSetting("Password", "IbmMqPassword"));

    public static string QueueManagerName => _queueManagerName ?? (_queueManagerName = GetSetting("QueueManagerName", "DOTNETQM"));

    private static string GetSetting(string key, string defaultValue)
    {
        try
        {
            var value = IntegrationTestConfiguration.GetIntegrationTestConfiguration(Category)[key];
            return string.IsNullOrEmpty(value) ? defaultValue : value;
        }
        catch (KeyNotFoundException)
        {
            return defaultValue;
        }
    }
}
