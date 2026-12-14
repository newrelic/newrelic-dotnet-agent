// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.OtelDistro;

// The owner's REVERSIBLE precedence rule (2026-12-02) proven live in OTel distro mode: NR shipped > OTel built-in >
// customer XML. A customer custom-instrumentation point whose method is already instrumented by a compiled NR shipped
// site that is on, or by an OTel built-in integration active in this process, is NOT registered, does not fire, and
// logs a Warn naming the owner. This deliberately differs from agent mode, where a customer point can win the single
// point pick.
//
// One console MFA app exercises both ownership kinds in one run, with one customer XML (Integration.Testing.PrecedenceTest.xml):
//   * NR-shipped-owned: System.Net.Http SendAsync - SocketsHttpHandler.SendAsync(HttpRequestMessage, CancellationToken)
//     on .NET 5+ and HttpClient.SendAsync(HttpRequestMessage, HttpCompletionOption, CancellationToken) on .NET Framework,
//     both owned by NR's shipped HttpClient wrapper (DefaultTracerFactory). HttpClientDriver makes one GET to a local
//     responder inside a transaction, so the shipped External metric is present while the customer point is suppressed.
//   * OTel-built-in-owned: log4net log4net.Util.AppenderAttachedImpl.AppendLoopOnAppenders(log4net.Core.LoggingEvent),
//     owned by OTel's Log4Net integration. NR's own log4net wrapper targets a different method
//     (log4net.Repository.Hierarchy.Logger.CallAppenders), and the Log4Net integration id is never in the distro's
//     NR-over-OTel disable list (NR has no row that disables it), so OTel keeps ownership and the customer point is
//     suppressed by the OTel branch of the gate. LoggingTester loads log4net and logs inside a transaction, which calls
//     AppendLoopOnAppenders through the attached appender.
//
// This namespace is deliberately not in integration_all (.github/workflows/test_selection.yml): not run by CI until the
// distro is packaged, matching every other OtelDistro class. Requires NR_DEV_OTEL_HOME. Trait convention matches the
// other OtelDistro files: the .NET Framework class carries [Trait("Platform", "WindowsOnly")]; the CoreOldest class is
// untraited.
public abstract class CustomXmlPrecedenceDistroTestsBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : ConsoleDynamicMethodFixture
{
    private const string ShippedMetricName = "Custom/PrecedenceShipped";
    private const string OtelMetricName = "Custom/PrecedenceOtel";
    private const string DefaultWrapperName = "NewRelic.Agent.Core.Wrapper.DefaultWrapper";
    private const string LogMessage = "PrecedenceLogMessage";
    private const string Log4NetOwnedType = "log4net.Util.AppenderAttachedImpl";
    private const string Log4NetOwnedMethod = "AppendLoopOnAppenders";
    private const string Log4NetOwnedParameters = "log4net.Core.LoggingEvent";

    private readonly TFixture _fixture;
    private readonly string _requestPath;

    // The System.Net.Http class and SendAsync signature NR's shipped HttpClient wrapper owns on this runtime:
    // SocketsHttpHandler on .NET 5+, HttpClient (the maxVersion="5.0" match) on .NET Framework.
    protected abstract string ShippedHttpClassName { get; }
    protected abstract string ShippedHttpSendAsyncParameters { get; }

    protected CustomXmlPrecedenceDistroTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;
        _fixture.SetTimeout(TimeSpan.FromMinutes(2));

        // Unique per test class so the loopback responder's received-requests and the External metric read only this run.
        _requestPath = "/" + GetType().Name;

        // NR-shipped-owned method: one HttpClient GET inside a transaction (the customer point on SendAsync is suppressed,
        // but the shipped External segment must still be produced).
        _fixture.AddCommand($"HttpClientDriver Get http://127.0.0.1:{LocalHttpResponder.Port}{_requestPath}");

        // OTel-built-in-owned method: load log4net and log inside a transaction (calls AppendLoopOnAppenders).
        _fixture.AddCommand($"LoggingTester SetFramework Log4net {RandomPortGenerator.NextPort()}");
        _fixture.AddCommand("LoggingTester Configure");
        _fixture.AddCommand($"LoggingTester CreateSingleLogMessageInTransaction {LogMessage} INFO");

        _fixture.AddActions(
            setupConfiguration: () =>
            {
                new NewRelicConfigModifier(_fixture.DestinationNewRelicConfigFilePath)
                    .ForceTransactionTraces()
                    .SetLogLevel("finest");

                WritePrecedenceXml(Path.Combine(_fixture.DestinationNewRelicExtensionsDirectoryPath, "Integration.Testing.PrecedenceTest.xml"));
            },
            exerciseApplication: () =>
            {
                // log4net loads last, so its suppression Warn is the latest of the two; waiting on it means both points
                // have been processed.
                _fixture.AgentLog.WaitForLogLine(OtelOwnedWarnRegex, TimeSpan.FromMinutes(2));
                // Independent proof the OTel-owned method actually executed: NR forwards the log line the app emitted, and
                // the only path from LoggingTester's log call to a forwarded record runs through log4net's
                // Logger.CallAppenders -> AppenderAttachedImpl.AppendLoopOnAppenders. If logging were skipped, this log
                // event never appears and the wait (and the fact's assertion) fail. The suppression Warn alone produces
                // no log_event_data for this message.
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.LogDataLogLineRegexFor(LogMessage), TimeSpan.FromMinutes(2));
                // A transaction has been transformed so the metric harvest has content.
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.TransactionTransformCompletedLogLineRegex, TimeSpan.FromMinutes(2));
            });

        _fixture.Initialize();
    }

    // The precedence-suppressed Warn for the NR-shipped-owned SendAsync point (DistroXmlRuntimeDiagnostics text).
    private string ShippedOwnedWarnRegex =>
        AgentLogBase.WarnLogLinePrefixRegex
        + "OTel distro mode: custom instrumentation point "
        + Regex.Escape(ShippedHttpClassName) + @"\.SendAsync\(" + Regex.Escape(ShippedHttpSendAsyncParameters)
        + @"\) \[.*?\] not applied: owned by NR .*";

    // The precedence-suppressed Warn for the OTel-built-in-owned log4net point. owned by "OTel LOG4NET (Log4Net)":
    // DistroOtelOwnership formats the owner id as "<ID upper> (<integration name>)".
    private string OtelOwnedWarnRegex =>
        AgentLogBase.WarnLogLinePrefixRegex
        + "OTel distro mode: custom instrumentation point "
        + Regex.Escape(Log4NetOwnedType) + @"\." + Log4NetOwnedMethod + @"\(" + Regex.Escape(Log4NetOwnedParameters)
        + @"\) \[.*?\] not applied: owned by OTel LOG4NET \(Log4Net\)\.";

    [Fact]
    public void CustomerPointOnShippedOwnedMethod_DoesNotFire()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        // The shipped HttpClient instrumentation still produces its External segment metric for the owned SendAsync.
        var shippedMetricStillPresent = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = @"External/all", CallCountAllHarvests = 1 },
            new Assertions.ExpectedMetric { metricName = @"External/127.0.0.1/Stream/GET", CallCountAllHarvests = 1 },
        };

        // The customer point, had it registered, would have produced Custom/PrecedenceShipped.
        var customerMetricSuppressed = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = ShippedMetricName },
        };

        var ownerWarns = _fixture.AgentLog.TryGetLogLines(ShippedOwnedWarnRegex).ToList();

        NrAssert.Multiple(
            () => Assertions.MetricsExist(shippedMetricStillPresent, metrics),
            () => Assertions.MetricsDoNotExist(customerMetricSuppressed, metrics),
            () => Assert.Single(ownerWarns)
        );
    }

    [Fact]
    public void CustomerPointOnOtelOwnedMethod_DoesNotFire()
    {
        var metrics = _fixture.AgentLog.GetMetrics().ToList();

        // The customer point, had it registered, would have produced Custom/PrecedenceOtel.
        var customerMetricSuppressed = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = OtelMetricName },
        };

        var ownerWarns = _fixture.AgentLog.TryGetLogLines(OtelOwnedWarnRegex).ToList();

        // Proof the OTel-owned method ran: the app's log line was forwarded, which only happens by way of
        // AppenderAttachedImpl.AppendLoopOnAppenders (via log4net's Logger.CallAppenders). Were logging skipped, no
        // forwarded record carries this message and this assertion fails, so the suppression is proven against a method
        // the app actually invoked - not merely against log4net.dll being loaded.
        var methodRan = _fixture.AgentLog.GetLogEventDataLogLines()
            .Any(line => !string.IsNullOrEmpty(line.Message) && line.Message.Contains(LogMessage));

        NrAssert.Multiple(
            () => Assertions.MetricsDoNotExist(customerMetricSuppressed, metrics),
            () => Assert.Single(ownerWarns),
            () => Assert.True(methodRan, $"Expected a forwarded log record containing '{LogMessage}', proving AppendLoopOnAppenders executed.")
        );
    }

    // One customer custom-instrumentation point per owner, each with an explicit signature so exactly the method the
    // owner instruments is targeted (AppendLoopOnAppenders has a LoggingEvent[] overload the OTel integration does not
    // own; naming the single-LoggingEvent parameter keeps the point unambiguous). DefaultWrapper + metricName is the
    // customer shape that would emit Custom/<metricName> if it were registered.
    private void WritePrecedenceXml(string path)
    {
        var xml =
$@"<?xml version=""1.0"" encoding=""utf-8""?>
<extension xmlns=""urn:newrelic-extension"">
  <instrumentation>
    <tracerFactory name=""{DefaultWrapperName}"" metricName=""PrecedenceShipped"">
      <match assemblyName=""System.Net.Http"" className=""{ShippedHttpClassName}"">
        <exactMethodMatcher methodName=""SendAsync"" parameters=""{ShippedHttpSendAsyncParameters}"" />
      </match>
    </tracerFactory>
    <tracerFactory name=""{DefaultWrapperName}"" metricName=""PrecedenceOtel"">
      <match assemblyName=""log4net"" className=""{Log4NetOwnedType}"">
        <exactMethodMatcher methodName=""{Log4NetOwnedMethod}"" parameters=""{Log4NetOwnedParameters}"" />
      </match>
    </tracerFactory>
  </instrumentation>
</extension>";
        File.WriteAllText(path, xml);
    }

    // Minimal HTTP/1.1 responder on a loopback port, process-wide: answers every request with 200 and closes the
    // connection, so the one HttpClient GET gets a clean External/127.0.0.1/Stream/GET without external network or an
    // URL ACL. Mirrors the responder proven in HttpClientOneExternalTests.
    private static class LocalHttpResponder
    {
        private static readonly Lazy<int> _port = new Lazy<int>(Start);

        public static int Port => _port.Value;

        public static ConcurrentQueue<string> ReceivedRequests { get; } = new ConcurrentQueue<string>();

        private static int Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var thread = new Thread(() => AcceptLoop(listener)) { IsBackground = true, Name = "PrecedenceLocalHttpResponder" };
            thread.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static void AcceptLoop(TcpListener listener)
        {
            while (true)
            {
                var client = listener.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(_ => Respond(client));
            }
        }

        private static void Respond(TcpClient client)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    var buffer = new byte[8192];
                    var received = new StringBuilder();
                    while (!received.ToString().Contains("\r\n\r\n"))
                    {
                        var read = stream.Read(buffer, 0, buffer.Length);
                        if (read == 0)
                            return;
                        received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    ReceivedRequests.Enqueue(received.ToString());

                    var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                    stream.Write(response, 0, response.Length);
                }
            }
            catch
            {
                // A failed exchange shows up in the assertions (no External metric); nothing to do here.
            }
        }
    }
}

public class CustomXmlPrecedenceDistroTestsCoreOldest : CustomXmlPrecedenceDistroTestsBase<ConsoleDynamicMethodFixtureCoreOldestDistro>
{
    protected override string ShippedHttpClassName => "System.Net.Http.SocketsHttpHandler";
    protected override string ShippedHttpSendAsyncParameters => "System.Net.Http.HttpRequestMessage,System.Threading.CancellationToken";

    public CustomXmlPrecedenceDistroTestsCoreOldest(ConsoleDynamicMethodFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class CustomXmlPrecedenceDistroTestsFW48 : CustomXmlPrecedenceDistroTestsBase<ConsoleDynamicMethodFixtureFW48Distro>
{
    protected override string ShippedHttpClassName => "System.Net.Http.HttpClient";
    protected override string ShippedHttpSendAsyncParameters => "System.Net.Http.HttpRequestMessage,System.Net.Http.HttpCompletionOption,System.Threading.CancellationToken";

    public CustomXmlPrecedenceDistroTestsFW48(ConsoleDynamicMethodFixtureFW48Distro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
