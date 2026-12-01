// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NewRelic.Agent.Core.DataTransport;
using NewRelic.Agent.Core.Events;
using NewRelic.Agent.Core.SharedInterfaces;
using NewRelic.Agent.Core.Time;
using NewRelic.Agent.Core.Utilities;
using Newtonsoft.Json;
using NUnit.Framework;
using Telerik.JustMock;

namespace NewRelic.Agent.Core.Commands;

[TestFixture]
public class CommandServiceTests
{
    private IDataTransportService _dataTransportService;
    private IScheduler _scheduler;
    private IDateTimeStatic _dateTime;
    private DateTime _now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private List<CommandService> _services;
    private List<IDictionary<string, object>> _sentMaps;
    private Queue<DataTransportResponseStatus> _sendStatuses;
    private Action _onSend;

    [SetUp]
    public void SetUp()
    {
        _services = new List<CommandService>();
        _now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        _dataTransportService = Mock.Create<IDataTransportService>();
        _scheduler = Mock.Create<IScheduler>();
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<bool>()))
            .DoInstead<Action, TimeSpan, bool>((action, _, _) => action());
        _dateTime = Mock.Create<IDateTimeStatic>();
        Mock.Arrange(() => _dateTime.UtcNow).Returns(() => _now);
        _sentMaps = new List<IDictionary<string, object>>();
        _sendStatuses = new Queue<DataTransportResponseStatus>();
        _onSend = null;
        Mock.Arrange(() => _dataTransportService.SendCommandResults(Arg.IsAny<IDictionary<string, object>>()))
            .Returns<IDictionary<string, object>>(map =>
            {
                _sentMaps.Add(map);
                _onSend?.Invoke();
                return _sendStatuses.Count > 0 ? _sendStatuses.Dequeue() : DataTransportResponseStatus.RequestSuccessful;
            });
        Agent.IsAgentShuttingDown = false;
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var service in _services)
        {
            service.Dispose();
        }

        Agent.IsAgentShuttingDown = false;
    }

    private CommandService CreateService()
    {
        var service = new CommandService(_dataTransportService, _scheduler, _dateTime);
        _services.Add(service);
        return service;
    }

    private static AgentCommandsReceivedEvent EventOf(string json) =>
        new AgentCommandsReceivedEvent(JsonConvert.DeserializeObject<List<CommandModel>>(json));

    private void AssertResultsSent(int times) =>
        Mock.Assert(() => _dataTransportService.SendCommandResults(Arg.IsAny<IDictionary<string, object>>()), Occurs.Exactly(times));

    private void AssertExecuteOnceCalls(Occurs occurs) =>
        Mock.Assert(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<bool>()), occurs);

    [Test]
    public void TestProcessCommand()
    {
        var command = new PingCommand();
        var commandService = CreateService();
        commandService.AddCommands(command);
        var commands = JsonConvert.DeserializeObject<IEnumerable<CommandModel>>("[[1,{name:\"ping\",arguments:{}}],[2,{name:\"ping\",arguments:{}}]]");

        var results = commandService.ProcessCommands(commands);

        Assert.That(results, Has.Count.EqualTo(2));
    }

    [Test]
    public void TestRestartCommand()
    {
        var command = new RestartCommand();
        var commandService = CreateService();
        commandService.AddCommands(command);
        var serverCommand = JsonConvert.DeserializeObject<IEnumerable<CommandModel>>("[[666,{name:\"restart\",arguments:{}}]]");

        var processingResults = commandService.ProcessCommands(serverCommand);

        Assert.Multiple(() =>
        {
            Assert.That(processingResults.ContainsKey("666"), Is.True);
            Assert.That(processingResults["666"], Is.Null);
        });
    }

    [Test]
    public void verify_start_profiler_command_gets_processed()
    {
        var command = new MockCommand("start_profiler");
        var commandService = CreateService();
        commandService.AddCommands(command);
        var commands = JsonConvert.DeserializeObject<IEnumerable<CommandModel>>("[[666,{name:\"start_profiler\",arguments:{}}]]");

        Assert.That(command.Attempts, Is.EqualTo(0));
        commandService.ProcessCommands(commands);
        Assert.That(command.Attempts, Is.EqualTo(1));
    }

    [Test]
    public void verify_start_profiler_command_requires_profile_id_argument()
    {
        var command = new MockCommand("start_profiler");
        command.RequiredArguments.Add("profile_id");

        var commandService = CreateService();
        commandService.AddCommands(command);
        var commands = JsonConvert.DeserializeObject<IEnumerable<CommandModel>>("[[666,{name:\"start_profiler\",arguments:{}}]]");

        commandService.ProcessCommands(commands);
    }

    [Test]
    public void verify_stop_profiler_command_gets_processed()
    {
        var command = new MockCommand("stop_profiler");
        var commandService = CreateService();
        commandService.AddCommands(command);
        var commands = JsonConvert.DeserializeObject<IEnumerable<CommandModel>>("[[666,{name:\"stop_profiler\",arguments:{}}]]");

        Assert.That(command.Attempts, Is.EqualTo(0));
        commandService.ProcessCommands(commands);
        Assert.That(command.Attempts, Is.EqualTo(1));
    }

    [Test]
    public void a_command_that_throws_reports_an_error_instead_of_aborting_the_batch()
    {
        var throwingCommand = new ThrowingCommand("throws");
        var pingCommand = new PingCommand();
        var commandService = CreateService();
        commandService.AddCommands(throwingCommand, pingCommand);
        var commands = JsonConvert.DeserializeObject<IEnumerable<CommandModel>>(
            "[[1,{name:\"throws\",arguments:{}}],[2,{name:\"ping\",arguments:{}}]]");

        var results = commandService.ProcessCommands(commands);

        Assert.Multiple(() =>
        {
            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(((IDictionary<string, object>)results["1"]).ContainsKey("error"), Is.True);
            Assert.That(((IDictionary<string, object>)results["1"]).ContainsKey("errors"), Is.True);
            Assert.That(pingCommand.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public void CommandWithoutArguments_RunsWithEmptyArguments()
    {
        var ping = new MockCommand("ping");
        var commandService = CreateService();
        commandService.AddCommands(ping);
        var commands = JsonConvert.DeserializeObject<IEnumerable<CommandModel>>("[[7,{name:\"ping\"}]]");

        var results = commandService.ProcessCommands(commands);

        Assert.Multiple(() =>
        {
            Assert.That(ping.Attempts, Is.EqualTo(1));
            Assert.That(ping.LastArguments, Is.Empty);
            Assert.That(results.ContainsKey("7"), Is.True);
        });
    }

    [Test]
    public void Constructor_DoesNotScheduleAPoll()
    {
        CreateService();

        Mock.Assert(() => _scheduler.ExecuteEvery(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<TimeSpan?>(), Arg.IsAny<bool>()), Occurs.Never());
    }

    [Test]
    public void InlineCommand_IsProcessed_AndResultsSent()
    {
        var ping = new MockCommand("ping");
        var service = CreateService();
        service.AddCommands(ping);

        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[1,{name:\"ping\",arguments:{}}]]"));

        Assert.That(ping.Attempts, Is.EqualTo(1));
        Mock.Assert(() => _dataTransportService.SendCommandResults(Arg.Matches<IDictionary<string, object>>(r => r.ContainsKey("1"))), Occurs.Once());
    }

    [Test]
    public void SameId_WithinTenMinutes_IsNotRunAgain_NorReported()
    {
        var ping = new MockCommand("ping");
        var service = CreateService();
        service.AddCommands(ping);

        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[1,{name:\"ping\",arguments:{}}]]"));
        _now = _now.AddMinutes(9);
        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[1,{name:\"ping\",arguments:{}}]]"));

        Assert.That(ping.Attempts, Is.EqualTo(1));
        AssertResultsSent(1);
    }

    [Test]
    public void SameId_AfterMoreThanTenMinutes_RunsAgain_AndOtherIdsAreKept()
    {
        var ping = new MockCommand("ping");
        var service = CreateService();
        service.AddCommands(ping);

        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[1,{name:\"ping\",arguments:{}}]]"));
        _now = _now.AddMinutes(9);
        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[2,{name:\"ping\",arguments:{}}]]"));
        _now = _now.AddMinutes(2);
        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[1,{name:\"ping\",arguments:{}}],[2,{name:\"ping\",arguments:{}}]]"));

        Assert.That(ping.Attempts, Is.EqualTo(3));
        AssertResultsSent(3);
    }

    [Test]
    public void DuplicateIdInOneBatch_RunsOnce_AndSendsOneResult()
    {
        var ping = new MockCommand("ping");
        var service = CreateService();
        service.AddCommands(ping);

        Assert.DoesNotThrow(() => EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[3,{name:\"ping\",arguments:{}}],[3,{name:\"ping\",arguments:{}}]]")));

        Assert.That(ping.Attempts, Is.EqualTo(1));
        Mock.Assert(() => _dataTransportService.SendCommandResults(Arg.Matches<IDictionary<string, object>>(r => r.Count == 1 && r.ContainsKey("3"))), Occurs.Once());
    }

    [Test]
    public void WhenAgentIsShuttingDown_NothingIsScheduledOrRun()
    {
        var ping = new MockCommand("ping");
        var service = CreateService();
        service.AddCommands(ping);
        Agent.IsAgentShuttingDown = true;

        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[1,{name:\"ping\",arguments:{}}]]"));

        Assert.That(ping.Attempts, Is.EqualTo(0));
        AssertExecuteOnceCalls(Occurs.Never());
    }

    [Test]
    public void RunQueuedBeforeShutdown_DoesNotRunOrSend()
    {
        var ping = new MockCommand("ping");
        var service = CreateService();
        service.AddCommands(ping);
        Action queued = null;
        Mock.Arrange(() => _scheduler.ExecuteOnce(Arg.IsAny<Action>(), Arg.IsAny<TimeSpan>(), Arg.IsAny<bool>()))
            .DoInstead<Action, TimeSpan, bool>((action, _, _) => queued = action);
        PublishCommands(PingJson(1));
        Agent.IsAgentShuttingDown = true;

        queued();

        Assert.That(ping.Attempts, Is.EqualTo(0));
        AssertResultsSent(0);
    }

    [Test]
    public void AfterDispose_EventsAreNoLongerHandled()
    {
        var ping = new MockCommand("ping");
        var service = CreateService();
        service.AddCommands(ping);
        service.Dispose();

        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf("[[1,{name:\"ping\",arguments:{}}]]"));

        Assert.That(ping.Attempts, Is.EqualTo(0));
        AssertExecuteOnceCalls(Occurs.Never());
    }

    [Test]
    public void EmptyEvent_SchedulesNothing()
    {
        CreateService();

        EventBus<AgentCommandsReceivedEvent>.Publish(AgentCommandsReceivedEvent.Empty);

        AssertExecuteOnceCalls(Occurs.Never());
    }

    private static void PublishCommands(string json) =>
        EventBus<AgentCommandsReceivedEvent>.Publish(EventOf(json));

    private static void PublishEmpty() =>
        EventBus<AgentCommandsReceivedEvent>.Publish(AgentCommandsReceivedEvent.Empty);

    private static string PingJson(int id) => "[[" + id + ",{name:\"ping\",arguments:{}}]]";

    private string[] SentIds() => _sentMaps.Select(m => string.Join(",", m.Keys)).ToArray();

    private CommandService CreateServiceWithPing()
    {
        var service = CreateService();
        service.AddCommands(new MockCommand("ping"));
        return service;
    }

    [Test]
    public void RetainedResult_IsResentOnNextEvent_AndRemovedOnSuccess()
    {
        CreateServiceWithPing();
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);

        PublishCommands(PingJson(1));
        PublishEmpty();
        PublishEmpty();

        Assert.That(SentIds(), Is.EqualTo(new[] { "1", "1" }));
        Assert.That(_sentMaps[1], Is.SameAs(_sentMaps[0]));
        AssertExecuteOnceCalls(Occurs.Exactly(2));
    }

    [TestCase(DataTransportResponseStatus.Discard)]
    [TestCase(DataTransportResponseStatus.ReduceSizeIfPossibleOtherwiseDiscard)]
    public void NewResult_NotRetained_IsDropped(DataTransportResponseStatus status)
    {
        CreateServiceWithPing();
        _sendStatuses.Enqueue(status);

        PublishCommands(PingJson(1));
        PublishEmpty();

        Assert.That(SentIds(), Is.EqualTo(new[] { "1" }));
        AssertExecuteOnceCalls(Occurs.Once());
    }

    [Test]
    public void RetainedResult_StaysInBacklog_WhileRetryReturnsRetain()
    {
        CreateServiceWithPing();
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);

        PublishCommands(PingJson(1));
        PublishEmpty();
        PublishEmpty();
        PublishEmpty();

        Assert.That(SentIds(), Is.EqualTo(new[] { "1", "1", "1" }));
    }

    [TestCase(DataTransportResponseStatus.Discard)]
    [TestCase(DataTransportResponseStatus.ReduceSizeIfPossibleOtherwiseDiscard)]
    public void RetriedResult_NotRetained_IsDropped(DataTransportResponseStatus status)
    {
        CreateServiceWithPing();
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        _sendStatuses.Enqueue(status);

        PublishCommands(PingJson(1));
        PublishEmpty();
        PublishEmpty();

        Assert.That(SentIds(), Is.EqualTo(new[] { "1", "1" }));
    }

    [Test]
    public void Backlog_IsSentBeforeNewResults_InOrder()
    {
        CreateServiceWithPing();
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);

        PublishCommands(PingJson(1));
        PublishCommands(PingJson(2));
        PublishEmpty();

        Assert.That(SentIds(), Is.EqualTo(new[] { "1", "1", "2", "1", "2" }));
    }

    [Test]
    public void WhenAgentIsShuttingDown_BacklogIsNotRetried()
    {
        CreateServiceWithPing();
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        PublishCommands(PingJson(1));
        Agent.IsAgentShuttingDown = true;

        PublishEmpty();

        Assert.That(SentIds(), Is.EqualTo(new[] { "1" }));
        AssertExecuteOnceCalls(Occurs.Once());
    }

    [Test]
    public void Reconnect_ClearsBacklog_ButKeepsExecutedIds()
    {
        var ping = new MockCommand("ping");
        CreateService().AddCommands(ping);
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        PublishCommands(PingJson(1));

        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent());
        PublishEmpty();
        PublishCommands(PingJson(1));
        PublishCommands(PingJson(2));

        Assert.That(SentIds(), Is.EqualTo(new[] { "1", "2" }));
        Assert.That(ping.Attempts, Is.EqualTo(2));
        AssertExecuteOnceCalls(Occurs.Exactly(3));
    }

    [Test]
    public void CommandThatReconnects_DoesNotBlock_AndItsOwnResultIsRetainedAfterTheClear()
    {
        var service = CreateServiceWithPing();
        service.AddCommands(new ReconnectingCommand("restart"));
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        PublishCommands(PingJson(1));

        var completed = Task.Run(() => PublishCommands("[[9,{name:\"restart\",arguments:{}}]]")).Wait(TimeSpan.FromSeconds(10));
        PublishEmpty();

        Assert.That(completed, Is.True);
        Assert.That(SentIds(), Is.EqualTo(new[] { "1", "1", "9", "9" }));
    }

    [Test]
    public void ReconnectFromAnotherThread_DuringSend_DoesNotBlock_AndTheResultInFlightIsRetained()
    {
        CreateServiceWithPing();
        _sendStatuses.Enqueue(DataTransportResponseStatus.Retain);
        var publishCompleted = false;
        _onSend = () =>
        {
            _onSend = null;
            // The real reconnect holds the connection lock while publishing, on its own thread.
            publishCompleted = Task.Run(() => EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent())).Wait(TimeSpan.FromSeconds(5));
        };

        PublishCommands(PingJson(1));
        PublishEmpty();

        Assert.That(publishCompleted, Is.True);
        Assert.That(SentIds(), Is.EqualTo(new[] { "1", "1" }));
    }
}

public class ReconnectingCommand : AbstractCommand
{
    public ReconnectingCommand(string commandName)
    {
        Name = commandName;
    }

    public override object Process(IDictionary<string, object> arguments)
    {
        EventBus<AgentConnectedEvent>.Publish(new AgentConnectedEvent());
        return null;
    }
}

public class ThrowingCommand : AbstractCommand
{
    public ThrowingCommand(string commandName)
    {
        Name = commandName;
    }

    public override object Process(IDictionary<string, object> arguments)
    {
        throw new System.InvalidOperationException("boom");
    }
}

public class MockCommand : AbstractCommand
{
    public int Attempts = 0;

    public List<string> RequiredArguments = new List<string>();

    public IDictionary<string, object> LastArguments;

    public MockCommand(string commandName)
    {
        Name = commandName;
    }

    public override object Process(IDictionary<string, object> arguments)
    {
        Attempts++;
        LastArguments = arguments;
        return null;
    }
}

public class PingCommand : AbstractCommand
{
    public int Count { get; private set; }

    public PingCommand()
    {
        Count = 0;
        Name = "ping";
    }

    public override object Process(IDictionary<string, object> arguments)
    {
        Count++;
        return null;
    }
}