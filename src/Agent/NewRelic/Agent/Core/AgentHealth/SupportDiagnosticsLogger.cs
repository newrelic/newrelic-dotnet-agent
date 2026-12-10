// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NewRelic.Agent.Configuration;
using NewRelic.Agent.Core.DataTransport;
using NewRelic.Agent.Core.SharedInterfaces;
using NewRelic.Agent.Core.Utilities;
using Newtonsoft.Json;
using AgentLog = NewRelic.Agent.Extensions.Logging.Log;
#if NETFRAMEWORK
using NewRelic.Agent.Core.SharedInterfaces.Web;
#else
using System.Runtime.InteropServices;
#endif

namespace NewRelic.Agent.Core.AgentHealth;

public interface ISupportDiagnosticsLogger
{
    /// <summary>
    /// Writes one INFO line, "Support diagnostics: {json}". Called one time for each agent instance, at startup.
    /// </summary>
    void Log(IConfiguration configuration);
}

public class SupportDiagnosticsLogger : ISupportDiagnosticsLogger
{
    private const string Unavailable = "unavailable";
#if NETFRAMEWORK
    private const string InetStpKey = @"Software\Microsoft\InetStp";
    private const string DotNetFrameworkKey = @"SOFTWARE\Microsoft\.NETFramework\v4.0.30319";
    private const string Tls12ClientKey = @"SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client";
    private const string Tls13ClientKey = @"SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.3\Client";
#endif

    private readonly IDnsStatic _dnsStatic;
    private readonly IProcessStatic _processStatic;
    private readonly IEnvironment _environment;
#if NETFRAMEWORK
    private readonly IRegistryReader _registryReader;
    private readonly IHttpRuntimeStatic _httpRuntimeStatic;

    public SupportDiagnosticsLogger(IDnsStatic dnsStatic, IProcessStatic processStatic, IEnvironment environment, IRegistryReader registryReader, IHttpRuntimeStatic httpRuntimeStatic)
    {
        _dnsStatic = dnsStatic;
        _processStatic = processStatic;
        _environment = environment;
        _registryReader = registryReader;
        _httpRuntimeStatic = httpRuntimeStatic;
    }
#else
    public SupportDiagnosticsLogger(IDnsStatic dnsStatic, IProcessStatic processStatic, IEnvironment environment)
    {
        _dnsStatic = dnsStatic;
        _processStatic = processStatic;
        _environment = environment;
    }
#endif

    public void Log(IConfiguration configuration)
    {
        // The line is INFO; skip every read when INFO is off.
        if (!AgentLog.IsInfoEnabled)
            return;

        var serverlessModeEnabled = configuration.ServerlessModeEnabled;

        using var stringWriter = new StringWriter(CultureInfo.InvariantCulture);
        using var writer = new JsonTextWriter(stringWriter);

        writer.WriteStartObject();

#if NETFRAMEWORK
        WriteItem(writer, "targetFramework", () => AppDomain.CurrentDomain.SetupInformation.TargetFrameworkName);
        WriteItem(writer, "dotnetFrameworkVersion", () => AgentInstallConfiguration.DotnetFrameworkVersion.ToString());
#else
        WriteItem(writer, "dotnetRuntime", () => RuntimeInformation.FrameworkDescription);
#endif
        WriteItem(writer, "hostName", () => _dnsStatic.GetHostName());
        WriteItem(writer, "osVersion", () => System.Environment.OSVersion.VersionString);
        WriteItem(writer, "processPath", () => _processStatic.GetCurrentProcess().MainModuleFileName);
        WriteItem(writer, "processBitness", GetBitness);
        WriteOptionalItem(writer, "appPoolId", () => _environment.GetEnvironmentVariableFromList("APP_POOL_ID", "ASPNETCORE_IIS_APP_POOL_ID"));
#if NETFRAMEWORK
        WriteOptionalItem(writer, "iisVersion", GetIisVersion);
#endif
        WriteItem(writer, "installType", () => ReadAgentInfo()?.ToString() ?? "Unknown");
        WriteItem(writer, "newrelicConfigPath", () => configuration.NewRelicConfigFilePath);
        WriteItem(writer, "appConfigPath", () => configuration.AppSettingsConfigFilePath);
        WriteApplicationNames(writer, configuration);

        if (!serverlessModeEnabled)
        {
            WriteItem(writer, "licenseKey", () => Strings.ObfuscateLicenseKey(configuration.AgentLicenseKey));
            WriteItem(writer, "collectorTarget", () => new ConnectionInfo(configuration).ToString());
        }

        WriteItem(writer, "securityProtocol", () => System.Net.ServicePointManager.SecurityProtocol.ToString());

#if NETFRAMEWORK
        WriteItem(writer, "registryView", GetBitness);
        WriteRegistryItem(writer, "schUseStrongCrypto", DotNetFrameworkKey, "SchUseStrongCrypto");
        WriteRegistryItem(writer, "systemDefaultTlsVersions", DotNetFrameworkKey, "SystemDefaultTlsVersions");
        WriteRegistryItem(writer, "schannelTls12ClientEnabled", Tls12ClientKey, "Enabled");
        WriteRegistryItem(writer, "schannelTls12ClientDisabledByDefault", Tls12ClientKey, "DisabledByDefault");
        WriteRegistryItem(writer, "schannelTls13ClientEnabled", Tls13ClientKey, "Enabled");
        WriteRegistryItem(writer, "schannelTls13ClientDisabledByDefault", Tls13ClientKey, "DisabledByDefault");
#endif

        writer.WriteEndObject();
        writer.Flush();

        AgentLog.Info("Support diagnostics: {Details:l}", stringWriter.ToString());
    }

    // Test seams: a test subclass overrides these two static reads.
    protected virtual bool Is64BitProcess() => System.Environment.Is64BitProcess;

    protected virtual AgentInfo ReadAgentInfo() => AgentInstallConfiguration.AgentInfo;

    private string GetBitness() => Is64BitProcess() ? "64-bit" : "32-bit";

#if NETFRAMEWORK
    private string GetIisVersion()
    {
        // Same rule as Environment: only web apps have an AppDomainAppId.
        if (_httpRuntimeStatic.AppDomainAppId == null)
            return null;

        var major = ReadRegistryText(InetStpKey, "MajorVersion");
        var minor = ReadRegistryText(InetStpKey, "MinorVersion");

        return string.IsNullOrEmpty(major) || string.IsNullOrEmpty(minor) ? null : major + "." + minor;
    }

    private void WriteRegistryItem(JsonWriter writer, string key, string subKey, string valueName) =>
        WriteItem(writer, key, () => ReadRegistryText(subKey, valueName));

    private string ReadRegistryText(string subKey, string valueName) =>
        Convert.ToString(_registryReader.GetLocalMachineValue(subKey, valueName), CultureInfo.InvariantCulture);
#endif

    private static void WriteApplicationNames(JsonWriter writer, IConfiguration configuration)
    {
        writer.WritePropertyName("appNames");

        List<string> names;
        try
        {
            names = configuration.ApplicationNames?.ToList();
        }
        catch (Exception exception)
        {
            LogUnavailable("appNames", exception);
            writer.WriteValue(Unavailable);
            return;
        }

        if (names == null)
        {
            writer.WriteNull();
            return;
        }

        writer.WriteStartArray();
        foreach (var name in names)
        {
            writer.WriteValue(name);
        }
        writer.WriteEndArray();
    }

    private static void WriteItem(JsonWriter writer, string key, Func<string> getter)
    {
        writer.WritePropertyName(key);
        writer.WriteValue(ReadItem(key, getter));
    }

    private static void WriteOptionalItem(JsonWriter writer, string key, Func<string> getter)
    {
        var value = ReadItem(key, getter);
        if (value == null)
            return;

        writer.WritePropertyName(key);
        writer.WriteValue(value);
    }

    private static string ReadItem(string key, Func<string> getter)
    {
        try
        {
            var value = getter();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch (Exception exception)
        {
            LogUnavailable(key, exception);
            return Unavailable;
        }
    }

    private static void LogUnavailable(string key, Exception exception) =>
        AgentLog.Debug(exception, "Unable to read support diagnostics item {Key:l}.", key);
}
