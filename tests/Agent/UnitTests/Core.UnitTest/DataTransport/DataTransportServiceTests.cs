// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using NewRelic.Agent.Configuration;
using NewRelic.Agent.Core.AgentHealth;
using NewRelic.Agent.Core.Aggregators;
using NewRelic.Agent.Core.Events;
using NewRelic.Agent.Core.Fixtures;
using NewRelic.Agent.Core.SharedInterfaces;
using NewRelic.Agent.Core.Time;
using NewRelic.Agent.Core.Utilities;
using NewRelic.Agent.Core.WireModels;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Telerik.JustMock;

namespace NewRelic.Agent.Core.DataTransport;

public class SendTransactionEventDataTransportServiceTests : DataTransportServiceTestBase
{
    protected override DataTransportResponseStatus ExecuteRequest(DataTransportService service)
    {
        return service.Send(Arg.IsAny<EventHarvestData>(), Enumerable.Empty<TransactionEventWireModel>(), Arg.IsAny<string>());
    }

    protected override string GetExpectedDestinationAreaName()
    {
        return "analytic_event_data";
    }
}

public class SendLogEventDataTransportServiceTests : DataTransportServiceTestBase
{
    protected override DataTransportResponseStatus ExecuteRequest(DataTransportService service)
    {
        return service.Send(Arg.IsAny<LogEventWireModelCollection>(), Arg.IsAny<string>());
    }

    protected override string GetExpectedDestinationAreaName()
    {
        return "log_event_data";
    }
}

[TestFixture]
public abstract class DataTransportServiceTestBase
{
    protected abstract DataTransportResponseStatus ExecuteRequest(DataTransportService service);
    protected abstract string GetExpectedDestinationAreaName();

    private DataTransportService _dataTransportService;
    private IConnectionManager _connectionManager;
    private IConfiguration _configuration;
    private DisposableCollection _disposableCollection;
    private IAgentHealthReporter _agentHealthReporter;
    private IConnectionHandler _connectionHandler;
    private IScheduler _scheduler;
    private IDateTimeStatic _dateTimeStatic;

    public static readonly Exception[] ExceptionsThatShouldTriggerSupportabilityMetrics =
    {
        new Exception("plain exception"),
        new SocketException(-1),
        new WebException()
    };

    [SetUp]
    public void SetUp()
    {
        _disposableCollection = new DisposableCollection();

        _configuration = Mock.Create<IConfiguration>();
        Mock.Arrange(() => _configuration.AgentRunId).Returns("MyAgentRunId");
        _disposableCollection.Add(new ConfigurationAutoResponder(_configuration));

        _connectionHandler = Mock.Create<IConnectionHandler>();
        _scheduler = Mock.Create<IScheduler>();
        _connectionManager = Mock.Create<IConnectionManager>();
        _dateTimeStatic = Mock.Create<IDateTimeStatic>();
        _agentHealthReporter = Mock.Create<IAgentHealthReporter>();
        _disposableCollection.Add(_dataTransportService = new DataTransportService(_connectionManager, _dateTimeStatic, _agentHealthReporter));
    }

    [TearDown]
    public void TearDown()
    {
        _disposableCollection.Dispose();
        _connectionManager.Dispose();
    }

    [Test]
    public void SendXyz_ReturnsSuccessful_IfRequestSuccessful()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Returns<string, object[]>(null);

        var result = ExecuteRequest(_dataTransportService);

        Assert.That(result, Is.EqualTo(DataTransportResponseStatus.RequestSuccessful));
    }

    [TestCase((HttpStatusCode)400, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)401, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)403, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)404, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)405, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)407, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)408, DataTransportResponseStatus.Retain)]
    [TestCase((HttpStatusCode)409, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)410, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)411, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)413, DataTransportResponseStatus.ReduceSizeIfPossibleOtherwiseDiscard)]
    [TestCase((HttpStatusCode)414, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)415, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)417, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)429, DataTransportResponseStatus.Retain)]
    [TestCase((HttpStatusCode)431, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)500, DataTransportResponseStatus.Retain)]
    [TestCase((HttpStatusCode)503, DataTransportResponseStatus.Retain)]
    [TestCase((HttpStatusCode)333, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)444, DataTransportResponseStatus.Discard)]
    [TestCase((HttpStatusCode)555, DataTransportResponseStatus.Discard)]
    public void SendXyz_ReturnsCorrectRetention_IfHttpException(HttpStatusCode statusCode, DataTransportResponseStatus expected)
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(new HttpException(statusCode, null));

        var actual = ExecuteRequest(_dataTransportService);

        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void SendXyz_ReturnsCommunicationError_IfSocketException()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(new SocketException(-1));

        var result = ExecuteRequest(_dataTransportService);

        Assert.That(result, Is.EqualTo(DataTransportResponseStatus.Retain));
    }

    [Test]
    public void SendXyz_ReturnsCommunicationError_IfWebException()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(new WebException());

        var result = ExecuteRequest(_dataTransportService);

        Assert.That(result, Is.EqualTo(DataTransportResponseStatus.Retain));
    }

    [Test]
    public void SendXyz_ReturnsCorrectRetention_IfOperationCanceledException()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(new OperationCanceledException());

        var result = ExecuteRequest(_dataTransportService);

        Assert.That(result, Is.EqualTo(DataTransportResponseStatus.Retain));
    }

    [Test]
    public void SendXyz_ReturnsOtherError_IfOtherException()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(new Exception());

        var result = ExecuteRequest(_dataTransportService);

        Assert.That(result, Is.EqualTo(DataTransportResponseStatus.Discard));
    }

    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.Conflict)]
    public void SendXyz_PublishesRestartAgentEvent_ForCertainHttpStatusCodes(HttpStatusCode statusCode)
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(new HttpException(statusCode, null));

        using (new EventExpectation<RestartAgentEvent>())
        {
            ExecuteRequest(_dataTransportService);
        }
    }

    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.Conflict)]
    public void SendXyz_ConnectionHandler_DisconnectAndConnectAreCalled_ForCertainHttpStatusCodes(HttpStatusCode statusCode)
    {
        _connectionManager = new ConnectionManager(_connectionHandler, _scheduler);
        _disposableCollection.Add(_dataTransportService = new DataTransportService(_connectionManager, _dateTimeStatic, _agentHealthReporter));

        Mock.Arrange(() => _connectionHandler.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(new HttpException(statusCode, null));

        ExecuteRequest(_dataTransportService);

        Mock.Assert(() => _connectionHandler.Disconnect(), Occurs.Once());
        Mock.Assert(() => _connectionHandler.Connect(), Occurs.Once());
    }

    [Test]
    public void SendXyz_PublishesShutdownAgentEvent_IfForHttpStatusCodeGone()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(new HttpException(HttpStatusCode.Gone, null));

        using (new EventExpectation<KillAgentEvent>())
        {
            ExecuteRequest(_dataTransportService);
        }
    }

    [Test]
    public void SendXyz_GenerateCollectorErrorExceptionSupportabilityMetrics_ForHttpExceptions()
    {
        var exception = new HttpException(HttpStatusCode.InternalServerError, "Internal Server Error");

        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(exception);

        ExecuteRequest(_dataTransportService);

        Mock.Assert(() => _agentHealthReporter.ReportSupportabilityCollectorErrorException(Arg.Is(GetExpectedDestinationAreaName()), Arg.IsAny<TimeSpan>(), Arg.Is(exception.StatusCode)));
    }

    [Test, TestCaseSource(nameof(ExceptionsThatShouldTriggerSupportabilityMetrics))]
    public void SendXyz_GenerateCollectorErrorExceptionSupportabilityMetrics_ForExceptions(Exception exception)
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .Throws(exception);

        ExecuteRequest(_dataTransportService);

        Mock.Assert(() => _agentHealthReporter.ReportSupportabilityCollectorErrorException(Arg.Is(GetExpectedDestinationAreaName()), Arg.IsAny<TimeSpan>(), Arg.IsNull<HttpStatusCode?>()));
    }
}

[TestFixture]
public class MetricDataInlineCommandsTests
{
    private DataTransportService _dataTransportService;
    private IConnectionManager _connectionManager;
    private IConfiguration _configuration;
    private DisposableCollection _disposableCollection;
    private IAgentHealthReporter _agentHealthReporter;
    private IDateTimeStatic _dateTimeStatic;

    [SetUp]
    public void SetUp()
    {
        _disposableCollection = new DisposableCollection();

        _configuration = Mock.Create<IConfiguration>();
        Mock.Arrange(() => _configuration.AgentRunId).Returns("MyAgentRunId");
        _disposableCollection.Add(new ConfigurationAutoResponder(_configuration));

        _connectionManager = Mock.Create<IConnectionManager>();
        _dateTimeStatic = Mock.Create<IDateTimeStatic>();
        _agentHealthReporter = Mock.Create<IAgentHealthReporter>();
        _disposableCollection.Add(_dataTransportService = new DataTransportService(_connectionManager, _dateTimeStatic, _agentHealthReporter));

        // Constructed at the default time; later sends see a later time so the batch is not dropped.
        Mock.Arrange(() => _dateTimeStatic.UtcNow).Returns(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc));
    }

    [TearDown]
    public void TearDown()
    {
        _disposableCollection.Dispose();
        _connectionManager.Dispose();
    }

    private static MetricWireModel AMetric()
    {
        return MetricWireModel.BuildMetric("DotNet/metric1", null, MetricDataWireModel.BuildTimingData(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1)));
    }

    [Test]
    public void MetricSend_WithCommands_PublishesThem_AndStatusIsSuccessful()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("metric_data", Arg.IsAny<object[]>()))
            .Returns(JArray.Parse("[[886,{\"name\":\"restart\",\"arguments\":{}}]]"));
        var received = new List<AgentCommandsReceivedEvent>();
        using var _ = new EventSubscription<AgentCommandsReceivedEvent>(received.Add);

        var status = _dataTransportService.Send(new[] { AMetric() }, "txn");

        Assert.That(status, Is.EqualTo(DataTransportResponseStatus.RequestSuccessful));
        Assert.That(received.Single().Commands.Single().CommandId, Is.EqualTo(886));
    }

    [Test]
    public void MetricSend_WithNullReturnValue_PublishesEmptyEvent()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("metric_data", Arg.IsAny<object[]>()))
            .Returns((object)null);
        var received = new List<AgentCommandsReceivedEvent>();
        using var _ = new EventSubscription<AgentCommandsReceivedEvent>(received.Add);

        var status = _dataTransportService.Send(new[] { AMetric() }, "txn");

        Assert.That(status, Is.EqualTo(DataTransportResponseStatus.RequestSuccessful));
        Assert.That(received.Single(), Is.SameAs(AgentCommandsReceivedEvent.Empty));
    }

    [Test]
    public void MetricSend_WithMalformedReturnValue_IsSuccessful_AndPublishesEmptyEvent()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("metric_data", Arg.IsAny<object[]>()))
            .Returns(JObject.Parse("{\"a\":1}"));
        var received = new List<AgentCommandsReceivedEvent>();
        using var _ = new EventSubscription<AgentCommandsReceivedEvent>(received.Add);

        var status = _dataTransportService.Send(new[] { AMetric() }, "txn");

        Assert.That(status, Is.EqualTo(DataTransportResponseStatus.RequestSuccessful));
        Assert.That(received.Single(), Is.SameAs(AgentCommandsReceivedEvent.Empty));
    }

    [Test]
    public void MetricSend_WhenSubscriberThrows_StillReturnsSuccessful()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("metric_data", Arg.IsAny<object[]>()))
            .Returns(JArray.Parse("[[886,{\"name\":\"restart\",\"arguments\":{}}]]"));
        using var _ = new EventSubscription<AgentCommandsReceivedEvent>(_ => throw new InvalidOperationException("boom"));

        var status = _dataTransportService.Send(new[] { AMetric() }, "txn");

        Assert.That(status, Is.EqualTo(DataTransportResponseStatus.RequestSuccessful));
    }

    [Test]
    public void MetricSend_WithHttpException_Retains_AndPublishesNothing()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("metric_data", Arg.IsAny<object[]>()))
            .Throws(new HttpException(HttpStatusCode.ServiceUnavailable, null));
        var received = new List<AgentCommandsReceivedEvent>();
        using var _ = new EventSubscription<AgentCommandsReceivedEvent>(received.Add);

        var status = _dataTransportService.Send(new[] { AMetric() }, "txn");

        Assert.That(status, Is.EqualTo(DataTransportResponseStatus.Retain));
        Assert.That(received, Is.Empty);
    }

    [Test]
    public void MetricSend_WithSocketException_Retains_AndPublishesNothing()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("metric_data", Arg.IsAny<object[]>()))
            .Throws(new SocketException(-1));
        var received = new List<AgentCommandsReceivedEvent>();
        using var _ = new EventSubscription<AgentCommandsReceivedEvent>(received.Add);

        var status = _dataTransportService.Send(new[] { AMetric() }, "txn");

        Assert.That(status, Is.EqualTo(DataTransportResponseStatus.Retain));
        Assert.That(received, Is.Empty);
    }

    [Test]
    public void MetricSend_WithNoMetrics_PublishesNothing()
    {
        var received = new List<AgentCommandsReceivedEvent>();
        using var _ = new EventSubscription<AgentCommandsReceivedEvent>(received.Add);

        var status = _dataTransportService.Send(Enumerable.Empty<MetricWireModel>(), "txn");

        Assert.That(status, Is.EqualTo(DataTransportResponseStatus.RequestSuccessful));
        Assert.That(received, Is.Empty);
    }
}

[TestFixture]
public class SendCommandResultsTests
{
    private DataTransportService _dataTransportService;
    private IConnectionManager _connectionManager;
    private IConfiguration _configuration;
    private DisposableCollection _disposableCollection;
    private IAgentHealthReporter _agentHealthReporter;
    private IDateTimeStatic _dateTimeStatic;

    private static readonly IDictionary<string, object> Results = new Dictionary<string, object> { { "1", null } };

    [SetUp]
    public void SetUp()
    {
        _disposableCollection = new DisposableCollection();

        _configuration = Mock.Create<IConfiguration>();
        Mock.Arrange(() => _configuration.AgentRunId).Returns("MyAgentRunId");
        _disposableCollection.Add(new ConfigurationAutoResponder(_configuration));

        _connectionManager = Mock.Create<IConnectionManager>();
        _dateTimeStatic = Mock.Create<IDateTimeStatic>();
        _agentHealthReporter = Mock.Create<IAgentHealthReporter>();
        _disposableCollection.Add(_dataTransportService = new DataTransportService(_connectionManager, _dateTimeStatic, _agentHealthReporter));
    }

    [TearDown]
    public void TearDown()
    {
        _disposableCollection.Dispose();
        _connectionManager.Dispose();
    }

    [Test]
    public void SendCommandResults_ReturnsSuccessful_AndSendsToAgentCommandResults()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("agent_command_results", Arg.IsAny<object[]>()))
            .Returns((object)null);

        var status = _dataTransportService.SendCommandResults(Results);

        Assert.That(status, Is.EqualTo(DataTransportResponseStatus.RequestSuccessful));
        Mock.Assert(() => _connectionManager.SendDataRequest<object>("agent_command_results", Arg.IsAny<object[]>()), Occurs.Once());
    }

    [TestCase(HttpStatusCode.ServiceUnavailable, DataTransportResponseStatus.Retain)]
    [TestCase(HttpStatusCode.BadRequest, DataTransportResponseStatus.Discard)]
    [TestCase(HttpStatusCode.RequestEntityTooLarge, DataTransportResponseStatus.ReduceSizeIfPossibleOtherwiseDiscard)]
    public void SendCommandResults_MapsHttpStatus(HttpStatusCode statusCode, DataTransportResponseStatus expected)
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("agent_command_results", Arg.IsAny<object[]>()))
            .Throws(new HttpException(statusCode, null));

        Assert.That(_dataTransportService.SendCommandResults(Results), Is.EqualTo(expected));
    }

    [Test]
    public void SendCommandResults_ReturnsRetain_OnSocketException()
    {
        Mock.Arrange(() => _connectionManager.SendDataRequest<object>("agent_command_results", Arg.IsAny<object[]>()))
            .Throws(new SocketException(-1));

        Assert.That(_dataTransportService.SendCommandResults(Results), Is.EqualTo(DataTransportResponseStatus.Retain));
    }
}
