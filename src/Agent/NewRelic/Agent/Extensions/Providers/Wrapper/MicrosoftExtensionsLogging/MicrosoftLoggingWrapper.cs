// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Extensions.Logging;
using NewRelic.Agent.Api;
using NewRelic.Agent.Api.Experimental;
using NewRelic.Agent.Extensions.Logging;
using NewRelic.Agent.Extensions.Providers.Wrapper;
using NewRelic.Reflection;
using MEL = Microsoft.Extensions.Logging;

namespace NewRelic.Providers.Wrapper.MicrosoftExtensionsLogging;

public class MicrosoftLoggingWrapper : IWrapper
{
    // Cached accessors, keyed by logger type: Logger and Microsoft.Extensions.Telemetry's ExtendedLogger
    // can both appear in one process, and each has its own ScopeLoggers / ScopeLogger types
    private static readonly ConcurrentDictionary<Type, Func<object, dynamic>> _getLoggersArrayByType = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo> _scopeProviderPropertyInfoByType = new();

    // Logger types for which a failure to read scope data has already been logged
    private static readonly ConcurrentDictionary<Type, bool> _contextDataNotSupportedByType = new();

    // State types whose ToString() is not the rendered message, so the message must come from the formatter
    private static readonly ConcurrentDictionary<Type, bool> _stateUsesFormatterByType = new();

    // Typed invokers for formatter delegates, keyed by the formatter's Func<TState, Exception, string> type
    private static readonly ConcurrentDictionary<Type, Func<Delegate, object, Exception, string>> _formatterInvokerByType = new();

    private static readonly MethodInfo _invokeFormatterMethod = typeof(MicrosoftLoggingWrapper).GetMethod(nameof(InvokeFormatter), BindingFlags.NonPublic | BindingFlags.Static);

    private const string LoggerMessageStateTypeName = "Microsoft.Extensions.Logging.LoggerMessageState";

    public bool IsTransactionRequired => false;

    private const string WrapperName = "MicrosoftLogging";

    // This is defined here: https://github.com/dotnet/runtime/blob/54e4456b01060f54e5bb7d715e77e5f41bac558f/src/libraries/Microsoft.Extensions.Logging.Abstractions/src/LogValuesFormatter.cs#L233
    private const string OriginalFormatKey = "{OriginalFormat}";

    public CanWrapResponse CanWrap(InstrumentedMethodInfo methodInfo)
    {
        return new CanWrapResponse(WrapperName.Equals(methodInfo.RequestedWrapperName));
    }

    public AfterWrappedMethodDelegate BeforeWrappedMethod(InstrumentedMethodCall instrumentedMethodCall, IAgent agent, ITransaction transaction)
    {
        if (LogProviders.KnownMELProviderEnabled)
            return Delegates.NoOp;

        var melLoggerInstance = (MEL.ILogger)instrumentedMethodCall.MethodCall.InvocationTarget;

        // There is no LogEvent equivalent in MSE Logging
        RecordLogMessage(instrumentedMethodCall.MethodCall, melLoggerInstance, agent);

        // need to return AfterWrappedMethodDelegate here since we have two different return options from this method.
        return DecorateLogMessage(melLoggerInstance, agent);
    }

    private void RecordLogMessage(MethodCall methodCall, MEL.ILogger logger, IAgent agent)
    {
        // We need to manually check if each log message is enabled since our MEL instrumentation takes place before
        // logs have been filtered to enabled levels.. Since this iterates all the loggers, cache responses for 60 seconds
        var logLevelIsEnabled = logger.IsEnabled((MEL.LogLevel)methodCall.MethodArguments[0]);

        if (logLevelIsEnabled)
        {
            // MSE Logging doesn't have a timestamp for us to pull so we fudge it here.
            Func<object, DateTime> getTimestampFunc = mc => DateTime.UtcNow;
            Func<object, string> getLevelFunc = mc => ((MethodCall)mc).MethodArguments[0].ToString();
            Func<object, string> getRenderedMessageFunc = mc => GetRenderedMessage((MethodCall)mc);
            Func<object, Exception> getLogExceptionFunc = mc => ((MethodCall)mc).MethodArguments[3] as Exception; // using "as" since we want a null if missing

            // MethodArguments[2] is the TState state parameter, which for structured logging
            // typically implements IReadOnlyList<KeyValuePair<string, object?>>
            var state = methodCall.MethodArguments[2];
            Func<object, Dictionary<string, object>> getContextDataFunc = _ => GetContextData(logger, agent, state);

            var xapi = agent.GetExperimentalApi();
            // MethodArguments[1] is the EventId; its Name is the OTel event name (null/empty when not supplied)
            var eventName = methodCall.MethodArguments[1] is MEL.EventId eventId ? eventId.Name : null;

            xapi.RecordLogMessage(WrapperName, methodCall, getTimestampFunc, getLevelFunc, getRenderedMessageFunc, getLogExceptionFunc, getContextDataFunc, agent.TraceMetadata.SpanId, agent.TraceMetadata.TraceId, eventName);
        }
    }

    private static string GetRenderedMessage(MethodCall methodCall)
    {
        var state = methodCall.MethodArguments[2];

        // The state's ToString() is the rendered message for MEL's own state types (FormattedLogValues and the
        // built-in [LoggerMessage] generator's LogValues). The Microsoft.Gen.Logging source generator that ships with
        // Microsoft.Extensions.Telemetry passes a LoggerMessageState instead, whose ToString() is a "key=value,..." dump
        // of its tags. For that state, the formatter MEL was given is the only thing that renders the message.
        // This runs synchronously inside the Log call, while the (thread-local, reused) state is still populated.
        if (state != null && _stateUsesFormatterByType.GetOrAdd(state.GetType(), t => t.FullName == LoggerMessageStateTypeName)
            && methodCall.MethodArguments[4] is Delegate formatter)
        {
            var invoker = _formatterInvokerByType.GetOrAdd(formatter.GetType(), CreateFormatterInvoker);

            if (invoker != null)
            {
                try
                {
                    var rendered = invoker(formatter, state, methodCall.MethodArguments[3] as Exception);

                    if (rendered != null)
                    {
                        return rendered;
                    }
                }
                catch (Exception)
                {
                    // fall back to ToString() below; a throwing formatter must never affect the application
                }
            }
        }

        return state?.ToString();
    }

    // The formatter is a Func<TState, Exception, string>, but TState (LoggerMessageState) isn't known at compile time.
    // Closing this generic method over TState once per formatter type gives a typed delegate, so each call is a plain
    // delegate invocation instead of Delegate.DynamicInvoke.
    private static string InvokeFormatter<TState>(Delegate formatter, object state, Exception exception)
    {
        return ((Func<TState, Exception, string>)formatter)((TState)state, exception);
    }

    private static Func<Delegate, object, Exception, string> CreateFormatterInvoker(Type formatterType)
    {
        try
        {
            if (!formatterType.IsGenericType || formatterType.GetGenericTypeDefinition() != typeof(Func<,,>))
            {
                return null;
            }

            var stateType = formatterType.GetGenericArguments()[0];

            return (Func<Delegate, object, Exception, string>)_invokeFormatterMethod
                .MakeGenericMethod(stateType)
                .CreateDelegate(typeof(Func<Delegate, object, Exception, string>));
        }
        catch (Exception)
        {
            // cached as null, so the message falls back to ToString() without retrying the reflection on every log call
            return null;
        }
    }

    private static Dictionary<string, object> GetContextData(MEL.ILogger logger, IAgent agent, object state = null)
    {
        var loggerType = logger.GetType();

        if (_contextDataNotSupportedByType.ContainsKey(loggerType)) // short circuit if we previously got an exception trying to access context data
        {
            return null;
        }

        try
        {
            var harvestedKvps = new Dictionary<string, object>();

            // MEL keeps an array of scope handlers. We can ask one of them for the current scope data.

            // Get the array of ScopeLoggers (logger.ScopeLoggers[])
            var getLoggersArrayFunc = _getLoggersArrayByType.GetOrAdd(loggerType, t => VisibilityBypasser.Instance.GeneratePropertyAccessor<dynamic>(t, "ScopeLoggers"));
            var loggers = getLoggersArrayFunc(logger);

            // The array can be null or empty when no provider captures scopes. There is then no scope data to read,
            // but the structured arguments in the state can still be harvested below.
            if (loggers != null && loggers.Length > 0)
            {
                // Get the last ScopeLogger in the array (logger.ScopeLoggers[loggers.Length-1])
                // If there is more than one scope logger, the last logger is the one with the ExternalScopeProvider set
                object lastLogger = loggers.GetValue(loggers.Length - 1);

                // Get the scope provider from that logger (logger.ScopeLoggers[loggers.Length-1].ExternalScopeProvider)
                var scopeProviderPI = _scopeProviderPropertyInfoByType.GetOrAdd(lastLogger.GetType(), t => t.GetProperty("ExternalScopeProvider"));
                var scopeProvider = scopeProviderPI.GetValue(lastLogger) as IExternalScopeProvider;

                // Get the context data
                scopeProvider?.ForEachScope((scopeObject, accumulatedKvps) =>
                {
                    if (scopeObject is IEnumerable<KeyValuePair<string, object>> kvps)
                    {
                        foreach (var kvp in kvps)
                        {
                            accumulatedKvps[kvp.Key] = kvp.Value; // use this notation to ensure we keep the last value in case nested scopes have the same key
                        }
                    }
                    else if (scopeObject is KeyValuePair<string, object> kvp)
                    {
                        accumulatedKvps[kvp.Key] = kvp.Value; // use this notation to ensure we keep the last value in case nested scopes have the same key
                    }
                    // Possibly handle case of IEnumerable<KeyValuePair<object, object>>, etc (not now though)
                }, harvestedKvps);
            }

            // Extract structured log message arguments from the TState state parameter.
            // For structured logging (e.g., _logger.LogInformation("User {UserId} did {Action}", userId, action)),
            // MEL's FormattedLogValues implements IReadOnlyList<KeyValuePair<string, object?>> containing
            // the individual named parameters. We merge these into context data so they appear as
            // separate log attributes in New Relic (e.g., context.UserId, context.Action).
            try
            {
                if (state is IEnumerable<KeyValuePair<string, object>> stateKvps)
                {
                    foreach (var kvp in stateKvps)
                    {
                        // Skip the "{OriginalFormat}" key — it's the message template string, not a parameter
                        if (kvp.Key == OriginalFormatKey)
                            continue;

                        if (kvp.Value != null)
                        {
                            harvestedKvps[kvp.Key] = kvp.Value;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                // Log once and continue — state extraction is best-effort and should not
                // prevent scope-based context data from being returned
                agent.Logger.Log(Level.Finest, e, "Unable to extract structured log message arguments from state.");
            }

            return harvestedKvps;
        }
        catch (Exception e)
        {
            agent.Logger.Log(Level.Warn, e, $"Unexpected exception while attempting to get context data. Context data is not supported for logger type {loggerType.FullName}.");
            _contextDataNotSupportedByType[loggerType] = true;
            return null;
        }
    }

    private AfterWrappedMethodDelegate DecorateLogMessage(MEL.ILogger logger, IAgent agent)
    {
        if (!agent.Configuration.LogDecoratorEnabled)
        {
            return Delegates.NoOp;
        }

        // uses the formatted metadata to make a single entry
        var formattedMetadata = LoggingHelpers.GetFormattedLinkingMetadata(agent);

        // get the handle so we can end the scope properly
        var handle = logger.BeginScope(new Dictionary<string, string>()
        {
            // using an underscore here to ensure we support serilog
            { "NR_LINKING", formattedMetadata }
        });

        return Delegates.GetDelegateFor(onComplete: () => handle?.Dispose());
    }
}
