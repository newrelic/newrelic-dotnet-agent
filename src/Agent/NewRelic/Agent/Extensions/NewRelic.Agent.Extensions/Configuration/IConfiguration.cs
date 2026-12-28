// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace NewRelic.Agent.Configuration;

public interface IConfiguration
{
    IReadOnlyDictionary<string, string> GetAppSettings();
    object AgentRunId { get; }
    bool AgentEnabled { get; }
    string AgentEnabledAt { get; }

    bool ServerlessModeEnabled { get; }
    string ServerlessFunctionName { get; }
    string ServerlessFunctionVersion { get; }

    string AgentLicenseKey { get; }
    IEnumerable<string> ApplicationNames { get; }
    bool TryGetApplicationNames(out IEnumerable<string> names);

    string ApplicationNamesSource { get; }
    bool AutoStartAgent { get; }
    string BrowserMonitoringApplicationId { get; }
    bool BrowserMonitoringAutoInstrument { get; }
    string BrowserMonitoringBeaconAddress { get; }
    string BrowserMonitoringErrorBeaconAddress { get; }
    string BrowserMonitoringJavaScriptAgent { get; }
    string BrowserMonitoringJavaScriptAgentFile { get; }
    string BrowserMonitoringJavaScriptAgentLoaderType { get; }
    string BrowserMonitoringKey { get; }
    string BrowserMonitoringVersion { get; }
    bool BrowserMonitoringUseSsl { get; }
    string SecurityPoliciesToken { get; }
    bool SecurityPoliciesTokenExists { get; }
    bool AllowAllRequestHeaders { get; }
    bool CaptureAttributes { get; }
    bool CanUseAttributesIncludes { get; }
    string CanUseAttributesIncludesSource { get; }
    IEnumerable<string> CaptureAttributesIncludes { get; }
    IEnumerable<string> CaptureAttributesExcludes { get; }
    IEnumerable<string> CaptureAttributesDefaultExcludes { get; }
    bool TransactionEventsAttributesEnabled { get; }
    HashSet<string> TransactionEventsAttributesInclude { get; }
    HashSet<string> TransactionEventsAttributesExclude { get; }
    bool CaptureTransactionTraceAttributes { get; }
    IEnumerable<string> CaptureTransactionTraceAttributesIncludes { get; }
    IEnumerable<string> CaptureTransactionTraceAttributesExcludes { get; }
    bool CaptureErrorCollectorAttributes { get; }
    IEnumerable<string> CaptureErrorCollectorAttributesIncludes { get; }
    IEnumerable<string> CaptureErrorCollectorAttributesExcludes { get; }
    bool CaptureBrowserMonitoringAttributes { get; }
    IEnumerable<string> CaptureBrowserMonitoringAttributesIncludes { get; }
    IEnumerable<string> CaptureBrowserMonitoringAttributesExcludes { get; }
    bool CaptureCustomParameters { get; }
    string CaptureCustomParametersSource { get; }
    string CollectorHost { get; }
    int CollectorPort { get; }
    bool CollectorSendDataOnExit { get; }
    float CollectorSendDataOnExitThreshold { get; }
    bool CollectorSendEnvironmentInfo { get; }
    bool CollectorSyncStartup { get; }
    uint CollectorTimeout { get; }
    int CollectorMaxPayloadSizeInBytes { get; }
    bool CompleteTransactionsOnThread { get; }
    string CompressedContentEncoding { get; }
    long ConfigurationVersion { get; }
    string CrossApplicationTracingCrossProcessId { get; }
    bool CrossApplicationTracingEnabled { get; }
    bool DistributedTracingEnabled { get; }
    bool SpanEventsEnabled { get; }
    TimeSpan SpanEventsHarvestCycle { get; }
    bool SpanEventsAttributesEnabled { get; }
    HashSet<string> SpanEventsAttributesInclude { get; }
    HashSet<string> SpanEventsAttributesExclude { get; }
    int InfiniteTracingTraceCountConsumers { get; }
    string InfiniteTracingTraceObserverHost { get; }
    string InfiniteTracingTraceObserverPort { get; }
    string InfiniteTracingTraceObserverSsl { get; }
    float? InfiniteTracingTraceObserverTestFlaky { get; }
    int? InfiniteTracingTraceObserverTestFlakyCode { get; }
    int? InfiniteTracingTraceObserverTestDelayMs { get; }
    int InfiniteTracingQueueSizeSpans { get; }
    int InfiniteTracingPartitionCountSpans { get; }
    int InfiniteTracingBatchSizeSpans { get; }
    int InfiniteTracingTraceTimeoutMsConnect { get; }
    int InfiniteTracingTraceTimeoutMsSendData { get; }
    int InfiniteTracingExitTimeoutMs { get; }
    bool InfiniteTracingCompression { get; }
    string PrimaryApplicationId { get; }
    string TrustedAccountKey { get; }
    string AccountId { get; }
    bool DatabaseNameReportingEnabled { get; }
    bool DatastoreTracerQueryParametersEnabled { get; }
    bool ErrorCollectorEnabled { get; }
    bool ErrorCollectorCaptureEvents { get; }
    int ErrorCollectorMaxEventSamplesStored { get; }
    TimeSpan ErrorEventsHarvestCycle { get; }
    uint ErrorsMaximumPerPeriod { get; }
    IEnumerable<MatchRule> ExpectedStatusCodes { get; }
    IEnumerable<string> ExpectedErrorClassesForAgentSettings { get; }
    IDictionary<string, IEnumerable<string>> ExpectedErrorMessagesForAgentSettings { get; }
    IEnumerable<string> ExpectedErrorStatusCodesForAgentSettings { get; }
    IDictionary<string, IEnumerable<string>> ExpectedErrorsConfiguration { get; }
    IDictionary<string, IEnumerable<string>> IgnoreErrorsConfiguration { get; }
    IEnumerable<string> IgnoreErrorClassesForAgentSettings { get; }
    IDictionary<string, IEnumerable<string>> IgnoreErrorMessagesForAgentSettings { get; }
    Func<IReadOnlyDictionary<string, object>, string> ErrorGroupCallback { get; }
    Dictionary<string, string> RequestHeadersMap { get; }
    string EncodingKey { get; }
    string EntityGuid { get; }
    IReadOnlyDictionary<string, string> OtlpResourceAttributes { get; }
    bool HighSecurityModeEnabled { get; }
    bool CustomInstrumentationEditorEnabled { get; }
    string CustomInstrumentationEditorEnabledSource { get; }
    bool StripExceptionMessages { get; }
    string StripExceptionMessagesSource { get; }
    bool InstanceReportingEnabled { get; }
    bool InstrumentationLoggingEnabled { get; }
    string Labels { get; }
    IEnumerable<RegexRule> MetricNameRegexRules { get; }
    string NewRelicConfigFilePath { get; }
    string AppSettingsConfigFilePath { get; }
    string ProxyHost { get; }
    string ProxyUriPath { get; }
    int ProxyPort { get; }
    string ProxyUsername { get; }
    string ProxyPassword { get; }
    string ProxyDomain { get; }
    bool PutForDataSend { get; }
    bool SlowSqlEnabled { get; }
    TimeSpan SqlExplainPlanThreshold { get; }
    bool SqlExplainPlansEnabled { get; }
    int SqlExplainPlansMax { get; }
    uint SqlStatementsPerTransaction { get; }
    int SqlTracesPerPeriod { get; }
    int StackTraceMaximumFrames { get; }
    IEnumerable<string> HttpStatusCodesToIgnore { get; }
    IEnumerable<string> ThreadProfilingIgnoreMethods { get; }
    bool CustomEventsEnabled { get; }
    string CustomEventsEnabledSource { get; }
    bool CustomEventsAttributesEnabled { get; }
    HashSet<string> CustomEventsAttributesInclude { get; }
    HashSet<string> CustomEventsAttributesExclude { get; }
    int CustomEventsMaximumSamplesStored { get; }
    TimeSpan CustomEventsHarvestCycle { get; }
    bool DisableSamplers { get; }
    bool ThreadProfilingEnabled { get; }
    bool TransactionEventsEnabled { get; }
    int TransactionEventsMaximumSamplesStored { get; }
    TimeSpan TransactionEventsHarvestCycle { get; }
    bool TransactionEventsTransactionsEnabled { get; }
    IEnumerable<RegexRule> TransactionNameRegexRules { get; }
    IDictionary<string, IEnumerable<string>> TransactionNameWhitelistRules { get; }
    TimeSpan TransactionTraceApdexF { get; }
    TimeSpan TransactionTraceApdexT { get; }
    TimeSpan TransactionTraceThreshold { get; }
    bool TransactionTracerEnabled { get; }
    int TransactionTracerMaxSegments { get; }
    string TransactionTracerRecordSql { get; }
    string TransactionTracerRecordSqlSource { get; }
    int TransactionTracerMaxStackTraces { get; }
    bool TransactionTracerSqlMetadataCommentsEnabled { get; }
    IEnumerable<long> TrustedAccountIds { get; }
    bool ServerSideConfigurationEnabled { get; }
    bool IgnoreServerSideConfiguration { get; }
    IEnumerable<RegexRule> UrlRegexRules { get; }
    IEnumerable<Regex> RequestPathExclusionList { get; }
    IDictionary<string, double> WebTransactionsApdex { get; }
    int WrapperExceptionLimit { get; }
    bool UtilizationDetectAws { get; }
    bool UtilizationDetectAzure { get; }
    bool UtilizationDetectGcp { get; }
    bool UtilizationDetectPcf { get; }
    bool UtilizationDetectDocker { get; }
    bool UtilizationDetectKubernetes { get; }
    int? UtilizationLogicalProcessors { get; }
    int? UtilizationTotalRamMib { get; }
    string UtilizationBillingHost { get; }
    string UtilizationHostName { get; }
    string UtilizationFullHostName { get; }
    bool DiagnosticsCaptureAgentTiming { get; }
    int DiagnosticsCaptureAgentTimingFrequency { get; }
    bool UseResourceBasedNamingForWCFEnabled { get; }
    bool EventListenerSamplersEnabled { get; set; }
    bool KafkaInternalMetricsEnabled { get; }
    bool KafkaClusterMetricsEnabled { get; }
    bool IbmMqQueueManagerMetricsEnabled { get; }
    bool IbmMqInsertDistributedTraceHeaders { get; }
    int? KafkaMetricsInterval { get; }
    int? SamplingTarget { get; }
    int SpanEventsMaxSamplesStored { get; }
    int? SamplingTargetPeriodInSeconds { get; }
    bool PayloadSuccessMetricsEnabled { get; }
    string ProcessHostDisplayName { get; }
    int DatabaseStatementCacheCapacity { get; }
    bool ForceSynchronousTimingCalculationHttpClient { get; }

    bool UseHeaderBasedRequestQueueTimeForClassicAspNet { get; }

    bool EnableAspNetCore6PlusBrowserInjection { get; }

    bool InstrumentAspNetCore6PlusWebsockets { get; }
    bool ExcludeNewrelicHeader { get; }

    SamplerType RootSamplerType { get; }
    SamplerType RemoteParentSampledSamplerType { get; }
    SamplerType RemoteParentNotSampledSamplerType { get; }

    float? RootTraceIdRatioSamplerRatio { get; }
    float? RemoteParentSampledTraceIdRatioSamplerRatio { get; }
    float? RemoteParentNotSampledTraceIdRatioSamplerRatio { get; }

    bool ApplicationLoggingEnabled { get; }
    bool LogMetricsCollectorEnabled { get; }
    bool LogEventCollectorEnabled { get; }
    int LogEventsMaxSamplesStored { get; }
    TimeSpan LogEventsHarvestCycle { get; }
    bool LogDecoratorEnabled { get; }
    HashSet<string> LogLevelDenyList { get; }
    bool ContextDataEnabled { get; }
    bool ContextDataPrefixEnabled { get; }
    bool LabelsEnabled { get; }
    IEnumerable<string> ContextDataInclude { get; }
    IEnumerable<string> ContextDataExclude { get; }
    IEnumerable<string> LabelsExclude { get; }
    bool AppDomainCachingDisabled { get; }
    bool ForceNewTransactionOnNewThread { get; }
    bool CodeLevelMetricsEnabled { get; }
    TimeSpan MetricsHarvestCycle { get; }
    TimeSpan TransactionTracesHarvestCycle { get; }
    TimeSpan ErrorTracesHarvestCycle { get; }
    TimeSpan DefaultHarvestCycle { get; }
    TimeSpan SqlTracesHarvestCycle { get; }
    TimeSpan UpdateLoadedModulesCycle { get; }
    TimeSpan StackExchangeRedisCleanupCycle { get; }
    bool LoggingEnabled { get; }
    string LoggingLevel { get; }
    IEnumerable<IDictionary<string, string>> IgnoredInstrumentation { get; }
    bool DisableFileSystemWatcher { get; }
    bool AiMonitoringEnabled { get; }
    bool AiMonitoringStreamingEnabled { get; }
    bool AiMonitoringRecordContentEnabled { get; }
    bool AiMonitoringBasicTelemetryEnabled { get; }
    public Func<string, string, int> LlmTokenCountingCallback { get; }
    bool AzureFunctionModeDetected { get; }
    bool AzureFunctionModeEnabled { get; }

    // Azure function helpers
    string AzureFunctionResourceId {get;}
    string AzureFunctionResourceGroupName { get; }
    string AzureFunctionRegion { get; }
    string AzureFunctionSubscriptionId { get; }
    string AzureFunctionAppName { get; }
    string AzureFunctionResourceIdWithFunctionName(string functionName);

    bool UtilizationDetectAzureFunction { get; }

    bool UtilizationDetectAzureAppService { get; }

    string AwsAccountId { get; }
    bool GCSamplerV2Enabled { get; }

    bool AgentControlEnabled { get; }
    string HealthDeliveryLocation { get; }
    int HealthFrequency { get; }

    bool AwsLambdaApmModeEnabled { get; }

    int MaxCustomInstrumentationSupportabilityMetrics { get; }

    #region OpenTelemetry Configuration Properties
    bool OpenTelemetryEnabled { get; }

    bool OpenTelemetryTracingEnabled { get; }

    List<string> OpenTelemetryTracingDefaultExcludedActivitySources { get; }
    List<string> OpenTelemetryTracingIncludedActivitySources { get; }
    List<string> OpenTelemetryTracingExcludedActivitySources { get; }

    bool OpenTelemetryMetricsEnabled { get; }
    IEnumerable<string> OpenTelemetryMetricsIncludeFilters { get; }
    IEnumerable<string> OpenTelemetryMetricsExcludeFilters { get; }
    /// <summary>
    /// Gets the OpenTelemetry metrics export interval in milliseconds (validated, see agent spec).
    /// </summary>
    int OpenTelemetryMetricsExportIntervalMs { get; }

    /// <summary>
    /// Gets the OpenTelemetry metrics export timeout in milliseconds (validated, see agent spec).
    /// </summary>
    int OpenTelemetryMetricsExportTimeoutMs { get; }

    #endregion

    bool HybridHttpContextStorageEnabled { get; }

    /// <summary>
    /// Gets whether continuous profiling is enabled. Defaults to false.
    /// </summary>
    bool ContinuousProfilingEnabled { get; }

    /// <summary>
    /// Gets the continuous profiling sampling interval in milliseconds, clamped to [1000, 60000]. Defaults to 10000.
    /// </summary>
    int ContinuousProfilingSamplingIntervalMs { get; }

    /// <summary>
    /// Gets whether continuous profiling includes New Relic agent code (samples whose stack is the agent's own
    /// threads/frames). Defaults to false, so detected agent-internal samples are dropped from the profile.
    /// Note: frame-text matching cannot catch every agent-owned sample -- agent threads parked in runtime/BCL
    /// code with no agent-core frame on the walked stack are not detected (measured ~25-31% recall; a
    /// thread-identity-based filter is the tracked follow-up). Enabled via the undocumented appSettings key
    /// "NewRelic.ContinuousProfilingIncludeAgentCode" (deliberately NOT in the XSD). Temporary stand-in until
    /// the CP UI ships a self-frames filter (like the thread profiler's).
    /// </summary>
    bool ContinuousProfilingIncludeAgentCode { get; }

    /// <summary>
    /// Undocumented, appSettings/env only (deliberately NOT in the XSD): when true, the CP "Invoked" Finest line
    /// and the audit log carry the OTLP diagnostic JSON as gzip+base64; when false (default) they carry a
    /// placeholder -- the payload is large and drowns the log. appSetting "NewRelic.ContinuousProfilingLogPayload",
    /// env NEW_RELIC_PROFILING_LOG_PAYLOAD.
    /// </summary>
    bool ContinuousProfilingLogPayload { get; }

    /// <summary>
    /// Undocumented, appSettings/env only: cap (in chars) on the encoded gzip+base64 CP payload written to a log;
    /// over the cap a "payload too large" placeholder is written instead. Default 65536, floor 1024. appSetting
    /// "NewRelic.ContinuousProfilingLogPayloadMaxChars", env NEW_RELIC_PROFILING_LOG_PAYLOAD_MAX_CHARS.
    /// </summary>
    int ContinuousProfilingLogPayloadMaxChars { get; }

    /// <summary>
    /// Gets the delay, in milliseconds, before continuous profiling auto-starts locally once enabled.
    /// Defaults to 0 (start immediately). No server-side config surface -- local/env only.
    /// </summary>
    int ContinuousProfilingDelayMs { get; }

    /// <summary>
    /// Gets the duration, in milliseconds, that a locally-started continuous profiling session runs before
    /// automatically stopping. Defaults to 0, meaning the session runs until explicitly stopped. No
    /// server-side config surface -- local/env only.
    /// </summary>
    int ContinuousProfilingDurationMs { get; }

    /// <summary>
    /// Gets the profile type tokens ("all", "cpu", "heap") requested for a locally-started continuous
    /// profiling session. Defaults to ["all"]. No server-side config surface -- local/env only.
    /// </summary>
    IReadOnlyList<string> ContinuousProfilingInclude { get; }
}
