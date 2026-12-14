// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System;
using System.Collections.Generic;
using System.Globalization;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using NewRelic.IntegrationTests.Models;

namespace NewRelic.Agent.IntegrationTests.RemoteServiceFixtures;

public class MockNewRelicFixture : RemoteApplicationFixture
{
    private const string ApplicationDirectoryName = @"MockNewRelic";
    private const string ExecutableName = @"MockNewRelic.exe";

    public RemoteService MockNewRelicApplication { get; set; }

    public MockNewRelicFixture(RemoteApplication remoteApplication) : this(remoteApplication, Tfm.NetLatest)
    {
    }

    public MockNewRelicFixture(RemoteApplication remoteApplication, string mockTargetFramework) : base(remoteApplication)
    {
        MockNewRelicApplication = new RemoteService(ApplicationDirectoryName, ExecutableName, mockTargetFramework, ApplicationType.Bounded, true, true, true);

        Actions(
            setupConfiguration: () =>
            {
                //Always restore the New Relic config settings even if the mock collector is already running
                CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(DestinationNewRelicConfigFilePath, new[] { "configuration", "service" }, "host", "localhost");
                CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(DestinationNewRelicConfigFilePath, new[] { "configuration", "service" }, "port", MockNewRelicApplication.Port.ToString(CultureInfo.InvariantCulture));

                //Increase the timeout for requests to the mock collector to 5 seconds - default is 2 seconds.
                //This assists in timing issues when spinning up both the mock collector and test application.
                CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(DestinationNewRelicConfigFilePath, new[] { "configuration", "service" }, "requestTimeout", "5000");

                if (MockNewRelicApplication.IsRunning)
                {
                    return;
                }

                var environmentVariables = new Dictionary<string, string>();

                MockNewRelicApplication.TestLogger = new XUnitTestLogger(TestLogger);
                MockNewRelicApplication.DeleteWorkingSpace();
                MockNewRelicApplication.CopyToRemote();
                MockNewRelicApplication.Start(string.Empty, environmentVariables, doProfile: false);

#if NETFRAMEWORK
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
                    ServicePointManager.ServerCertificateValidationCallback = delegate
                    {
                        //force trust on all certificates for simplicity
                        return true;
                    };
#endif
                //Core apps need the collector warmed up before the core app is started so we cannot
                //wait until exerciseApplication is called to call these methods
                WarmUpCollector();
                LogSslNegotiationMessage();
            }
        );
    }

    public string WarmUpCollector()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/WarmUpCollector";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Warming up collector via: {address}");

        return GetString(address);
    }

    public IEnumerable<CollectedRequest> GetCollectedRequests()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/CollectedRequests";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Get collected requests via: {address}");

        return GetJson<List<CollectedRequest>>(address);
    }

    public void TriggerThreadProfile()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/TriggerThreadProfile";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Trigger thread profile via: {address}");

        GetStringAndIgnoreResult(address);
    }

    public void TriggerCustomInstrumentationEditorAgentCommand()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/TriggerCustomInstrumentationEditorAgentCommand";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Trigger custom instrumentation editor via: {address}");

        GetStringAndIgnoreResult(address);
    }

    public void TriggerStartContinuousProfiler(string include = "cpu", int? sampleIntervalMs = null, int? cpuReportIntervalMs = null)
    {
        var query = new List<string> { $"include={include}" };
        if (sampleIntervalMs.HasValue) query.Add($"sampleInterval={sampleIntervalMs.Value}");
        if (cpuReportIntervalMs.HasValue) query.Add($"cpuReportInterval={cpuReportIntervalMs.Value}");

        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/TriggerStartContinuousProfiler?{string.Join("&", query)}";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Trigger start_continuous_profiling via: {address}");

        GetStringAndIgnoreResult(address);
    }

    public void TriggerStopContinuousProfiler(string include = "cpu")
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/TriggerStopContinuousProfiler?include={include}";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Trigger stop_continuous_profiling via: {address}");

        GetStringAndIgnoreResult(address);
    }

    // Makes the next metric_data response carry the last delivered command batch again (same ids).
    public void RedeliverLastCommands()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/RedeliverLastCommands";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Redeliver last commands via: {address}");

        GetStringAndIgnoreResult(address);
    }

    // Makes the next <count> agent_command_results calls return HTTP 503.
    public void FailNextCommandResults(int count = 1)
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/FailNextCommandResults?count={count}";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Fail next {count} agent_command_results via: {address}");

        GetStringAndIgnoreResult(address);
    }

    public IEnumerable<AgentCommandResultsCall> GetCommandResultsCalls()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/CommandResultsCalls";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Get agent_command_results calls via: {address}");

        return GetJson<List<AgentCommandResultsCall>>(address);
    }

    public void SetCustomInstrumentationEditorOnConnect()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/SetCustomInstrumentationEditorOnConnect";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Set custom instrumentation editor on connect via: {address}");

        GetStringAndIgnoreResult(address);
    }

    public void SetAiMonitoringServerConfigOnConnect(bool? enabled = null, bool? streaming = null, bool? recordContent = null, bool? collectAi = null, bool? basicTelemetry = null)
    {
        var query = new List<string>();
        if (enabled.HasValue) query.Add($"enabled={enabled.Value.ToString().ToLower()}");
        if (streaming.HasValue) query.Add($"streaming={streaming.Value.ToString().ToLower()}");
        if (recordContent.HasValue) query.Add($"recordContent={recordContent.Value.ToString().ToLower()}");
        if (collectAi.HasValue) query.Add($"collectAi={collectAi.Value.ToString().ToLower()}");
        if (basicTelemetry.HasValue) query.Add($"basicTelemetry={basicTelemetry.Value.ToString().ToLower()}");

        var queryString = query.Count > 0 ? "?" + string.Join("&", query) : string.Empty;
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/SetAiMonitoringServerConfigOnConnect{queryString}";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Set AI Monitoring server config on connect via: {address}");

        GetStringAndIgnoreResult(address);
    }

    public IEnumerable<ProfilesSummaryDto> GetCollectedOtlpProfiles(int count = 10)
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/v1/profiles/collected?n={count}";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Get collected OTLP profiles via: {address}");

        return GetJson<List<ProfilesSummaryDto>>(address) ?? new List<ProfilesSummaryDto>();
    }

    public int GetCollectedOtlpProfilesCount()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/v1/profiles/count";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Get collected OTLP profiles count via: {address}");

        return Convert.ToInt32(GetString(address));
    }

    // Force the mock's /v1/profiles endpoint to return the given HTTP status (e.g. 500) for every subsequent
    // POST, so a test can drive the agent's send-failure / backoff-retry path against a failing ingest
    // endpoint. Pass 0 to resume normal 200 responses.
    public void SetOtlpProfilesResponseStatus(int status)
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/v1/profiles/response-status?status={status}";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Set OTLP profiles response status {status} via: {address}");

        GetStringAndIgnoreResult(address);
    }

    public HeaderValidationData GetRequestHeaderMapValidationData()
    {
        var address = $"https://localhost:{MockNewRelicApplication.Port}/agent_listener/HeaderValidation";

        TestLogger?.WriteLine($"[MockNewRelicFixture] Get request_header_map HeaderValidation via: {address}");

        return GetJson<HeaderValidationData>(address);
    }

    private void LogSslNegotiationMessage()
    {
        TestLogger?.WriteLine($"[MockNewRelicFixture] The MockNewRelic application uses a self-signed cert that will not be trusted " +
                              $"on most machines. Test applications leveraging this will need to have the proper TLS types enabled and " +
                              $"will need to override cert validation checks to let the untrusted cert pass. If you encounter an error " +
                              $"such as 'System.Net.WebException: The underlying connection was closed: Could not establish trust " +
                              $"relationship for the SSL/TLS secure channel. ---> System.Security.Authentication.AuthenticationException: " +
                              $"The remote certificate is invalid according to the validation procedure.', you'll need to take those steps. " +
                              $"See the readme in the root folder of the MockNewRelic application");
    }

    public override void Initialize()
    {
        try
        {
            base.Initialize();

            AgentLog.WaitForLogLine(AgentLogFile.ShutdownLogLineRegex, TimeSpan.FromMinutes(2));
            MockNewRelicApplication.Shutdown();
            MockNewRelicApplication.CapturedOutput?.WriteProcessOutputToLog("MockNewRelic application:");
        }
        catch (Exception)
        {
            MockNewRelicApplication.Shutdown();
            MockNewRelicApplication.CapturedOutput?.WriteProcessOutputToLog("MockNewRelic application:");
            throw;
        }
    }

    public override void ShutdownRemoteApplication()
    {
        base.ShutdownRemoteApplication();
        AgentLog.WaitForLogLine(AgentLogFile.ShutdownLogLineRegex, TimeSpan.FromMinutes(2));
        MockNewRelicApplication.Shutdown();
    }

    public override void Dispose()
    {
        MockNewRelicApplication.Shutdown(true);
        MockNewRelicApplication.Dispose();
        base.Dispose();
    }

    public override void WriteProcessOutputToLog()
    {
        MockNewRelicApplication.CapturedOutput.WriteProcessOutputToLog("MockNewRelic application:");
        base.WriteProcessOutputToLog();
    }
}