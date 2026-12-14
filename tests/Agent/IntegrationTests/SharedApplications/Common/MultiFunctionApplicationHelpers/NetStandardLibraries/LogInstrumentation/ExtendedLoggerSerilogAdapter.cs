// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


#if NET11_0 || NET481_OR_GREATER

using Microsoft.Extensions.Logging;
using Serilog;

namespace MultiFunctionApplicationHelpers.NetStandardLibraries.LogInstrumentation;

/// <summary>
/// ExtendedLogger with Serilog.Extensions.Logging as its provider. Serilog is a "known" MEL provider, so the agent
/// disables its Microsoft.Extensions.Logging instrumentation and relies on its Serilog instrumentation. If it fails to
/// notice the provider because ExtendedLoggerFactory registered it, every message is recorded twice.
/// </summary>
internal class ExtendedLoggerSerilogAdapter : ExtendedLoggerAdapter
{
    protected override void AddProviders(ILoggingBuilder builder)
    {
        var serilog = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .CreateLogger();

        builder.AddSerilog(serilog);
    }
}
#endif
