// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using NewRelic.Agent.Api;
using NewRelic.Agent.Api.Experimental;
using NewRelic.Agent.Configuration;
using NewRelic.Agent.Core.Api;
using NewRelic.Agent.Core.Attributes;
using NewRelic.Agent.Core.CallStack;
using NewRelic.Agent.Core.ContinuousProfiling;
using NewRelic.Agent.Core.DistributedTracing;
using NewRelic.Agent.Core.DistributedTracing.Samplers;
using NewRelic.Agent.Core.Errors;
using NewRelic.Agent.Core.Events;
using NewRelic.Agent.Core.Metrics;
using NewRelic.Agent.Core.OpenTelemetryBridge.Tracing;
using NewRelic.Agent.Core.Segments;
using NewRelic.Agent.Core.Time;
using NewRelic.Agent.Core.Transformers.TransactionTransformer;
using NewRelic.Agent.Core.Utilities;
using NewRelic.Agent.Core.WireModels;
using NewRelic.Agent.Core.Wrapper.AgentWrapperApi.Builders;
using NewRelic.Agent.Core.Wrapper.AgentWrapperApi.Data;
using NewRelic.Agent.Extensions.Api.Experimental;
using NewRelic.Agent.Extensions.Collections;
using NewRelic.Agent.Extensions.Logging;
using NewRelic.Agent.Extensions.Parsing;
using NewRelic.Agent.Extensions.Providers.Wrapper;
using NewRelic.Agent.Extensions.SystemExtensions.Collections.Generic;

namespace NewRelic.Agent.Core.Transactions;

public class Transaction : IInternalTransaction, ITransactionSegmentState, IHybridAgentTransaction
{
    // Hard cap on how many over-limit segments' span ids a single transaction will remember for
    // continuous-profiling retirement. Only pathological transactions reach that path at all, so the cap
    // exists purely to stop a runaway transaction from turning the capture buffer into a memory leak.
    private const int MaxDroppedSegmentSpanIds = 10000;

    private static readonly int MaxSegmentLength = 255;

    private static readonly HashSet<string> HeadersNeedQueryParametersRemoval = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Referer", "Location", "Refresh" };

    private Agent _agent;
    private Agent Agent => _agent ?? (_agent = Agent.Instance);

    public bool IsValid => true;

    public ISegment CurrentSegment
    {
        get
        {
            var currentSegmentIndex = CallStackManager.TryPeek();
            if (!currentSegmentIndex.HasValue)
            {
                return Segment.NoOpSegment;
            }

            int idx = currentSegmentIndex.Value;
            if (idx >= Segments.Count)
            {
                Log.Warn($"Transaction {Guid} is out of sync with the current segment [looking for {idx} out of {Segments.Count}]");
                return Segment.NoOpSegment;
            }
            if (Segments[idx] != null)
            {
                return Segments[idx];
            }

            return Segment.NoOpSegment;
        }
    }

    public bool HasHttpResponseStatusCode => TransactionMetadata.HttpResponseStatusCode.HasValue;

    public ITracingState TracingState { get; private set; }

    public string TraceId
    {
        get
        {
            if (TracingState != null && TracingState.TraceId != null)
            {
                return TracingState.TraceId;
            }
            else if (Segments.Count > 1)
            {
                // Only try to grab the trace id from the first segment if we have more than one segment
                // otherwise we might be trying to grab the trace id for the first segment and we might be
                // in the middle of creating the activity for that segment. The first segment will need a new
                // trace id anyways.
                var firstSegment = Segments[0];
                var activityTraceId = firstSegment?.TryGetActivityTraceId();
                if (activityTraceId != null)
                {
                    return activityTraceId;
                }
            }
            return _traceId;
        }

        internal set => _traceId = value;
    }

    public float Priority
    {
        get => (TracingState != null && TracingState.Priority.HasValue) ? (float)TracingState.Priority : _priority;

        internal set => _priority = value;
    }

    public bool? Sampled
    {
        get => (TracingState != null && TracingState.Sampled.HasValue) ? (bool)TracingState.Sampled : _sampled;

        internal set => _sampled = value;
    }

    public void SetSampled()
    {
        lock (_sync)
        {
            if (!Sampled.HasValue)
            {
                var result = _samplerService.GetSampler(SamplerLevel.Root).ShouldSample(new SamplingParameters(TraceId, _priority));

                _sampled = result.Sampled;
                _priority = result.Priority;
            }
        }
    }

    public void End(bool captureResponseTime = true)
    {
        if (IsFinished)
        {
            LogFinest("Transaction has already been ended.");
            return;
        }

        RollupTransactionNameByStatusCodeIfNeeded();

        if (captureResponseTime)
        {
            //This only does something once so it's safe to perform each time EndTransaction is called
            var previouslyCapturedResponseTime = !TryCaptureResponseTime();
            if (previouslyCapturedResponseTime)
            {
                LogFinest("Transaction has already captured the response time.");
            }
            else
            {
                LogFinest("Response time captured.");
            }

            // Once the response time is captured, the only work remaining for the transaction can be
            // async work that is holding onto the transaction. We need to remove the transaction
            // from the transaction context so that it will not be reused.
            Agent._transactionService.RemoveOutstandingInternalTransactions(true, true);
        }

        var remainingUnitsOfWork = NoticeUnitOfWorkEnds();

        // There is still work to do, so delay ending transaction until there no more work left
        if (remainingUnitsOfWork > 0)
        {
            return;
        }

        // We want to finish then transaction as fast as possible to get the more accurate possible response time
        var finishedTransaction = Agent._transactionFinalizer.Finish(this);

        if (!finishedTransaction) return;

        // We also want to remove the transaction from the transaction context before returning so that it won't be reused
        Agent._transactionService.RemoveOutstandingInternalTransactions(true, true);

        // Continuous profiling: clear this thread's native trace/span context now that the transaction has
        // ended, so a later unrelated CPU sample on this (often pooled) thread is not misattributed to this
        // finished span. Runs once per transaction on the completing thread, and is a cheap no-op (a single
        // volatile read) when continuous profiling is disabled. Only the completing thread is cleared; any
        // other threads that ran async continuations self-heal on their next instrumented push.
        ContinuousProfilingContext.Instance.ResetTraceContext();

        var timer = Agent._agentTimerService.StartNew("TransformDelay");
        Action transformWork = () =>
        {
            timer?.StopAndRecordMetric();
            Agent._transactionTransformer.Transform(this);

            if (Agent.Configuration.ServerlessModeEnabled)
            {
                EventBus<ManualHarvestEvent>.Publish(new ManualHarvestEvent(Guid));
                EventBus<FlushServerlessDataEvent>.Publish(new FlushServerlessDataEvent(Guid));
            }
        };

        // The completion of transactions can be run on thread or off thread. We made this configurable.  
        if (Agent.Configuration.CompleteTransactionsOnThread)
        {
            transformWork.CatchAndLog();
        }
        else
        {
            Agent._threadPoolStatic.QueueUserWorkItem(_ => transformWork.CatchAndLog());
        }
    }

    public void Dispose()
    {
        End();
    }

    public ISegment StartSegment(MethodCall methodCall)
    {
        if (Ignored)
            return Segment.NoOpSegment;

        var segment = StartSegmentImpl(methodCall);

        if (Log.IsFinestEnabled) LogFinest($"Segment() start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    private Segment StartSegmentImpl(MethodCall methodCall, INewRelicActivity activity = null)
    {
        var methodCallData = GetMethodCallData(methodCall);
        var segment = new Segment(this, methodCallData);

        // We should only do this if the segment was not created from an activity
        bool shouldStartActivity = false;
        if (activity == null)
        {
            // We cannot start the new Activity until the segment and activity are associated with each other
            activity = Agent.ActivitySourceProxy.TryCreateActivity(ActivityBridge.TemporarySegmentName, ActivityKind.Internal);

            // Delay starting the activity until the segment is associated with it
            shouldStartActivity = true;
        }

        // Associate the segment and activity with each other
        if (activity != null)
        {
            segment.SetActivity(activity);
            activity.SetSegment(segment);

            if (shouldStartActivity)
            {
                activity.Start();
            }
        }

        return segment;
    }

    // Used for StackExchange.Redis since we will not be instrumenting any methods when creating the many DataStore segments
    private Segment StartSegmentImpl(string typeName, string methodName, int invocationTargetHashCode, TimeSpan relativeStartTime, TimeSpan relativeEndTime)
    {
        var methodCallData = GetMethodCallData(typeName, methodName, invocationTargetHashCode);

        return new Segment(this, methodCallData, relativeStartTime, relativeEndTime);
    }

    public ISegment StartActivitySegment(MethodCall methodCall, INewRelicActivity activity)
    {
        var segment = StartSegmentImpl(methodCall, activity);

        // create a simple segment data with the activity's display name
        // this will likely get replaced with a more specific segment data when the activity is stopped
        var simpleSegmentData = new SimpleSegmentData(activity.DisplayName);
        segment.SetSegmentData(simpleSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(activity) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public ISegment StartCustomSegment(MethodCall methodCall, string segmentName)
    {
        if (Ignored)
            return Segment.NoOpSegment;
        if (segmentName == null)
            throw new ArgumentNullException(nameof(segmentName));


        var segment = StartSegmentImpl(methodCall);
        var customSegmentData = CreateCustomSegmentData(segmentName);

        segment.SetSegmentData(customSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(custom) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public AbstractSegmentData CreateCustomSegmentData(string segmentName)
    {
        // Note: In our public docs to tells users that they must prefix their metric names with "Custom/", but there's no mechanism that actually enforces this restriction, so there's no way to know whether it'll be there or not. For consistency, we'll just strip off "Custom/" if there's at all and then we know it's consistently not there.

        if (segmentName.StartsWith("Custom/"))
            segmentName = segmentName.Substring(7);

        segmentName = Clamper.ClampLength(segmentName.Trim(), MaxSegmentLength);

        if (segmentName.Length <= 0)
            throw new ArgumentException("A segment name cannot be an empty string.");

        return new CustomSegmentData(segmentName);
    }

    public ISegment StartMessageBrokerSegment(MethodCall methodCall, MessageBrokerDestinationType destinationType,
        MessageBrokerAction operation, string brokerVendorName, string destinationName,
        string messagingSystemName = null, string cloudAccountId = null, string cloudRegion = null,
        string serverAddress = null, int? serverPort = null, string routingKey = null)
    {
        if (Ignored)
            return Segment.NoOpSegment;
        if (brokerVendorName == null)
            throw new ArgumentNullException("brokerVendorName");

        var segment = StartSegmentImpl(methodCall);

        var messageBrokerSegmentData = CreateMessageBrokerSegmentData(destinationType, operation, brokerVendorName, destinationName, messagingSystemName, cloudAccountId, cloudRegion, serverAddress, serverPort, routingKey);

        segment.SetSegmentData(messageBrokerSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(message broker) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public ISegment StartMessageBrokerSerializationSegment(MethodCall methodCall, MessageBrokerDestinationType destinationType, MessageBrokerAction operation, string brokerVendorName, string destinationName, string kind)
    {
        if (Ignored)
            return Segment.NoOpSegment;
        if (brokerVendorName == null)
            throw new ArgumentNullException("brokerVendorName");
        if (string.IsNullOrEmpty(kind))
            throw new ArgumentNullException("kind");


        var segment = StartSegmentImpl(methodCall);
        var messageBrokerSegmentData = CreateMessageBrokerSerializationSegmentData(destinationType, operation, brokerVendorName, destinationName, kind);

        segment.SetSegmentData(messageBrokerSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(message broker serialization) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public AbstractSegmentData CreateMessageBrokerSegmentData(MessageBrokerDestinationType destinationType,
        MessageBrokerAction operation, string brokerVendorName, string destinationName,
        string messagingSystemName = null, string cloudAccountId = null, string cloudRegion = null,
        string serverAddress = null, int? serverPort = null, string routingKey = null)
    {
        if (brokerVendorName == null)
            throw new ArgumentNullException("brokerVendorName");

        var action = MetricNames.AgentWrapperApiEnumToMetricNamesEnum(operation);
        var destType = MetricNames.AgentWrapperApiEnumToMetricNamesEnum(destinationType);

        if (brokerVendorName == MessageBrokerVendorConstants.RabbitMQ)
        {
            return new RabbitMqSegmentData(brokerVendorName, destinationName, destType, action, messagingSystemName: messagingSystemName, cloudAccountId: cloudAccountId, cloudRegion: cloudRegion, serverAddress: serverAddress, serverPort: serverPort, routingKey: routingKey);
        }

        return new MessageBrokerSegmentData(brokerVendorName, destinationName, destType, action, messagingSystemName: messagingSystemName, cloudAccountId: cloudAccountId, cloudRegion: cloudRegion, serverAddress: serverAddress, serverPort: serverPort, routingKey: routingKey);
    }

    public AbstractSegmentData CreateMessageBrokerSerializationSegmentData(MessageBrokerDestinationType destinationType, MessageBrokerAction operation, string brokerVendorName, string destinationName, string kind)
    {
        if (brokerVendorName == null)
            throw new ArgumentNullException("brokerVendorName");

        var action = MetricNames.AgentWrapperApiEnumToMetricNamesEnum(operation);
        var destType = MetricNames.AgentWrapperApiEnumToMetricNamesEnum(destinationType);

        return new MessageBrokerSerializationSegmentData(brokerVendorName, destinationName, destType, action, kind);
    }

    /// <summary>
    /// This creates a Datastore segment based on data gathered using the built-in StackExchange.Redis profiling system.
    /// </summary>
    /// <param name="invocationTargetHashCode"></param>
    /// <param name="parsedSqlStatement"></param>
    /// <param name="connectionInfo"></param>
    /// <param name="relativeStartTime"></param>
    /// <param name="relativeEndTime"></param>
    /// <returns></returns>
    public ISegment StartStackExchangeRedisSegment(int invocationTargetHashCode, ParsedSqlStatement parsedSqlStatement, ConnectionInfo connectionInfo, TimeSpan relativeStartTime, TimeSpan relativeEndTime)
    {
        if (Ignored)
            return Segment.NoOpSegment;

        // Since we are not instrumenting a specific method when making these segments, this creates a stand-in method that aligns with our previous instrumentation.
        var segment = StartSegmentImpl("StackExchange.Redis.IConnectionMultiplexer", "Execute", invocationTargetHashCode, relativeStartTime, relativeEndTime);
        segment.IsLeaf = true;
        var datastoreSegmentData = CreateDatastoreSegmentData(parsedSqlStatement, connectionInfo, null, null);

        segment.SetSegmentData(datastoreSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(stackexchange redis) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public ISegment StartDatastoreSegment(MethodCall methodCall, ParsedSqlStatement parsedSqlStatement, ConnectionInfo connectionInfo, string commandText, IDictionary<string, IConvertible> queryParameters = null, bool isLeaf = false)
    {
        if (Ignored)
            return Segment.NoOpSegment;


        var segment = StartSegmentImpl(methodCall);
        segment.IsLeaf = isLeaf;
        var datastoreSegmentData = CreateDatastoreSegmentData(parsedSqlStatement, connectionInfo, commandText, queryParameters);

        segment.SetSegmentData(datastoreSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(datastore) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public IDatastoreSegmentData CreateDatastoreSegmentData(ParsedSqlStatement parsedSqlStatement, ConnectionInfo connectionInfo, string commandText, IDictionary<string, IConvertible> queryParameters = null)
    {
        if (!Agent.Configuration.DatastoreTracerQueryParametersEnabled)
        {
            queryParameters = null;
        }

        if (parsedSqlStatement == null)
        {
            Log.Error("StartDatastoreSegment - parsedSqlStatement is null. The parsedSqlStatement should never be null. This indicates that the instrumentation was unable to parse a datastore statement.");
            parsedSqlStatement = new ParsedSqlStatement(DatastoreVendor.Other, null, null);
        }

        return new DatastoreSegmentData(_databaseService, parsedSqlStatement, commandText, connectionInfo, GetNormalizedQueryParameters(queryParameters));
    }

    private static MethodCallData GetMethodCallData(MethodCall methodCall)
    {
        var typeName = methodCall.Method.Type.FullName ?? "[unknown]";
        var methodName = methodCall.Method.MethodName;
        var invocationTargetHashCode = RuntimeHelpers.GetHashCode(methodCall.InvocationTarget);
        return new MethodCallData(typeName, methodName, invocationTargetHashCode, methodCall.IsAsync);
    }

    // Used for StackExchange.Redis since we will not be instrumenting any methods when creating the many DataStore segments
    private static MethodCallData GetMethodCallData(string typeName, string methodName, int invocationTargetHashCode)
    {
        return new MethodCallData(typeName, methodName, invocationTargetHashCode, true); // assume async
    }

    private Dictionary<string, IConvertible> GetNormalizedQueryParameters(IDictionary<string, IConvertible> originalQueryParameters)
    {
        if (originalQueryParameters == null)
        {
            return null;
        }

        var normalizedQueryParameters = new Dictionary<string, IConvertible>(originalQueryParameters.Count);

        foreach (var queryParameter in originalQueryParameters)
        {
            try
            {
                if (queryParameter.Value == null)
                {
                    continue;
                }

                var normalizedKey = GetTruncatedString(queryParameter.Key);

                normalizedQueryParameters[normalizedKey] = GetNormalizedValue(queryParameter.Value);
            }
            catch (Exception e)
            {
                Log.Debug(e, "Error while normalizing query parameters");
            }
        }

        return normalizedQueryParameters;
    }

    private string GetTruncatedString(string originalString)
    {
        if (originalString.Length <= Agent.QueryParameterMaxStringLength)
        {
            return originalString;
        }

        return originalString.Substring(0, Agent.QueryParameterMaxStringLength);
    }

    private IConvertible GetNormalizedValue(IConvertible originalValue)
    {
        switch (Type.GetTypeCode(originalValue.GetType()))
        {
            case TypeCode.Byte:
            case TypeCode.SByte:
            case TypeCode.UInt16:
            case TypeCode.UInt32:
            case TypeCode.UInt64:
            case TypeCode.Int16:
            case TypeCode.Int32:
            case TypeCode.Int64:
            case TypeCode.Decimal:
            case TypeCode.Double:
            case TypeCode.Single:
            case TypeCode.Boolean:
            case TypeCode.Char:
                return originalValue;
            case TypeCode.String:
                return GetTruncatedString(originalValue as string);
            default:
                var valueAsString = originalValue.ToString(CultureInfo.InvariantCulture);
                return GetTruncatedString(valueAsString);
        }
    }

    public ISegment StartExternalRequestSegmentImpl(MethodCall methodCall, Uri destinationUri, string method, bool isLeaf)
    {
        if (Ignored)
            return Segment.NoOpSegment;
        if (destinationUri == null)
            throw new ArgumentNullException(nameof(destinationUri));
        if (method == null)
            throw new ArgumentNullException(nameof(method));
        if (!destinationUri.IsAbsoluteUri)
            throw new ArgumentException("Must use an absolute URI, not a relative URI", nameof(destinationUri));

        var segment = StartSegmentImpl(methodCall);
        var externalSegmentData = CreateExternalSegmentData(destinationUri, method);

        segment.IsLeaf = isLeaf;

        segment.SetSegmentData(externalSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(external) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public ISegment StartExternalRequestSegment(MethodCall methodCall, Uri destinationUri, string method)
    {
        return StartExternalRequestSegmentImpl(methodCall, destinationUri, method, false);
    }

    public ISegment StartExternalRequestSegment(MethodCall methodCall, Uri destinationUri, string method, bool isLeaf = false)
    {
        return StartExternalRequestSegmentImpl(methodCall, destinationUri, method, isLeaf);
    }


    public IExternalSegmentData CreateExternalSegmentData(Uri destinationUri, string method)
    {
        if (destinationUri == null)
            throw new ArgumentNullException(nameof(destinationUri));
        if (method == null)
            throw new ArgumentNullException(nameof(method));
        if (!destinationUri.IsAbsoluteUri)
            throw new ArgumentException("Must use an absolute URI, not a relative URI", nameof(destinationUri));

        return new ExternalSegmentData(destinationUri, method);
    }

    public ISegment StartMethodSegment(MethodCall methodCall, string typeName, string methodName, bool isLeaf = false)
    {
        if (Ignored)
            return Segment.NoOpSegment;
        if (typeName == null)
            throw new ArgumentNullException(nameof(typeName));
        if (methodName == null)
            throw new ArgumentNullException(nameof(methodName));


        var segment = StartSegmentImpl(methodCall);
        segment.IsLeaf = isLeaf;

        var methodSegmentData = CreateMethodSegmentData(typeName, methodName);


        segment.SetSegmentData(methodSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(method) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public AbstractSegmentData CreateMethodSegmentData(string typeName, string methodName)
    {
        if (typeName == null)
            throw new ArgumentNullException(nameof(typeName));
        if (methodName == null)
            throw new ArgumentNullException(nameof(methodName));

        return new MethodSegmentData(typeName, methodName);
    }

    public ISegment StartTransactionSegment(MethodCall methodCall, string segmentDisplayName)
    {
        if (Ignored)
            return Segment.NoOpSegment;
        if (segmentDisplayName == null)
            throw new ArgumentNullException("segmentDisplayName");


        var segment = StartSegmentImpl(methodCall);
        var simpleSegmentData = CreateSimpleSegmentData(segmentDisplayName);

        segment.SetSegmentData(simpleSegmentData);

        if (Log.IsFinestEnabled) LogFinest($"Segment(transaction) start {{{segment.ToStringForFinestLogging()}}}");

        return segment;
    }

    public AbstractSegmentData CreateSimpleSegmentData(string segmentDisplayName)
    {
        if (segmentDisplayName == null)
            throw new ArgumentNullException("segmentDisplayName");

        return new SimpleSegmentData(segmentDisplayName);
    }

    public IEnumerable<KeyValuePair<string, string>> GetRequestMetadata()
    {
        // start with an empty enumerable
        var headers = Enumerable.Empty<KeyValuePair<string, string>>();

        // Add the synthetics headers
        headers = headers.Concat(Agent._syntheticsHeaderHandler.TryGetOutboundSyntheticsRequestHeader(this));

        // DT/W3C
        if (_configuration.DistributedTracingEnabled)
        {
            var payload = CreateDistributedTracePayload();
            if (payload.IsEmpty())
            {
                return headers;
            }
            return headers.Concat(new[] { new KeyValuePair<string, string>(Constants.DistributedTracePayloadKeyAllLower, payload.HttpSafe()) });
        }

        // CAT
        var currentTransactionName = CandidateTransactionName.CurrentTransactionName;
        var currentTransactionMetricName =
            Agent._transactionMetricNameMaker.GetTransactionMetricName(currentTransactionName);

        UpdatePathHash(currentTransactionMetricName);

        return headers
            .Concat(Agent._catHeaderHandler.TryGetOutboundRequestHeaders(this));
    }

    public IEnumerable<KeyValuePair<string, string>> GetResponseMetadata()
    {
        var headers = Enumerable.Empty<KeyValuePair<string, string>>();

        // A CAT response header should only be sent if we had a valid CAT inbound request
        if (TransactionMetadata.CrossApplicationReferrerProcessId == null || Ignored)
        {
            return headers;
        }

        RollupTransactionNameByStatusCodeIfNeeded();

        // freeze transaction name so it doesn't change after we report it back to the caller app that made the external request
        CandidateTransactionName.Freeze(TransactionNameFreezeReason.CrossApplicationTracing);

        var currentTransactionName = CandidateTransactionName.CurrentTransactionName;
        var currentTransactionMetricName =
            Agent._transactionMetricNameMaker.GetTransactionMetricName(currentTransactionName);

        UpdatePathHash(currentTransactionMetricName);
        TransactionMetadata.SetCrossApplicationResponseTimeInSeconds(
            (float)GetDurationUntilNow().TotalSeconds);

        //We should only add outbound CAT headers here (not synthetics) given that this is a Response to a request
        return headers
            .Concat(Agent._catHeaderHandler.TryGetOutboundResponseHeaders(this, currentTransactionMetricName));
    }

    private void UpdatePathHash(TransactionMetricName transactionMetricName)
    {
        var pathHash = Agent._pathHashMaker.CalculatePathHash(transactionMetricName.PrefixedName, TransactionMetadata.CrossApplicationReferrerPathHash);
        TransactionMetadata.SetCrossApplicationPathHash(pathHash);
    }

    public void AcceptDistributedTraceHeaders<T>(T carrier, Func<T, string, IEnumerable<string>> getter, TransportType transportType)
    {
        if (_configuration.DistributedTracingEnabled)
        {
            if (Segments.Any())
            {
                Log.Finest($"Trx {Guid}: AcceptDistributedTraceHeaders should usually be called before any segments are started.");
                Agent._agentHealthReporter.ReportSupportabilityDistributedTraceHeadersAcceptedLate();
            }

            // Headers have already been received, do not allow multiple calls to AcceptDistributedTraceHeaders
            if (TracingState != null)
            {
                // using legacy supportability metric, as one for TraceContext was not spec'd
                Agent._agentHealthReporter.ReportSupportabilityDistributedTraceAcceptPayloadIgnoredMultiple();
                return;
            }
            if (TransactionMetadata.HasOutgoingTraceHeaders)
            {
                Agent._agentHealthReporter.ReportSupportabilityDistributedTraceAcceptPayloadIgnoredCreateBeforeAccept();
                return;
            }

            var isUnknownTransportType = transportType < TransportType.Unknown || transportType > TransportType.Other;
            var normalizedTransportType = isUnknownTransportType ? TransportType.Unknown : transportType;

            TracingState = _distributedTracePayloadHandler.AcceptDistributedTraceHeaders(carrier, getter, normalizedTransportType, StartTime);
        }
        else
        {
            // NOTE: the key for this dictionary should NOT be case sensitive since HTTP headers are not case sensitive.
            // See: https://www.w3.org/Protocols/rfc2616/rfc2616-sec4.html#sec4.2

            // get CAT headers X-NewRelic-Id, X-NewRelic-Transaction, X-NewRelic-App-Data
            Agent.TryProcessCatRequestData(this, carrier, getter);
        }

        Agent.TryProcessSyntheticsData(this, carrier, getter);
    }

    public IDistributedTracePayload CreateDistributedTracePayload()
    {
        if (!_configuration.DistributedTracingEnabled)
        {
            return DistributedTraceApiModel.EmptyModel;
        }

        return Agent._distributedTracePayloadHandler.TryGetOutboundDistributedTraceApiModel(this, CurrentSegment);
    }

    public void NoticeError(Exception exception)
    {
        if (Log.IsDebugEnabled) Log.Debug($"Noticed application error: {exception}");

        if (!_errorService.ShouldIgnoreException(exception))
        {
            var errorData = _errorService.FromException(exception);

            TransactionMetadata.TransactionErrorState.AddExceptionData(errorData);
            TryNoticeErrorOnSegment(errorData, CurrentSegment);
        }
        else
        {
            TransactionMetadata.TransactionErrorState.SetIgnoreAgentNoticedErrors();
        }
    }

    public void NoticeError(ErrorData errorData)
    {
        NoticeErrorOnTransactionAndSegment(errorData, CurrentSegment);
    }

    public void NoticeErrorOnTransactionAndSegment(ErrorData errorData, ISegment segment)
    {
        if (!_errorService.ShouldIgnoreException(errorData))
        {
            TransactionMetadata.TransactionErrorState.AddCustomErrorData(errorData);
            TryNoticeErrorOnSegment(errorData, segment);
        }
        else
        {
            TransactionMetadata.TransactionErrorState.SetIgnoreAgentNoticedErrors();
        }
    }

    private void TryNoticeErrorOnSegment(ErrorData errorData, ISegment segment)
    {
        var internalSpan = segment as IInternalSpan;
        if (internalSpan != null) internalSpan.ErrorData = errorData;
    }

    public void SetHttpResponseStatusCode(int statusCode, int? subStatusCode = null)
    {
        TransactionMetadata.SetHttpResponseStatusCode(statusCode, subStatusCode, _errorService);
    }

    public bool TryGetTraceFlagsAndState(out bool sampled, out string traceStateString)
    {
        if (!_configuration.DistributedTracingEnabled)
        {
            sampled = false;
            traceStateString = null;
            return false;
        }

        _distributedTracePayloadHandler.GetTraceFlagsAndState(this, out sampled, out traceStateString);
        return true;
    }

    public void AttachToAsync()
    {
        var isAdded = Agent._transactionService.SetTransactionOnAsyncContext(this);
        if (!isAdded)
        {
            Log.Debug(
                "Failed to add transaction to async storage. This can occur when there are no async context providers.");
        }

        CallStackManager.AttachToAsync();
    }

    public void Detach()
    {
        Agent.Detach(true, true);
        if (Log.IsFinestEnabled) LogFinest($"Detaching from all storage contexts.");
    }

    public void DetachFromPrimary()
    {
        Agent.Detach(false, true);
        if (Log.IsFinestEnabled) LogFinest($"Detaching from primary storage contexts.");
    }

    public void ProcessInboundResponse(IEnumerable<KeyValuePair<string, string>> headers, ISegment segment)
    {
        if (segment == null || !segment.IsValid)
        {
            return;
        }

        var segmentApi = (Segment)segment;
        var externalSegmentData = segmentApi.Data as ExternalSegmentData;
        if (externalSegmentData == null)
        {
            throw new Exception(
                $"Expected segment data of type {typeof(ExternalSegmentData).FullName} but received segment data of type {segmentApi.Data.GetType().FullName}");
        }

        // NOTE: the key for this dictionary should NOT be case sensitive since HTTP headers are not case sensitive.
        // See: https://www.w3.org/Protocols/rfc2616/rfc2616-sec4.html#sec4.2
        var headerDictionary = headers.ToDictionary(equalityComparer: StringComparer.OrdinalIgnoreCase);
        var responseData = Agent._catHeaderHandler.TryDecodeInboundResponseHeaders(headerDictionary);
        externalSegmentData.CrossApplicationResponseData = responseData;

        if (responseData != null)
        {
            TransactionMetadata.MarkHasCatResponseHeaders();
        }
    }

    public void Hold()
    {
        NoticeUnitOfWorkBegins();
    }

    public void Release()
    {
        End(false);
    }

    private void SetTransactionName(ITransactionName transactionName, TransactionNamePriority priority)
    {
        CandidateTransactionName.TrySet(transactionName, priority);
    }

    public void SetWebTransactionName(string type, string name, TransactionNamePriority priority)
    {
        var trxName = TransactionName.ForWebTransaction(type, name);
        SetTransactionName(trxName, priority);
    }

    public void SetWebTransactionName(WebTransactionType type, string name, TransactionNamePriority priority = TransactionNamePriority.Uri)
    {
        var trxName = TransactionName.ForWebTransaction(type, name);
        SetTransactionName(trxName, priority);
    }

    public void SetWebTransactionNameFromPath(string normalizedPath)
    {
        var trxName = TransactionName.ForUriTransaction(normalizedPath);
        SetTransactionName(trxName, TransactionNamePriority.Uri);
    }

    public void SetWebTransactionNameFromPath(WebTransactionType type, string path)
    {
        var cleanedPath = UriHelpers.GetTransactionNameFromPath(path);
        var normalizedPath = Agent._metricNameService.NormalizeUrl(cleanedPath);

        var trxName = TransactionName.ForUriTransaction(normalizedPath);

        SetTransactionName(trxName, TransactionNamePriority.Uri);
    }


    public void SetMessageBrokerTransactionName(MessageBrokerDestinationType destinationType, string brokerVendorName, string destination = null, TransactionNamePriority priority = TransactionNamePriority.Uri)
    {
        var trxName = TransactionName.ForBrokerTransaction(destinationType, brokerVendorName, destination);
        SetTransactionName(trxName, priority);
    }

    public void SetKafkaMessageBrokerTransactionName(MessageBrokerDestinationType destinationType, string brokerVendorName, string destination = null, TransactionNamePriority priority = TransactionNamePriority.Uri)
    {
        var trxName = TransactionName.ForKafkaBrokerTransaction(destinationType, brokerVendorName, destination);
        SetTransactionName(trxName, priority);
    }

    public void SetOtherTransactionName(string category, string name, TransactionNamePriority priority = TransactionNamePriority.Uri)
    {
        var trxName = TransactionName.ForOtherTransaction(category, name);
        SetTransactionName(trxName, priority);
    }

    public void SetCustomTransactionName(string name, TransactionNamePriority priority = TransactionNamePriority.Uri)
    {
        var trxName = TransactionName.ForCustomTransaction(CandidateTransactionName.CurrentTransactionName.IsWeb, name, MaxSegmentLength);
        SetTransactionName(trxName, priority);
    }

    public void RollupTransactionNameByStatusCodeIfNeeded()
    {
        if (CandidateTransactionName.CurrentTransactionName.IsWeb && TransactionMetadata.HttpResponseStatusCode >= 300)
        {
            SetTransactionName(TransactionName.ForWebTransaction(WebTransactionType.StatusCode, TransactionMetadata.HttpResponseStatusCode.ToString()), TransactionNamePriority.StatusCode);
        }
    }

    public void SetRequestMethod(string requestMethod)
    {
        if (requestMethod == null)
        {
            throw new ArgumentNullException(nameof(requestMethod));
        }

        TransactionMetadata.SetRequestMethod(requestMethod);
    }

    public void SetUri(string uri)
    {
        if (uri == null)
        {
            throw new ArgumentNullException(nameof(uri));
        }

        var cleanUri = StringsHelper.CleanUri(uri);

        TransactionMetadata.SetUri(cleanUri);
    }

    public void SetOriginalUri(string uri)
    {
        if (uri == null)
        {
            throw new ArgumentNullException(nameof(uri));
        }

        var cleanUri = StringsHelper.CleanUri(uri);

        TransactionMetadata.SetOriginalUri(cleanUri);
    }

    public void SetReferrerUri(string uri)
    {
        if (uri == null)
        {
            throw new ArgumentNullException(nameof(uri));
        }

        // Always strip query string parameters on a referrer.
        var cleanUri = StringsHelper.CleanUri(uri);

        TransactionMetadata.SetReferrerUri(cleanUri);
    }

    public void SetQueueTime(TimeSpan queueTime)
    {
        TransactionMetadata.SetQueueTime(queueTime);
    }

    public void SetRequestParameters(IEnumerable<KeyValuePair<string, string>> parameters)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        foreach (var parameter in parameters)
        {
            if (parameter.Key != null && parameter.Value != null)
            {
                _attribDefs.RequestParameterAttributes.TrySetValueUnchecked(TransactionMetadata.UserAndRequestAttributes, parameter.Key, parameter.Value);
            }
        }
    }

    public ITransaction AddCustomAttribute(string key, object value)
    {
        //This code is in addition to the validation on the Attribute
        //because the values are stored in a dictionary and a null value
        //would cause an exception.
        if (key == null)
        {
            Log.Debug($"AddCustomAttribute - Unable to set custom value on transaction because the key is null/empty");
            return this;
        }

        _attribDefs.TransactionCustomAttributes.TrySetValueUnchecked(TransactionMetadata.UserAndRequestAttributes, key, value);

        return this;
    }

    private ConcurrentList<LogEventWireModel> _logEvents = new ConcurrentList<LogEventWireModel>();

    public IList<LogEventWireModel> HarvestLogEvents()
    {
        return Interlocked.Exchange(ref _logEvents, null);
    }

    public bool AddLogEvent(LogEventWireModel logEvent)
    {
        try
        {
            _logEvents.Add(logEvent);
            return true;
        }
        catch (Exception)
        {
            // We will hit this if logs have been harvested from the transaction already...
        }
        return false;
    }

    private readonly ConcurrentList<Segment> _segments = new ConcurrentList<Segment>();
    public IList<Segment> Segments { get => _segments; }

    // Span ids of segments that were REMOVED from _segments because the transaction exceeded
    // TransactionTracerMaxSegments (see CallStackPop). Those segments had already materialized and pushed
    // their span ids to the native continuous profiler, but they are unreachable from Segments by the time
    // the transaction terminates -- so without capturing them here, a segment-heavy transaction could
    // never retire them and their links would survive on any idle thread that pushed one.
    //
    // Lazily created and only ever populated while continuous profiling is armed, so a transaction in a
    // process without continuous profiling allocates nothing. ConcurrentQueue because CallStackPop runs on
    // whichever thread pops a segment, and a transaction's segments pop on many threads -- and it must be
    // the lock-free System.Collections.Concurrent one, hence the fully qualified name: this file also has
    // NewRelic.Agent.Extensions.Collections in scope, whose same-named ConcurrentQueue is a
    // ReaderWriterLockSlim wrapper, and the retirement read happens on the GC finalizer thread where a
    // lock an application thread could hold is exactly what must be avoided. Bounded at
    // MaxDroppedSegmentSpanIds: the only transactions that reach this path are pathological ones, and an
    // unbounded buffer would turn a runaway transaction into a memory leak. Over-retiring is harmless and
    // under-retiring is the bug we are fixing, so the cap is set well above any realistic span-per-thread
    // count -- past it we simply stop recording rather than evict.
    private System.Collections.Concurrent.ConcurrentQueue<string> _droppedSegmentSpanIds;
    private int _droppedSegmentSpanIdCount;

    /// <summary>
    /// Span ids of segments dropped from <see cref="Segments"/> for exceeding the max-segments cap. Never
    /// null; empty when nothing was dropped.
    /// </summary>
    public IEnumerable<string> DroppedSegmentSpanIds => Volatile.Read(ref _droppedSegmentSpanIds) ?? (IEnumerable<string>)Array.Empty<string>();

    private readonly ISimpleTimer _timer;

    private TimeSpan? _forcedDuration;

    //leveraging boxing so that we can use Interlocked.CompareExchange instead of a lock
    private volatile object _responseTime;

    private volatile bool _ignored;
    private int _unitOfWorkCount;
    private int _totalNestedTransactionAttempts;
    private readonly int _transactionTracerMaxSegments;

    public string Guid => _guid;
    private string _guid;

    private volatile bool _ignoreAutoBrowserMonitoring;
    private volatile bool _ignoreAllBrowserMonitoring;
    private bool _ignoreApdex;

    public ICandidateTransactionName CandidateTransactionName { get; }
    public ITransactionMetadata TransactionMetadata { get; }
    public int UnitOfWorkCount => _unitOfWorkCount;
    public int NestedTransactionAttempts => _totalNestedTransactionAttempts;

    public ICallStackManager CallStackManager { get; }

    private readonly IDatabaseService _databaseService;
    private readonly IDatabaseStatementParser _databaseStatementParser;

    public IErrorService ErrorService => _errorService;
    private readonly IErrorService _errorService;
    private readonly IConfiguration _configuration;

    private readonly IDistributedTracePayloadHandler _distributedTracePayloadHandler;
    public IAttributeDefinitions AttribDefs => _attribDefs;
    private readonly IAttributeDefinitions _attribDefs;

    private object _wrapperToken;
    private readonly object _sync = new object();
    private volatile float _priority;
    private bool? _sampled;
    private volatile string _traceId;

    public Transaction(IConfiguration configuration, ITransactionName initialTransactionName,
        ISimpleTimer timer, DateTime startTime, ICallStackManager callStackManager, IDatabaseService databaseService,
        float priority, IDatabaseStatementParser databaseStatementParser, IDistributedTracePayloadHandler distributedTracePayloadHandler,
        IErrorService errorService, IAttributeDefinitions attribDefs, ISamplerService samplerService)
    {
        CandidateTransactionName = new CandidateTransactionName(this, initialTransactionName);
        _guid = GuidGenerator.GenerateNewRelicGuid();
        _configuration = configuration;
        Priority = priority;
        _traceId = configuration.DistributedTracingEnabled ? GuidGenerator.GenerateNewRelicTraceId() : null;
        TransactionMetadata = new TransactionMetadata(_guid);

        CallStackManager = callStackManager;
        _transactionTracerMaxSegments = configuration.TransactionTracerMaxSegments;
        _startTime = startTime;
        _timer = timer;
        _unitOfWorkCount = 1;
        _databaseService = databaseService;
        _databaseStatementParser = databaseStatementParser;
        _errorService = errorService;
        _distributedTracePayloadHandler = distributedTracePayloadHandler;
        _attribDefs = attribDefs;
        _samplerService = samplerService;
    }

    public int Add(Segment segment)
    {
        if (segment != null)
        {
            return _segments.AddAndReturnIndex(segment);
        }
        return -1;
    }

    public ImmutableTransaction ConvertToImmutableTransaction()
    {
        var transactionName = CandidateTransactionName.CurrentTransactionName;
        var transactionMetadata = TransactionMetadata.ConvertToImmutableMetadata();

        return new ImmutableTransaction(transactionName, Segments, transactionMetadata, _startTime, _forcedDuration ?? _timer.Duration, ResponseTime, _guid, _ignoreAutoBrowserMonitoring, _ignoreAllBrowserMonitoring, _ignoreApdex, Priority, Sampled, TraceId, TracingState, AttribDefs);
    }

    public void LogFinest(string message)
    {
        if (Log.IsFinestEnabled)
        {
            Log.Finest($"Trx {Guid}: {message}");
        }
    }

    public void Ignore()
    {
        _ignored = true;

        if (Log.IsFinestEnabled)
        {
            var transactionName = CandidateTransactionName.CurrentTransactionName;
            var transactionMetricName = Agent?._transactionMetricNameMaker?.GetTransactionMetricName(transactionName);
            var stackTrace = new StackTrace();
            Log.Finest($"Transaction {Guid} \"{transactionMetricName}\" is being ignored from {stackTrace}");
        }
    }

    public int NoticeUnitOfWorkBegins()
    {
        return Interlocked.Increment(ref _unitOfWorkCount);
    }

    public int NoticeUnitOfWorkEnds()
    {
        return Interlocked.Decrement(ref _unitOfWorkCount);
    }

    public int NoticeNestedTransactionAttempt()
    {
        return Interlocked.Increment(ref _totalNestedTransactionAttempts);
    }

    public void IgnoreAutoBrowserMonitoringForThisTx()
    {
        _ignoreAutoBrowserMonitoring = true;
    }

    public void IgnoreAllBrowserMonitoringForThisTx()
    {
        _ignoreAllBrowserMonitoring = true;
    }

    public void IgnoreApdex()
    {
        _ignoreApdex = true;
    }

    #region Methods to access data
    public bool IgnoreAutoBrowserMonitoring => _ignoreAutoBrowserMonitoring;
    public bool IgnoreAllBrowserMonitoring => _ignoreAllBrowserMonitoring;

    public bool Ignored => _ignored;

    private readonly DateTime _startTime;
    public DateTime StartTime => _startTime;

    /// <summary>
    /// This is a method instead of property to prevent StackOverflowException when our 
    /// Transaction is serialized. Sometimes 3rd party tools serialize our stuff even when 
    /// we don't want. We still want to do no harm, when possible.
    /// 
    /// Ideally, we don't return the instance in this way but putting in a quick fix for now.
    /// </summary>
    /// <returns></returns>
    public ITransactionSegmentState GetTransactionSegmentState()
    {
        return this;
    }

    private ConcurrentDictionary<string, object> _transactionCache;

    private ConcurrentDictionary<string, object> TransactionCache => _transactionCache ?? (_transactionCache = new ConcurrentDictionary<string, object>());

    public int CurrentManagedThreadId => Thread.CurrentThread.ManagedThreadId;

    public object GetOrSetValueFromCache(string key, Func<object> func)
    {
        if (key == null)
        {
            Log.Debug("GetOrSetValueFromCache(), key is NULL");
            return null;
        }

        return TransactionCache.GetOrAdd(key, x => func());
    }

    // This will need to get cleaned up with all of the timing stuff.
    // Having a timer in the transaction and then separate timers in the segments is bad.
    public TimeSpan GetDurationUntilNow()
    {
        return _timer.Duration;
    }

    public TimeSpan GetRelativeTime()
    {
        return GetDurationUntilNow();
    }

    public bool TryCaptureResponseTime()
    {
        return null == Interlocked.CompareExchange(ref _responseTime, GetDurationUntilNow(), null);
    }

    public TimeSpan? ResponseTime => _responseTime as TimeSpan?;

    #endregion

    #region TransactionBuilder finalization logic

    public bool IsFinished { get; private set; } = false;

    private object _finishLock = new object();
    private readonly ISamplerService _samplerService;

    public bool Finish()
    {
        _timer.Stop();
        // Prevent the finalizer/destructor from running
        GC.SuppressFinalize(this);

        if (IsFinished) return false;

        lock (_finishLock)
        {
            if (IsFinished) return false;

            //Only the call that successfully sets IsFinished to true should return true so that the transaction can only be finished once.
            IsFinished = true;
            return true;
        }
    }

    /// <summary>
    /// A destructor/finalizer that will announce when a Transaction is garbage collected without ending normally (e.g. without Finish() being called).
    /// </summary>
    ~Transaction()
    {
        try
        {
            GC.SuppressFinalize(this);
            EventBus<TransactionFinalizedEvent>.Publish(new TransactionFinalizedEvent(this));
        }
        catch
        {
            // Swallow because throwing from a finally is fatal
        }
    }

    public void ForceChangeDuration(TimeSpan duration)
    {
        _forcedDuration = duration;
    }

    #endregion TransactionBuilder finalization logic

    public int CallStackPush(Segment segment)
    {
        var id = -1;
        if (!_ignored)
        {
            id = Add(segment);
            if (id >= 0)
            {
                CallStackManager.Push(id);
            }
        }
        return id;
    }

    public void CallStackPop(Segment segment, bool notifyParent = false)
    {
        CallStackManager.TryPop(segment.UniqueId, segment.ParentUniqueId);
        if (notifyParent)
        {
            if (Log.IsFinestEnabled) LogFinest($"Segment end {{{segment.ToStringForFinestLogging()}}}");

            if (segment.ErrorData != null)
            {
                TransactionMetadata.TransactionErrorState.TrySetSpanIdForErrorData(segment.ErrorData, segment.SpanId);
            }

            if (segment.UniqueId >= _transactionTracerMaxSegments)
            {
                if (Log.IsFinestEnabled) LogFinest($"Nulling out reference to this segment {{{segment.ToStringForFinestLogging()}}}");

                // Continuous profiling: this is the last moment this segment is reachable, so capture its
                // span id now if it was ever materialized. Nulling the slot below is what would otherwise
                // make the id unretirable at transaction end, leaving any idle thread that pushed it
                // linked to a finished transaction forever. Gated on the static pre-filter so a process
                // without continuous profiling pays one not-taken branch and allocates nothing.
                if (ContinuousProfilingContext.AnyEnabled)
                {
                    CaptureDroppedSegmentSpanId(segment);
                }

                // we're over the segment limit.  Null out the reference to the segment.
                _segments[segment.UniqueId] = null;
            }

            if (segment.ParentUniqueId.HasValue)
            {
                if (Log.IsFinestEnabled) LogFinest($"Trying to get parent segment for {{{segment.ToStringForFinestLogging()}}}");
                var parentSegment = _segments[segment.ParentUniqueId.Value];
                if (null != parentSegment)
                {
                    parentSegment.ChildFinished(segment);
                }
            }
        }
    }

    /// <summary>
    /// Records an over-limit segment's span id so a terminating transaction can still retire it for
    /// continuous profiling after the segment itself has been dropped from <see cref="Segments"/>.
    /// </summary>
    private void CaptureDroppedSegmentSpanId(Segment segment)
    {
        // Probe rather than read Segment.SpanId: that getter is a lazy generator, and a segment whose id
        // was never materialized was never pushed to native, so there is nothing to retire.
        var droppedSpanId = segment.TryGetMaterializedSpanId();
        if (droppedSpanId == null)
            return;

        // Reserve capacity before enqueuing so the buffer cannot grow without bound. The paired decrement
        // keeps the counter pinned at the cap rather than climbing forever (so it can never wrap); the
        // cost is that concurrently-popping threads can transiently over-reserve and drop an id they
        // would otherwise have kept, which only ever costs us a retirement we were never required to
        // make once the transaction is this far out of bounds.
        if (Interlocked.Increment(ref _droppedSegmentSpanIdCount) > MaxDroppedSegmentSpanIds)
        {
            Interlocked.Decrement(ref _droppedSegmentSpanIdCount);
            return;
        }

        var dropped = Volatile.Read(ref _droppedSegmentSpanIds);
        if (dropped == null)
        {
            dropped = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var existing = Interlocked.CompareExchange(ref _droppedSegmentSpanIds, dropped, null);
            if (existing != null)
                dropped = existing;
        }

        dropped.Enqueue(droppedSpanId);
    }

    public int? ParentSegmentId()
    {
        return CallStackManager.TryPeek();
    }

    public ParsedSqlStatement GetParsedDatabaseStatement(DatastoreVendor datastoreVendor, CommandType commandType, string sql)
    {
        return _databaseStatementParser.ParseDatabaseStatement(datastoreVendor, commandType, sql);
    }

    public object GetWrapperToken()
    {
        return _wrapperToken;
    }

    public void SetWrapperToken(object wrapperToken)
    {
        _wrapperToken = wrapperToken;
    }

    public void InsertDistributedTraceHeaders<T>(T carrier, Action<T, string, string> setter)
    {
        if (_configuration.DistributedTracingEnabled)
        {
            _distributedTracePayloadHandler.InsertDistributedTraceHeaders(this, carrier, setter);
        }
        else
        {
            var headers = GetRequestMetadata().Where(header => header.Key != null);
            foreach (var header in headers)
            {
                setter(carrier, header.Key, header.Value);
            }
        }
    }

    public ITransaction SetRequestHeaders<T>(T headers, IEnumerable<string> keysToCapture, Func<T, string, string> getter)
    {
        if (headers == null)
        {
            throw new ArgumentNullException(nameof(headers));
        }

        if (keysToCapture == null)
        {
            throw new ArgumentNullException(nameof(keysToCapture));
        }

        if (getter == null)
        {
            throw new ArgumentNullException(nameof(getter));
        }

        if (_configuration.HighSecurityModeEnabled)
        {
            return this;
        }

        foreach (var key in keysToCapture)
        {
            var value = getter(headers, key);

            if (HeadersNeedQueryParametersRemoval.Contains(key))
            {
                value = RemoveQueryParameters(value);
            }

            if (value != null)
            {
                _attribDefs.RequestHeaderAttributes.TrySetValueUnchecked(TransactionMetadata.UserAndRequestAttributes, key.ToLowerInvariant(), value);
            }
        }

        return this;
    }

    private string RemoveQueryParameters(string url)
    {
        if (string.IsNullOrEmpty(url) || url.Length < 2)
        {
            return url;
        }

        var index = url.IndexOf('?');
        if (index > -1)
        {
            return url.Substring(0, index);
        }

        return url;
    }

    /// <summary>
    /// Sets a User Id to be associated with this transaction.
    /// </summary>
    /// <param name="userid">The User Id for this transaction.</param>
    public void SetUserId(string userid)
    {
        if (!string.IsNullOrWhiteSpace(userid))
        {
            TransactionMetadata.UserAndRequestAttributes.TrySetValue(_attribDefs.EndUserId, userid);
        }
    }

    /// <summary>
    /// Marks a transaction as containing one or more instrumented LLM methods.
    /// </summary>
    /// <param name="isLlmTransaction"></param>
    public void SetLlmTransaction(bool isLlmTransaction)
    {
        TransactionMetadata.SetLlmTransaction(isLlmTransaction);
    }

    /// <summary>
    /// Create an Agent attribute for Lambda.
    /// Name cannot be null, empty, or whitespace.
    /// </summary>
    /// <param name="name">Full name of attribute.</param>
    /// <param name="value">Value for attribute.</param>
    public void AddLambdaAttribute(string name, object value)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            Log.Debug($"AddLambdaAttribute - Name cannot be null/empty");
            return;
        }

        var lambdaAttrib = _attribDefs.GetLambdaAttribute(name);
        TransactionMetadata.UserAndRequestAttributes.TrySetValue(lambdaAttrib, value);
    }

    public void AddFaasAttribute(string name, object value)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            Log.Debug($"AddFaasAttribute - Name cannot be null/empty");
            return;
        }

        var faasAttrib = _attribDefs.GetFaasAttribute(name);
        TransactionMetadata.UserAndRequestAttributes.TrySetValue(faasAttrib, value);
    }

    public object GetFaasAttribute(string name)
    {
        var faasAttrib = _attribDefs.GetFaasAttribute(name);
        return TransactionMetadata.UserAndRequestAttributes.GetAttributeValues(AttributeClassification.Intrinsics).FirstOrDefault(v => v.AttributeDefinition == faasAttrib)?.Value;
    }
}

// TODO: Find a better name for this interface or add the members to an existing interface.
public interface IHybridAgentTransaction
{
    string TraceId { get; }
    void NoticeErrorOnTransactionAndSegment(ErrorData errorData, ISegment segment);
    bool TryGetTraceFlagsAndState(out bool sampled, out string traceStateString);
}
