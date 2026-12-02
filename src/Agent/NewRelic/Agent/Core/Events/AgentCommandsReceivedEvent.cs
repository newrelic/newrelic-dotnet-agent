// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using NewRelic.Agent.Core.Commands;

namespace NewRelic.Agent.Core.Events;

public class AgentCommandsReceivedEvent
{
    public static readonly AgentCommandsReceivedEvent Empty = new AgentCommandsReceivedEvent(Array.Empty<CommandModel>());

    public readonly IReadOnlyList<CommandModel> Commands;

    public AgentCommandsReceivedEvent(IReadOnlyList<CommandModel> commands)
    {
        Commands = commands;
    }
}
