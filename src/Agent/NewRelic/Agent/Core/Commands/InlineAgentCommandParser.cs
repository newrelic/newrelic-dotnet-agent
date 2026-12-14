// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using NewRelic.Agent.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace NewRelic.Agent.Core.Commands;

public static class InlineAgentCommandParser
{
    private static readonly IReadOnlyList<CommandModel> NoCommands = Array.Empty<CommandModel>();

    // Turns the metric_data return_value into commands. A bad element or a non-list value is logged and skipped.
    public static IReadOnlyList<CommandModel> Parse(object returnValue)
    {
        if (returnValue == null)
        {
            return NoCommands;
        }

        if (returnValue is not JArray elements)
        {
            Log.Warn("Ignoring the metric_data return value: expected a list of agent commands but received {0}.", returnValue.GetType().Name);
            return NoCommands;
        }

        var commands = new List<CommandModel>();
        for (var index = 0; index < elements.Count; index++)
        {
            try
            {
                var command = elements[index].ToObject<CommandModel>();
                if (command?.Details?.Name == null)
                {
                    Log.Warn("Skipping agent command at index {0} of the metric_data return value: the element is empty or malformed.", index);
                    continue;
                }

                commands.Add(command);
            }
            catch (Exception exception)
            {
                Log.Warn(exception, "Skipping agent command at index {0} of the metric_data return value: the element is malformed.", index);
            }
        }

        return commands;
    }
}
