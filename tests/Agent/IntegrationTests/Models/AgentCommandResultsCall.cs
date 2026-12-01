// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System.Collections.Generic;

namespace NewRelic.IntegrationTests.Models;

/// <summary>
/// One agent_command_results call received by the mock collector: the command ids it carried and the HTTP status the mock answered with.
/// </summary>
public class AgentCommandResultsCall
{
    public List<int> CommandIds { get; set; } = new List<int>();
    public int StatusCode { get; set; }
}
