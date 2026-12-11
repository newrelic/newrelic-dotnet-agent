// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.Agent.Extensions.Helpers.IbmMq;

public static class IbmMqHelper
{
    public const string MessagingSystemName = "ibmmq";
    public const int NoMessageAvailableReasonCode = 2033;
    public const int BrowseOptionsMask = 0x830;
    public const int TopicObjectType = 8;

    private static readonly char[] _trimChars = { ' ', '\0' };

    public static string TrimValue(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var trimmed = raw.TrimEnd(_trimChars);
        return trimmed.Length == 0 ? null : trimmed;
    }

    public static bool IsDynamicQueueName(string name)
    {
        return name != null
            && (name.StartsWith("AMQ.", StringComparison.Ordinal)
                || name.StartsWith("CSQ.", StringComparison.Ordinal));
    }

    public static bool IsBrowse(int getMessageOptions)
    {
        return (getMessageOptions & BrowseOptionsMask) != 0;
    }

    public static bool IsNoMessageAvailable(int reasonCode)
    {
        return reasonCode == NoMessageAvailableReasonCode;
    }
}
