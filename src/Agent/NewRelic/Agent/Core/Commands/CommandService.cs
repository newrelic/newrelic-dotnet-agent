// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using NewRelic.Agent.Core.DataTransport;
using NewRelic.Agent.Core.Events;
using NewRelic.Agent.Core.SharedInterfaces;
using NewRelic.Agent.Core.Time;
using NewRelic.Agent.Core.Utilities;
using NewRelic.Agent.Extensions.Logging;
using NewRelic.Agent.Extensions.SystemExtensions.Collections.Generic;

namespace NewRelic.Agent.Core.Commands;

public class CommandService : DisposableService
{
    private static readonly TimeSpan ExecutedIdWindow = TimeSpan.FromMinutes(10);

    private readonly IDictionary<string, ICommand> _knownCommands = new Dictionary<string, ICommand>();

    private readonly IDataTransportService _dataTransportService;

    private readonly IScheduler _scheduler;

    private readonly IDateTimeStatic _dateTime;

    private readonly object _processingLock = new object();

    // Executed command id -> UTC time it was first seen.
    private readonly Dictionary<int, DateTime> _executedCommandIds = new Dictionary<int, DateTime>();

    // Results that failed to send and may be retried. Touched only under _processingLock.
    private readonly List<IDictionary<string, object>> _unsentResults = new List<IDictionary<string, object>>();

    // Lets the harvest-thread handler skip the handoff when there is no backlog, without taking the lock.
    private volatile bool _hasUnsentResults;

    // Bumped on every connect without a lock; _seenConnectionGeneration is touched only under _processingLock.
    private int _connectionGeneration;
    private int _seenConnectionGeneration;

    public CommandService(IDataTransportService dataTransportService, IScheduler scheduler, IDateTimeStatic dateTimeStatic)
    {
        _dataTransportService = dataTransportService;
        _scheduler = scheduler;
        _dateTime = dateTimeStatic;

        _subscriptions.Add<AgentCommandsReceivedEvent>(OnAgentCommandsReceived);
        _subscriptions.Add<AgentConnectedEvent>(OnAgentConnected);
    }

    private void OnAgentCommandsReceived(AgentCommandsReceivedEvent commandsReceived)
    {
        if (Agent.IsAgentShuttingDown)
            return;

        if (commandsReceived.Commands.Count == 0 && !_hasUnsentResults)
            return;

        // Hand off so a command that restarts or shuts down the agent does not run on the harvest thread.
        _scheduler.ExecuteOnce(() => ProcessInlineCommands(commandsReceived.Commands), TimeSpan.Zero);
    }

    // Takes no lock: the connect thread holds the connection lock, and a command run holds _processingLock while it sends.
    // The generation bump makes the next run drop the backlog, so the flag can be cleared here too.
    private void OnAgentConnected(AgentConnectedEvent agentConnectedEvent)
    {
        Interlocked.Increment(ref _connectionGeneration);
        _hasUnsentResults = false;
    }

    private void ProcessInlineCommands(IReadOnlyList<CommandModel> commands)
    {
        lock (_processingLock)
        {
            if (Agent.IsAgentShuttingDown)
                return;

            DropBacklogIfReconnected();
            RetryUnsentResults();

            var newCommands = RemoveAlreadyExecuted(commands);
            var commandResults = ProcessCommands(newCommands);
            if (commandResults.Count > 0 && _dataTransportService.SendCommandResults(commandResults) == DataTransportResponseStatus.Retain)
            {
                // A reconnect during the run drops the older backlog; this run's own result is still kept.
                DropBacklogIfReconnected();
                _unsentResults.Add(commandResults);
            }

            _hasUnsentResults = _unsentResults.Count > 0;
        }
    }

    private void DropBacklogIfReconnected()
    {
        var generation = Volatile.Read(ref _connectionGeneration);
        if (generation == _seenConnectionGeneration)
            return;

        _seenConnectionGeneration = generation;
        _unsentResults.Clear();
    }

    private void RetryUnsentResults()
    {
        // Only Retain keeps a result; success and every other status remove it.
        var kept = 0;
        for (var index = 0; index < _unsentResults.Count; index++)
        {
            var results = _unsentResults[index];
            if (_dataTransportService.SendCommandResults(results) == DataTransportResponseStatus.Retain)
            {
                _unsentResults[kept++] = results;
            }
        }

        _unsentResults.RemoveRange(kept, _unsentResults.Count - kept);
    }

    private List<CommandModel> RemoveAlreadyExecuted(IReadOnlyList<CommandModel> commands)
    {
        var now = _dateTime.UtcNow;
        ForgetExpiredIds(now);

        var newCommands = new List<CommandModel>(commands.Count);
        foreach (var command in commands)
        {
            if (_executedCommandIds.ContainsKey(command.CommandId))
            {
                Log.Finest("Skipping command {0} (id {1}) that was already executed", command.Details.Name, command.CommandId);
                continue;
            }

            _executedCommandIds.Add(command.CommandId, now);
            newCommands.Add(command);
        }

        return newCommands;
    }

    private void ForgetExpiredIds(DateTime now)
    {
        List<int> expiredIds = null;
        foreach (var executed in _executedCommandIds)
        {
            if (now - executed.Value > ExecutedIdWindow)
            {
                (expiredIds ??= new List<int>()).Add(executed.Key);
            }
        }

        if (expiredIds == null)
            return;

        foreach (var id in expiredIds)
        {
            _executedCommandIds.Remove(id);
        }
    }

    public void AddCommands(params ICommand[] commands)
    {
        foreach (var command in commands)
        {
            if (command != null)
            {
                _knownCommands.Add(command.Name, command);
            }
        }
    }

    public IDictionary<string, object> ProcessCommands(IEnumerable<CommandModel> commandModels)
    {
        var results = new Dictionary<string, object>();

        if (commandModels == null)
            return results;

        foreach (var commandModel in commandModels)
        {
            if (commandModel == null)
                continue;
            if (commandModel.Details == null)
                continue;

            var id = commandModel.CommandId;
            var name = commandModel.Details.Name;
            var arguments = commandModel.Details.Arguments;

            if (name == null)
                continue;
            arguments ??= new Dictionary<string, object>();

            object returnValue;
            var command = _knownCommands.GetValueOrDefault(name);
            if (command == null)
            {
                var msg = $"Ignoring command named '{name}' that the agent doesn't know how to execute";
                Log.Debug(msg);
                returnValue = new Dictionary<string, object>
                {
                    { "errors", msg },
                    { "error", msg }
                };
            }
            else
            {
                try
                {
                    returnValue = command.Process(arguments);
                }
                catch (Exception ex)
                {
                    // An uncaught throw here must not abort the whole batch -- that would silently drop
                    // every other command's response too (see H5), leaving the collector with nothing for
                    // this cycle rather than a reported failure.
                    var msg = $"Command '{name}' threw while executing: {ex.Message}";
                    Log.Error(ex, msg);
                    returnValue = new Dictionary<string, object>
                    {
                        { "errors", msg },
                        { "error", msg }
                    };
                }
            }

            results.Add(id.ToString(CultureInfo.InvariantCulture), returnValue);
        }
        return results;
    }
}
