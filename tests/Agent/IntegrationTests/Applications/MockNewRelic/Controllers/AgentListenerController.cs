// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NewRelic.IntegrationTests.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MockNewRelic.Controllers;

[Route("agent_listener")]
public class AgentListenerController : Controller
{
    private const string ContentEncodingHeader = "Content-Encoding";
    private const string ReqeustHeaderKey = "NR-Session";
    private const string ReqeustHeaderValue = "TestHeaderValue";
    private static readonly Dictionary<string, string> _requestHeaderMap = new Dictionary<string, string> { { ReqeustHeaderKey, ReqeustHeaderValue } };
    private static readonly string EmptyResponse = "{}";

    private static List<CollectedRequest> _collectedRequests = new List<CollectedRequest>();
    private static readonly object _queuedCommandsLock = new object();
    private static List<AgentCommand> _queuedCommands = new List<AgentCommand>();

    // Command ids must be unique per process: the agent skips ids it already ran in the last 10 minutes.
    private static int _lastCommandId;

    // Redelivery state, guarded by _queuedCommandsLock: the last batch handed to the agent, and a one-shot flag
    // that makes the next metric_data response carry that batch again (same ids), like a cached command.
    private static List<AgentCommand> _lastDeliveredCommands;
    private static bool _redeliverLastCommands;

    // agent_command_results state, guarded by _commandResultsLock.
    private static readonly object _commandResultsLock = new object();
    private static readonly List<AgentCommandResultsCall> _commandResultsCalls = new List<AgentCommandResultsCall>();
    private static int _commandResultsFailuresRemaining;

    private static string _liveInstrumentation =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<extension xmlns=\"urn:newrelic-extension\">" +
        "<instrumentation>" +
        "<tracerFactory metricName=\"Live/CustomMethodDefaultTracer\">" +
        "<match assemblyName=\"BasicMvcApplication\" className=\"BasicMvcApplication.Controllers.CustomInstrumentationController\">" +
        "<exactMethodMatcher methodName=\"CustomMethodDefaultTracer\" />" +
        "</match>" +
        "</tracerFactory>" +
        "</instrumentation>" +
        "</extension>";

    private static bool _setLiveInstrumentationOnConnect = false;
    private static Dictionary<string, object> _aiMonitoringAgentConfigOnConnect = null;
    private static bool? _collectAiOnConnect = null;
    private static HeaderValidationData _headerValidationData = new HeaderValidationData();

    [HttpGet]
    [Route("WarmUpCollector")]
    public string WarmUpCollector()
    {
        return "All systems go.";
    }

    [HttpGet]
    [HttpPost]
    [HttpPut]
    [Route("invoke_raw_method")]
    public ActionResult<string> InvokeRawMethod([FromBody] byte[] body)
    {
        var capturedRequest = CaptureRequest(body);
        _collectedRequests.Add(capturedRequest);

        var collectorMethod = capturedRequest.Querystring
            .FirstOrDefault(qs => qs.Key == "method").Value;

        switch (collectorMethod)
        {
            case "preconnect":
            {
                var preconnectResponse = new Dictionary<string, object>
                {
                    ["redirect_host"] = Request.Host.Host
                };
                var host = new CollectorResponseEnvelope<Dictionary<string, object>>(null, preconnectResponse);

                return JsonConvert.SerializeObject(host);
            }
            case "connect":
            {
                var serverConfig = new Dictionary<string, object>();

                serverConfig["agent_run_id"] = Guid.NewGuid();
                var entityGuid = Guid.NewGuid();
                serverConfig["entity_guid"] = entityGuid;
                var otlpResourceAttributes = new Dictionary<string, string>(MockOtlpResourceAttributes.Values)
                {
                    ["entity.guid"] = entityGuid.ToString()
                };
                serverConfig["otlp_resource_attributes"] = otlpResourceAttributes;

                if (_setLiveInstrumentationOnConnect)
                {
                    var configObj = new Dictionary<string, object>
                    {
                        ["config"] = _liveInstrumentation,
                        ["name"] = "live_instrumentation"
                    };

                    var instrumentations = new List<Dictionary<string, object>>
                    {
                        configObj
                    };

                    serverConfig["instrumentation"] = instrumentations;
                }

                if (_aiMonitoringAgentConfigOnConnect != null)
                {
                    serverConfig["agent_config"] = _aiMonitoringAgentConfigOnConnect;
                }

                if (_collectAiOnConnect != null)
                {
                    serverConfig["collect_ai"] = _collectAiOnConnect.Value;
                }

                serverConfig["request_headers_map"] = _requestHeaderMap;

                var config = new CollectorResponseEnvelope<Dictionary<string, object>>(null, serverConfig);
                return JsonConvert.SerializeObject(config);
            }
            case "get_agent_commands":
            {
                var commands = DrainQueuedCommands();

                var result = new CollectorResponseEnvelope<List<AgentCommand>>(null, commands);
                return JsonConvert.SerializeObject(result);
            }
            case "metric_data":
            {
                var defaultNRSessonHeaderValue = HttpContext.Request.Headers[ReqeustHeaderKey].ToString();
                _headerValidationData.MetricDataHasMap = (!string.IsNullOrEmpty(defaultNRSessonHeaderValue) && defaultNRSessonHeaderValue == ReqeustHeaderValue) ? true : false;

                // Queued agent commands ride back to the agent in the metric_data return_value.
                var commands = DrainQueuedCommands();
                if (commands.Count == 0)
                {
                    return StatusCode(StatusCodes.Status202Accepted);
                }

                var result = new CollectorResponseEnvelope<List<AgentCommand>>(null, commands);
                return JsonConvert.SerializeObject(result);
            }
            case "agent_command_results":
            {
                var failThisCall = TryConsumeCommandResultsFailure();
                var status = failThisCall ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK;
                RecordCommandResultsCall(capturedRequest, status);

                if (failThisCall)
                {
                    return StatusCode(status);
                }

                return EmptyResponse;
            }
            case "analytic_event_data":
            {
                var defaultNRSessonHeaderValue = HttpContext.Request.Headers[ReqeustHeaderKey].ToString();
                _headerValidationData.AnalyticEventDataHasMap = (!string.IsNullOrEmpty(defaultNRSessonHeaderValue) && defaultNRSessonHeaderValue == ReqeustHeaderValue) ? true : false;
                return EmptyResponse;
            }
            case "transaction_sample_data":
            {
                var defaultNRSessonHeaderValue = HttpContext.Request.Headers[ReqeustHeaderKey].ToString();
                _headerValidationData.TransactionSampleDataHasMap = (!string.IsNullOrEmpty(defaultNRSessonHeaderValue) && defaultNRSessonHeaderValue == ReqeustHeaderValue) ? true : false;
                return EmptyResponse;
            }
            case "span_event_data":
            {
                var defaultNRSessonHeaderValue = HttpContext.Request.Headers[ReqeustHeaderKey].ToString();
                _headerValidationData.SpanEventDataHasMap = (!string.IsNullOrEmpty(defaultNRSessonHeaderValue) && defaultNRSessonHeaderValue == ReqeustHeaderValue) ? true : false;
                return EmptyResponse;
            }
        }

        return EmptyResponse;
    }

    private CollectedRequest CaptureRequest(byte[] body)
    {
        var collectedRequest = new CollectedRequest();

        collectedRequest.RequestBody = body;
        collectedRequest.Method = Request.Method;
        collectedRequest.Querystring = Request.Query.Select(q => new KeyValuePair<string, string>(q.Key, q.Value));
        collectedRequest.ContentEncoding = Request.Headers[ContentEncodingHeader];

        return collectedRequest;
    }

    [HttpGet]
    [Route("CollectedRequests")]
    public List<CollectedRequest> CollectedRequests()
    {
        return _collectedRequests;
    }

    [HttpGet]
    [Route("TriggerThreadProfile")]
    public void TriggerThreadProfile()
    {
        var threadProfileArguments = new Dictionary<string, object>();
        threadProfileArguments["profile_id"] = -1;
        threadProfileArguments["sample_period"] = 0.1F; //Agent enforces minimums
        threadProfileArguments["duration"] = 30; //Override is setup for tests so this value will work

        var threadProfileDetails = new CommandDetails("start_profiler", threadProfileArguments);
        var threadProfileCommand = new AgentCommand(NextCommandId(), threadProfileDetails);

        EnqueueCommand(threadProfileCommand);
    }

    [HttpGet]
    [Route("TriggerCustomInstrumentationEditorAgentCommand")]
    public void TriggerCustomInstrumentationEditorAgentCommand()
    {
        var configObj = new Dictionary<string, object>
        {
            ["config"] = _liveInstrumentation
        };

        var liveInstrumentationAgentCommandArguments = new Dictionary<string, object>
        {
            ["instrumentation"] = configObj
        };

        var liveInstrumentationAgentCommandDetails = new CommandDetails("instrumentation_update", liveInstrumentationAgentCommandArguments);
        var liveInstrumentationAgentCommand = new AgentCommand(NextCommandId(), liveInstrumentationAgentCommandDetails);

        EnqueueCommand(liveInstrumentationAgentCommand);
    }

    [HttpGet]
    [Route("TriggerStartContinuousProfiler")]
    public void TriggerStartContinuousProfiler(string include = "cpu", int? sampleInterval = null, int? cpuReportInterval = null)
    {
        var arguments = new Dictionary<string, object>
        {
            ["include"] = include.Split(',')
        };
        if (sampleInterval.HasValue)
            arguments["sample_interval"] = sampleInterval.Value;
        if (cpuReportInterval.HasValue)
            arguments["cpu_report_interval"] = cpuReportInterval.Value;

        var details = new CommandDetails("start_continuous_profiling", arguments);
        EnqueueCommand(new AgentCommand(NextCommandId(), details));
    }

    [HttpGet]
    [Route("TriggerStopContinuousProfiler")]
    public void TriggerStopContinuousProfiler(string include = "cpu")
    {
        var arguments = new Dictionary<string, object>
        {
            ["include"] = include.Split(',')
        };

        var details = new CommandDetails("stop_continuous_profiling", arguments);
        EnqueueCommand(new AgentCommand(NextCommandId(), details));
    }

    private static void EnqueueCommand(AgentCommand command)
    {
        lock (_queuedCommandsLock)
        {
            _queuedCommands.Add(command);
        }
    }

    private static List<AgentCommand> DrainQueuedCommands()
    {
        lock (_queuedCommandsLock)
        {
            var commands = _queuedCommands;
            _queuedCommands = new List<AgentCommand>();

            if (commands.Count > 0)
            {
                _lastDeliveredCommands = commands;
            }
            else if (_redeliverLastCommands && _lastDeliveredCommands != null)
            {
                _redeliverLastCommands = false;
                return new List<AgentCommand>(_lastDeliveredCommands);
            }

            return commands;
        }
    }

    private static bool TryConsumeCommandResultsFailure()
    {
        lock (_commandResultsLock)
        {
            if (_commandResultsFailuresRemaining <= 0)
            {
                return false;
            }

            _commandResultsFailuresRemaining--;
            return true;
        }
    }

    private static void RecordCommandResultsCall(CollectedRequest request, int status)
    {
        var call = new AgentCommandResultsCall { StatusCode = status, CommandIds = ParseCommandResultIds(request) };
        lock (_commandResultsLock)
        {
            _commandResultsCalls.Add(call);
        }
    }

    // The body is [agent_run_id, { "<command id>": <result>, ... }], deflate- or gzip-compressed unless tiny.
    private static List<int> ParseCommandResultIds(CollectedRequest request)
    {
        var encoding = request.ContentEncoding?.FirstOrDefault();
        using var raw = new MemoryStream(request.RequestBody);
        using var body = encoding switch
        {
            "deflate" => new ZLibStream(raw, CompressionMode.Decompress),
            "gzip" => (Stream)new GZipStream(raw, CompressionMode.Decompress),
            _ => raw
        };
        using var reader = new StreamReader(body);

        var payload = JArray.Parse(reader.ReadToEnd());
        return ((JObject)payload[1]).Properties().Select(p => int.Parse(p.Name, CultureInfo.InvariantCulture)).ToList();
    }

    private static int NextCommandId()
    {
        return Interlocked.Increment(ref _lastCommandId);
    }

    [HttpGet]
    [Route("RedeliverLastCommands")]
    public void RedeliverLastCommands()
    {
        lock (_queuedCommandsLock)
        {
            _redeliverLastCommands = true;
        }
    }

    [HttpGet]
    [Route("FailNextCommandResults")]
    public void FailNextCommandResults(int count = 1)
    {
        lock (_commandResultsLock)
        {
            _commandResultsFailuresRemaining = count;
        }
    }

    [HttpGet]
    [Route("CommandResultsCalls")]
    public List<AgentCommandResultsCall> CommandResultsCalls()
    {
        lock (_commandResultsLock)
        {
            return _commandResultsCalls.ToList();
        }
    }

    [HttpGet]
    [Route("SetCustomInstrumentationEditorOnConnect")]
    public string SetCustomInstrumentationEditorOnConnect()
    {
        _setLiveInstrumentationOnConnect = true;
        return "_setLiveInstrumentationOnConnect was enabled";
    }

    [HttpGet]
    [Route("SetAiMonitoringServerConfigOnConnect")]
    public string SetAiMonitoringServerConfigOnConnect(string enabled = null, string streaming = null, string recordContent = null, string collectAi = null, string basicTelemetry = null)
    {
        var agentConfig = new Dictionary<string, object>();
        if (enabled != null) agentConfig["ai_monitoring.enabled"] = bool.Parse(enabled);
        if (streaming != null) agentConfig["ai_monitoring.streaming.enabled"] = bool.Parse(streaming);
        if (recordContent != null) agentConfig["ai_monitoring.record_content.enabled"] = bool.Parse(recordContent);
        if (basicTelemetry != null) agentConfig["ai_monitoring.basic_telemetry.enabled"] = bool.Parse(basicTelemetry);

        _aiMonitoringAgentConfigOnConnect = agentConfig.Count > 0 ? agentConfig : null;
        _collectAiOnConnect = collectAi != null ? bool.Parse(collectAi) : (bool?)null;

        return "AI Monitoring server config set for next connect";
    }

    [HttpGet]
    [Route("HeaderValidation")]
    public string HeaderValidation()
    {
        return JsonConvert.SerializeObject(_headerValidationData);
    }
}