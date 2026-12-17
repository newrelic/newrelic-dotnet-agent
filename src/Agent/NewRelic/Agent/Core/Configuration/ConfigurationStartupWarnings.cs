// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Configuration;
using NewRelic.Agent.Extensions.Logging;

namespace NewRelic.Agent.Core.Configuration;

/// <summary>
/// Logs warnings at agent startup for configuration settings that customers should be explicitly aware of.
/// </summary>
public static class ConfigurationStartupWarnings
{
    public const string AllowAllRequestHeadersEnabledMessage =
        "allowAllHeaders is enabled. The agent will capture all incoming HTTP request headers as attributes, which may include sensitive data such as credentials or personal information. " +
        "To disable this, set <allowAllHeaders enabled=\"false\" /> in newrelic.config, or set the NEW_RELIC_ALLOW_ALL_HEADERS environment variable to false.";

    public static void LogWarnings(IConfiguration configuration)
    {
        if (configuration.AllowAllRequestHeaders)
        {
            Log.Warn(AllowAllRequestHeadersEnabledMessage);
        }
    }
}
