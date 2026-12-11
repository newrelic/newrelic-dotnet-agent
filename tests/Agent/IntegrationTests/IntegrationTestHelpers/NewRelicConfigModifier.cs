// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace NewRelic.Agent.IntegrationTestHelpers;

public class NewRelicConfigModifier
{
    private readonly string _configFilePath;

    public NewRelicConfigModifier(string configFilePath)
    {
        _configFilePath = configFilePath;
    }

    public void SetLicenseKey(string key)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "service" },
            "licenseKey", key);
    }

    public void SetSecurityToken(string token)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration" }, "securityPoliciesToken",
            token);
    }

    public void SetHighSecurityMode(bool value)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "highSecurity" },
            "enabled", value.ToString().ToLower());
    }

    public void AddAttributesInclude(string include)
    {
        CommonUtils.AddXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "attributes" }, "include",
            include);
    }

    public void AddAttributesExclude(string exclude)
    {
        CommonUtils.AddXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "attributes" }, "exclude",
            exclude);
    }

    public void SetAutoStart(bool value)
    {
        CommonUtils.ModifyOrCreateXmlAttributesInNewRelicConfig(_configFilePath, new[] { "configuration", "service" },
            new[] { new KeyValuePair<string, string>("autoStart", value.ToString().ToLower()) });
    }

    public void SetTransactionTracerRecordSql(string value)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "transactionTracer" },
            "recordSql", value);
    }

    public void SetHost(string host)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "service" }, "host",
            host);
    }

    public void SetHostPort(int port)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "service" }, "port",
            port.ToString());
    }

    public void SetRequestTimeout(TimeSpan duration)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "service" }, "requestTimeout",
            duration.TotalMilliseconds.ToString());
    }


    public NewRelicConfigModifier ForceTransactionTraces()
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "transactionTracer" },
            "transactionThreshold", "1");
        return this;
    }

    public NewRelicConfigModifier AddExpectedErrorMessages(string errorClassName, IEnumerable<string> messages)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "errorCollector", "expectedMessages", "errorClass" }, "name", errorClassName);

        foreach (var message in messages)
        {
            CommonUtils.AddXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "errorCollector", "expectedMessages", "errorClass" }, "message", message);
        }
        return this;
    }

    public NewRelicConfigModifier AddExpectedErrorClasses(IEnumerable<string> errorClasses)
    {
        foreach (var className in errorClasses)
        {
            CommonUtils.AddXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "errorCollector", "expectedClasses" }, "errorClass", className);
        }
        return this;
    }

    public NewRelicConfigModifier AddExpectedStatusCodes(string statusCodes)
    {
        CommonUtils.AddXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "errorCollector" }, "expectedStatusCodes", statusCodes);
        return this;
    }

    public NewRelicConfigModifier EnableDistributedTrace()
    {
        SetOrDeleteDistributedTraceEnabled(true);
        return this;
    }

    public NewRelicConfigModifier EnableInfiniteTracing(string traceObserverUrl, string traceObserverPort)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "infiniteTracing", "trace_observer" }, "host", traceObserverUrl);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "infiniteTracing", "trace_observer" }, "port", traceObserverPort);
        return this;
    }

    public void AutoInstrumentBrowserMonitoring(bool shouldAutoInstrument)
    {
        var stringValue = shouldAutoInstrument.ToString().ToLower(); //We don't seem to handle the uppercase parse
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "browserMonitoring" },
            "autoInstrument", stringValue);
    }

    public void BrowserMonitoringEnableAttributes(bool shouldEnableAttributes)
    {
        var stringValue = shouldEnableAttributes.ToString().ToLower(); //We don't seem to handle the uppercase parse
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "browserMonitoring", "attributes" }, "enabled", stringValue);
    }

    public void BrowserMonitoringLoader(string loaderType)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "browserMonitoring" }, "loader", loaderType);
    }

    public void BrowserMonitoringVersion(string version)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "browserMonitoring" }, "version", version);
    }

    public void PutForDataSend()
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "dataTransmission" },
            "putForDataSend", "true");
    }

    public void CompressedContentEncoding(string contentEncoding)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "dataTransmission" },
            "compressedContentEncoding", contentEncoding);
    }

    public void SetReportingDatastoreInstance(bool isEnabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "datastoreTracer", "instanceReporting" }, "enabled", "true");
    }

    public void SetReportingDatabaseName(bool isEnabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "datastoreTracer", "databaseNameReporting" }, "enabled", "true");
    }

    public void ForceSqlTraces()
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "transactionTracer" },
            "explainThreshold", "1");
    }

    public void SetDatastoreTracerQueryParametersEnabled(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "datastoreTracer", "queryParameters" }, "enabled", enabled.ToString().ToLower());
    }

    public void SetTransactionTracerExplainEnabled(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "transactionTracer" },
            "explainEnabled", enabled.ToString().ToLower());
    }

    public void SetTransactionTracerSqlMetadataCommentsEnabled(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "transactionTracer" },
            "sqlMetadataCommentsEnabled", enabled.ToString().ToLower());
    }

    public NewRelicConfigModifier SetLogLevel(string level)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "log" }, "level",
            level);
        return this;
    }

    public void LogToConsole()
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "log" }, "console",
            "true");
    }

    public void SetLogDirectory(string directoryName)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "log" }, "directory",
            directoryName);
    }

    public void SetLogFileName(string fileName)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "log" }, "fileName",
            fileName);
    }


    public NewRelicConfigModifier EnableCat()
    {
        return SetCATEnabled(true);
    }

    public NewRelicConfigModifier SetCATEnabled(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration" }, "crossApplicationTracingEnabled", enabled.ToString().ToLower());
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "crossApplicationTracer" }, "enabled", enabled.ToString().ToLower());

        if (enabled)
        {
            SetOrDeleteDistributedTraceEnabled(null);
        }

        return this;
    }

    public void EnableSpanEvents(bool? value)
    {
        SetOrDeleteDistributedTraceEnabled(value);
        SetOrDeleteSpanEventsEnabled(value);
    }

    /// <summary>
    /// Sets or deletes the distributed trace enabled setting in the newrelic.config.
    /// </summary>
    /// <param name="enabled">If null, the setting will be deleted; otherwise, the setting will be set to the value of this parameter.</param>
    public NewRelicConfigModifier SetOrDeleteDistributedTraceEnabled(bool? enabled)
    {
        const string config = "configuration";
        const string distributedTracing = "distributedTracing";
        if (null == enabled)
        {
            CommonUtils.DeleteXmlNodeFromNewRelicConfig(_configFilePath, new[] { config }, distributedTracing);
        }
        else
        {
            CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { config, distributedTracing },
                "enabled", enabled.Value ? "true" : "false");
        }

        return this;
    }

    /// <summary>
    /// Sets the root sampler in the newrelic.config, e.g. "alwaysOn", "alwaysOff", "adaptive".
    /// </summary>
    public NewRelicConfigModifier SetRootSampler(string samplerType)
    {
        // The sampler elements are empty complex types, so the element must have no text child.
        CommonUtils.AddEmptyXmlNodeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "distributedTracing", "sampler", "root" }, samplerType);

        return this;
    }

    /// <summary>
    /// Sets or deletes the excludeNewrelicHeader setting in the newrelic.config.
    /// </summary>
    /// <param name="exclude">If null, the setting will be deleted; otherwise, the setting will be set to the value of this parameter.</param>
    public void SetOrDeleteDistributedTraceExcludeNewRelicHeader(bool? exclude)
    {
        const string config = "configuration";
        const string distributedTracing = "distributedTracing";
        if (null == exclude)
        {
            CommonUtils.DeleteXmlNodeFromNewRelicConfig(_configFilePath, new[] { config }, distributedTracing);
        }
        else
        {
            CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { config, distributedTracing },
                "excludeNewrelicHeader", exclude.Value ? "true" : "false");
        }
    }

    public NewRelicConfigModifier SetAllowAllHeaders(bool? enabled)
    {
        const string config = "configuration";
        const string allowAllHeaders = "allowAllHeaders";
        if (null == enabled)
        {
            CommonUtils.DeleteXmlNodeFromNewRelicConfig(_configFilePath, new[] { config }, allowAllHeaders);
        }
        else
        {
            CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { config, allowAllHeaders },
                "enabled", enabled.Value ? "true" : "false");
        }

        return this;
    }

    public NewRelicConfigModifier SetOrDeleteSpanEventsEnabled(bool? enabled)
    {
        const string config = "configuration";
        const string spanEvents = "spanEvents";
        if (null == enabled)
        {
            CommonUtils.DeleteXmlNodeFromNewRelicConfig(_configFilePath, new[] { config }, spanEvents);
        }
        else
        {
            CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { config, spanEvents },
                "enabled", enabled.Value ? "true" : "false");
        }
        return this;
    }

    /// <summary>
    /// Sets the root span sampler to alwaysOn, so every transaction is sampled.
    ///
    /// Span events are only produced for sampled transactions, and the default adaptive sampler
    /// takes roughly ten per minute. A test that asserts on spans from more transactions than that,
    /// or from one queued behind many others, needs this rather than an ordering that happens to be
    /// favorable. Requires distributedTracing to be enabled, which it is in the shipped
    /// newrelic.config.
    /// </summary>
    public NewRelicConfigModifier SetRootSamplerAlwaysOn()
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath,
            new[] { "configuration", "distributedTracing", "sampler", "root" }, "alwaysOn", string.Empty);

        return this;
    }

    public void SetCustomHostName(string customHostName)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "processHost" },
            "displayName", customHostName);
    }

    public NewRelicConfigModifier DisableApplicationLogging()
    {
        return EnableApplicationLogging(false);
    }

    public NewRelicConfigModifier EnableApplicationLogging(bool enable = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging" }, "enabled", enable.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier DisableLogMetrics()
    {
        return EnableLogMetrics(false);
    }

    public NewRelicConfigModifier EnableLogMetrics(bool enable = true)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging" }, "metrics", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "metrics" }, "enabled", enable.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier DisableLogForwarding()
    {
        return EnableLogForwarding(false);
    }

    public NewRelicConfigModifier EnableLogForwarding(bool enable = true)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging" }, "forwarding", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "forwarding" }, "enabled", enable.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier DisableLogDecoration()
    {
        return EnableLogDecoration(false);
    }

    public NewRelicConfigModifier EnableLogDecoration(bool enable = true)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging" }, "localDecorating", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "localDecorating" }, "enabled", enable.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier SetLogForwardingMaxSamplesStored(int samples)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging" }, "forwarding", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "forwarding" }, "maxSamplesStored", samples.ToString());
        return this;
    }

    public NewRelicConfigModifier SetLogForwardingLogLevelDenyList(string logLevelDenyList)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging" }, "forwarding", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "forwarding" }, "logLevelDenyList", logLevelDenyList);
        return this;
    }

    public NewRelicConfigModifier SetCodeLevelMetricsEnabled(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration" }, "codeLevelMetrics", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "codeLevelMetrics" }, "enabled", enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier EnableContextData(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "forwarding" }, "contextData", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "forwarding", "contextData" }, "enabled", enabled.ToString().ToLower());

        return this;
    }

    public NewRelicConfigModifier EnableContextDataPrefix(bool enable = true)
    {
        // Attribute only: setting the forwarding node's value would erase its child elements (contextData).
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "forwarding" }, "prefixContextAttrs", enable.ToString().ToLower());

        return this;
    }

    public NewRelicConfigModifier SetSendDataOnExit(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "service" }, "sendDataOnExit", enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier EnableAgentTiming(bool enable = true)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration" }, "diagnostics", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "diagnostics" }, "captureAgentTiming", enable.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier ConfigureFasterMetricsHarvestCycle(int seconds)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OverrideMetricsHarvestCycle", seconds.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier ConfigureFasterTransactionTracesHarvestCycle(int seconds)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OverrideTransactionTracesHarvestCycle", seconds.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier ConfigureFasterSpanEventsHarvestCycle(int seconds)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OverrideSpanEventsHarvestCycle", seconds.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier ConfigureFasterErrorTracesHarvestCycle(int seconds)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OverrideErrorTracesHarvestCycle", seconds.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier ConfigureFasterSqlTracesHarvestCycle(int seconds)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OverrideSqlTracesHarvestCycle", seconds.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier ConfigureFasterUpdateLoadedModulesCycle(int seconds)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OverrideUpdateLoadedModulesCycle", seconds.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier ConfigureFasterOpenTelemetryOtlpExportInterval(int seconds)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OpenTelemetryOtlpExportIntervalSeconds", seconds.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier EnableAspNetCore6PlusBrowserInjection(bool enableBrowserInjection)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "EnableAspNetCore6PlusBrowserInjection", enableBrowserInjection.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier DisableEventListenerSamplers()
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "NewRelic.EventListenerSamplersEnabled", "false", "urn:newrelic-config");
        return this;
    }

    public void EnableAuditLog(bool enableAuditLog)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "log" }, "auditLog",
            enableAuditLog.ToString().ToLower());
    }

    public NewRelicConfigModifier AddIgnoredInstrumentationAssembly(string assemblyName)
    {
        return AddIgnoredInstrumentationAssemblyAndClass(assemblyName, null);
    }

    public NewRelicConfigModifier AddIgnoredInstrumentationAssemblyAndClass(string assemblyName, string className)
    {
        CommonUtils.AddIgnoredInstrumentation(_configFilePath, assemblyName, className);
        return this;
    }

    public NewRelicConfigModifier RemoveIgnoredInstrumentationAssembly(string assemblyName)
    {
        return RemoveIgnoredInstrumentationAssemblyAndClass(assemblyName, null);
    }

    public NewRelicConfigModifier RemoveIgnoredInstrumentationAssemblyAndClass(string assemblyName, string className)
    {
        CommonUtils.RemoveIgnoredInstrumentation(_configFilePath, assemblyName, className);
        return this;
    }

    public NewRelicConfigModifier EnableAiMonitoring(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "aiMonitoring" }, "enabled", enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier EnableAiMonitoringStreaming(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(
            _configFilePath,
            new[] { "configuration", "aiMonitoring", "streaming" },
            "enabled",
            enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier EnableAiMonitoringRecordContent(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(
            _configFilePath,
            new[] { "configuration", "aiMonitoring", "recordContent" },
            "enabled",
            enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier EnableAiMonitoringBasicTelemetry(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(
            _configFilePath,
            new[] { "configuration", "aiMonitoring", "basicTelemetry" },
            "enabled",
            enabled.ToString().ToLower());
        return this;
    }

    public void SetCompleteTransactionsOnThread(bool enable)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "service" },
            "completeTransactionsOnThread", enable ? "true" : "false");
    }

    public void SetSyncStartup(bool enable)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "service" },
            "syncStartup", enable ? "true" : "false");
    }

    public void SetDebugStartupDelaySeconds(int delaySeconds)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", },
            "debugStartupDelaySeconds", delaySeconds.ToString());
    }

    public NewRelicConfigModifier SetDisableFileSystemWatcher(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "service" }, "disableFileSystemWatcher", enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier EnableApplicationLoggingForwardLabels(bool enabled = true)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "forwarding", "labels" }, "enabled", enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier SetApplicationLoggingForwardLabelsExcludes(string excludes)
    {
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "applicationLogging", "forwarding", "labels" }, "exclude", excludes);
        return this;
    }

    public NewRelicConfigModifier SetLabels(string labels)
    {
        CommonUtils.AddXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration" }, "labels", labels);
        return this;
    }

    public NewRelicConfigModifier SetLabels(Dictionary<string, string> labels)
    {
        var labelsString = string.Join(";", labels.Select(x => x.Key + ":" + x.Value).ToArray());
        CommonUtils.AddXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration" }, "labels", labelsString);
        return this;
    }

    public NewRelicConfigModifier EnableGCSamplerV2(bool enabled)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "GCSamplerV2Enabled", enabled.ToString(), "urn:newrelic-config");
        return this;
    }
    public NewRelicConfigModifier EnableAwsLambdaAPMMode(bool awsLambdaApmModeEnabled)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "AwsLambdaApmModeEnabled", awsLambdaApmModeEnabled.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier EnableOpenTelemetry(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration" }, "openTelemetry", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry" }, "enabled", enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier EnableOpenTelemetryTracing(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry" }, "traces", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry", "traces" }, "enabled", enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier EnableOpenTelemetryMetrics(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry" }, "metrics", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry", "metrics" }, "enabled", enabled.ToString().ToLower());
        return this;
    }

    public NewRelicConfigModifier SetIbmMqQueueManagerMetricsEnabled(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlAttributesInNewRelicConfig(_configFilePath, new[] { "configuration", "ibmmq" },
            new[] { new KeyValuePair<string, string>("queueManagerMetricsEnabled", enabled.ToString().ToLower()) });
        return this;
    }

    public NewRelicConfigModifier SetIbmMqInsertDistributedTraceHeaders(bool enabled)
    {
        CommonUtils.ModifyOrCreateXmlAttributesInNewRelicConfig(_configFilePath, new[] { "configuration", "ibmmq" },
            new[] { new KeyValuePair<string, string>("insertDistributedTraceHeaders", enabled.ToString().ToLower()) });
        return this;
    }

    public NewRelicConfigModifier IncludeActivitySource(string activitySourceNames)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry" }, "traces", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry", "traces" }, "include", activitySourceNames);
        return this;
    }

    public NewRelicConfigModifier ExcludeActivitySource(string activitySourceNames)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry" }, "traces", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry", "traces" }, "exclude", activitySourceNames);
        return this;
    }

    public NewRelicConfigModifier IncludeOpenTelemetryMeters(string meterNames)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry" }, "metrics", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry", "metrics" }, "include", meterNames);
        return this;
    }

    public NewRelicConfigModifier ExcludeOpenTelemetryMeters(string meterNames)
    {
        CommonUtils.ModifyOrCreateXmlNodeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry" }, "metrics", string.Empty);
        CommonUtils.ModifyOrCreateXmlAttributeInNewRelicConfig(_configFilePath, new[] { "configuration", "openTelemetry", "metrics" }, "exclude", meterNames);
        return this;
    }

    public NewRelicConfigModifier EnableHybridHttpContextStorage(bool enabled)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "HybridHttpContextStorageEnabled", enabled.ToString(), "urn:newrelic-config");
        return this;
    }

    public void AddBomToConfig()
    {
        var encodingWithBom = Encoding.UTF8;
        var bomBytes = encodingWithBom.GetPreamble();
        var content = File.ReadAllText(_configFilePath);
        var contentBytes = encodingWithBom.GetBytes(content);

        using var fs = new FileStream(_configFilePath, FileMode.Create);
        // Write the BOM bytes first
        fs.Write(bomBytes, 0, bomBytes.Length);

        // Then write the actual content bytes
        fs.Write(contentBytes, 0, contentBytes.Length);
    }

    public NewRelicConfigModifier EnableEventListenerSamplers(bool enabled)    
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "NewRelic.EventListenerSamplersEnabled", enabled.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier SetOpenTelemetryMetricsExportInterval(int intervalMs)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OpenTelemetryMetricsExportInterval", intervalMs.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier SetOpenTelemetryMetricsExportTimeout(int timeoutMs)
    {
        CommonUtils.SetConfigAppSetting(_configFilePath, "OpenTelemetryMetricsExportTimeout", timeoutMs.ToString(), "urn:newrelic-config");
        return this;
    }

    public NewRelicConfigModifier DeleteApplicationName()
    {
        CommonUtils.DeleteXmlNodeFromNewRelicConfig(_configFilePath, new[] { "configuration", "application" }, "name");
        return this;
    }

    public NewRelicConfigModifier AddApplicationPoolMapping(string poolName, string appName)
    {
        const string newRelicConfigNamespace = "urn:newrelic-config";

        var document = new XmlDocument();
        document.Load(_configFilePath);

        var configurationNode = document.DocumentElement;

        var applicationPoolsNode = document.CreateElement("applicationPools", newRelicConfigNamespace);
        var applicationPoolNode = document.CreateElement("applicationPool", newRelicConfigNamespace);
        applicationPoolNode.SetAttribute("name", poolName);
        applicationPoolNode.SetAttribute("instrument", "true");
        applicationPoolNode.SetAttribute("appName", appName);
        applicationPoolsNode.AppendChild(applicationPoolNode);

        var namespaceManager = new XmlNamespaceManager(document.NameTable);
        namespaceManager.AddNamespace("nr", newRelicConfigNamespace);
        var threadProfilingNode = configurationNode.SelectSingleNode("nr:threadProfiling", namespaceManager);

        // applicationPools must precede threadProfiling per the config XSD sequence
        if (threadProfilingNode != null)
        {
            configurationNode.InsertBefore(applicationPoolsNode, threadProfilingNode);
        }
        else
        {
            configurationNode.AppendChild(applicationPoolsNode);
        }

        document.Save(_configFilePath);
        return this;
    }
}
