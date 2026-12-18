// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace NewRelic.Agent.Extensions.Helpers.IbmMq;

/// <summary>
/// Holds one IBM MQ message for one header read pass, and caches the message's property names so they are listed once.
/// </summary>
public sealed class IbmMqHeaderCarrier
{
    internal object Message { get; }

    internal List<string> PropertyNames { get; set; }

    internal IbmMqHeaderCarrier(object message)
    {
        Message = message;
    }
}
