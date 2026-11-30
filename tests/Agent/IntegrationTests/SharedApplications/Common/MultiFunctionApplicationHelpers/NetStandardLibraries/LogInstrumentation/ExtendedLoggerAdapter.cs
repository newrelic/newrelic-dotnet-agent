// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


#if NET11_0 || NET481_OR_GREATER

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace MultiFunctionApplicationHelpers.NetStandardLibraries.LogInstrumentation;

/// <summary>
/// Logs through Microsoft.Extensions.Telemetry's ExtendedLogger. EnableEnrichment() replaces the default
/// LoggerFactory with ExtendedLoggerFactory, whose loggers implement ILogger directly instead of deriving
/// from Microsoft.Extensions.Logging.Logger.
/// </summary>
internal class ExtendedLoggerAdapter : ILoggingAdapter
{
    private Microsoft.Extensions.Logging.ILogger _logger;

    // Held for the life of the process so the logger and its providers are never disposed while in use
    private ILoggerFactory _loggerFactory;

    public void Debug(string message)
    {
        _logger.LogDebug(message);
    }

    public void Info(string message)
    {
        _logger.LogInformation(message);
    }

    public void Warn(string message)
    {
        _logger.LogWarning(message);
    }

    public void Error(Exception exception)
    {
        _logger.LogError(exception, exception.Message);
    }

    public void ErrorNoMessage(Exception exception)
    {
        _logger.LogError(exception, string.Empty);
    }

    public void Fatal(string message)
    {
        _logger.LogCritical(message);
    }

    public void NoMessage()
    {
        _logger.LogTrace(string.Empty);
    }

    public void InfoWithContextDictionary(string message, Dictionary<string, object> context)
    {
        using (_logger.BeginScope(context))
        {
            _logger.LogInformation(message);
        }
    }

    public void InfoWithObjectParameter(string message, object param)
    {
        _logger.LogInformation(message, param);
    }

    public void InfoWithStructuredArgs(string messageTemplate, object[] args)
    {
        _logger.LogInformation(messageTemplate, args);
    }

    public void InfoWithStructuredArgsAndContextDictionary(string messageTemplate, object[] args, Dictionary<string, object> context)
    {
        using (_logger.BeginScope(context))
        {
            _logger.LogInformation(messageTemplate, args);
        }
    }

    public void LogMessageInNestedScopes()
    {
        using (var _ = _logger.BeginScope("{ScopeKey1}", "scopeValue1"))
        {
            _logger.LogInformation("Outer Scope");

            using (var __ = _logger.BeginScope("{ScopeKey1}", "scopeValue2"))
            {
                _logger.LogInformation("Inner Scope");
            }
        }
    }

    public void Configure()
    {
        CreateExtendedLogger(LogLevel.Debug);
    }

    public void ConfigureWithInfoLevelEnabled()
    {
        CreateExtendedLogger(LogLevel.Information);
    }

    public void ConfigurePatternLayoutAppenderForDecoration()
    {
        throw new NotSupportedException("Log decoration is not exercised for ExtendedLogger");
    }

    public void ConfigureJsonLayoutAppenderForDecoration()
    {
        throw new NotSupportedException("Log decoration is not exercised for ExtendedLogger");
    }

    /// <summary>
    /// Registers the logging provider(s) the ExtendedLoggerFactory will hand log messages to.
    /// </summary>
    protected virtual void AddProviders(ILoggingBuilder builder)
    {
        builder.AddSimpleConsole(options => options.IncludeScopes = true);
    }

    private void CreateExtendedLogger(LogLevel minimumLogLevel)
    {
        _loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(minimumLogLevel);
            AddProviders(builder);

            // Swaps in ExtendedLoggerFactory (Microsoft.Extensions.Telemetry)
            builder.EnableEnrichment();
        });

        // ILogger<T> is a thin wrapper that delegates to an inner logger created by the factory (an ExtendedLogger here),
        // which is the shape most applications use
        _logger = _loggerFactory.CreateLogger<LoggingTester>();

        // LoggerFactory.Create wraps the real factory, so the wrapped type isn't visible; verify via a non-generic logger
        var innerLoggerType = _loggerFactory.CreateLogger("ExtendedLoggerTypeCheck").GetType();
        if (innerLoggerType.Name != "ExtendedLogger")
        {
            throw new InvalidOperationException($"Expected the factory to create ExtendedLogger instances but got {innerLoggerType.FullName}");
        }
    }
}
#endif
