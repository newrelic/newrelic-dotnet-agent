// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.Configuration;
using NewRelic.Agent.Core.SharedInterfaces;
using NewRelic.Agent.Core.Utilities;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Telerik.JustMock;
using TestLogging = NewRelic.Agent.TestUtilities.Logging;
#if NETFRAMEWORK
using NewRelic.Agent.Core.SharedInterfaces.Web;
#else
using System.Runtime.InteropServices;
#endif

namespace NewRelic.Agent.Core.AgentHealth;

[TestFixture]
public class SupportDiagnosticsLoggerTests
{
    private const string Prefix = "Support diagnostics: ";
    private const string LicenseKey = "0123456789abcdef0123456789abcdef01234567";

    private IDnsStatic _dnsStatic;
    private IProcessStatic _processStatic;
    private IProcess _process;
    private IEnvironment _environment;
    private IConfiguration _configuration;
    private List<string> _applicationNames;
#if NETFRAMEWORK
    private IRegistryReader _registryReader;
    private IHttpRuntimeStatic _httpRuntimeStatic;
#endif

    private class TestableLogger : SupportDiagnosticsLogger
    {
        public bool Is64 { get; set; } = true;
        public AgentInfo Info { get; set; } = new AgentInfo { InstallType = "TestInstall" };

#if NETFRAMEWORK
        public TestableLogger(IDnsStatic dns, IProcessStatic process, IEnvironment environment, IRegistryReader registry, IHttpRuntimeStatic http)
            : base(dns, process, environment, registry, http) { }
#else
        public TestableLogger(IDnsStatic dns, IProcessStatic process, IEnvironment environment)
            : base(dns, process, environment) { }
#endif

        protected override bool Is64BitProcess() => Is64;
        protected override AgentInfo ReadAgentInfo() => Info;
    }

    [SetUp]
    public void SetUp()
    {
        _dnsStatic = Mock.Create<IDnsStatic>();
        Mock.Arrange(() => _dnsStatic.GetHostName()).Returns("myhost");

        _process = Mock.Create<IProcess>();
        Mock.Arrange(() => _process.MainModuleFileName).Returns(@"C:\apps\myapp.exe");
        _processStatic = Mock.Create<IProcessStatic>();
        Mock.Arrange(() => _processStatic.GetCurrentProcess()).Returns(_process);

        _environment = Mock.Create<IEnvironment>();
        Mock.Arrange(() => _environment.GetEnvironmentVariableFromList("APP_POOL_ID", "ASPNETCORE_IIS_APP_POOL_ID")).Returns("MyPool");

        _applicationNames = new List<string> { "App1", "App2" };

        _configuration = Mock.Create<IConfiguration>();
        Mock.Arrange(() => _configuration.ServerlessModeEnabled).Returns(false);
        Mock.Arrange(() => _configuration.NewRelicConfigFilePath).Returns(@"C:\nr\newrelic.config");
        Mock.Arrange(() => _configuration.AppSettingsConfigFilePath).Returns(@"C:\apps\app.config");
        Mock.Arrange(() => _configuration.ApplicationNames).Returns(_applicationNames);
        Mock.Arrange(() => _configuration.AgentLicenseKey).Returns(LicenseKey);
        Mock.Arrange(() => _configuration.CollectorHost).Returns("collector.example.com");
        Mock.Arrange(() => _configuration.CollectorPort).Returns(443);
        // JustMock returns "" for an unarranged string; ConnectionInfo treats only null as "no proxy".
        Mock.Arrange(() => _configuration.ProxyHost).Returns((string)null);
        Mock.Arrange(() => _configuration.HighSecurityModeEnabled).Returns(false);

#if NETFRAMEWORK
        _httpRuntimeStatic = Mock.Create<IHttpRuntimeStatic>();
        Mock.Arrange(() => _httpRuntimeStatic.AppDomainAppId).Returns("/LM/W3SVC/1/ROOT");

        _registryReader = Mock.Create<IRegistryReader>();
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(Arg.IsAny<string>(), Arg.IsAny<string>())).Returns(1);
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(@"Software\Microsoft\InetStp", "MajorVersion")).Returns(10);
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(@"Software\Microsoft\InetStp", "MinorVersion")).Returns(0);
#endif
    }

    private TestableLogger CreateLogger() =>
#if NETFRAMEWORK
        new TestableLogger(_dnsStatic, _processStatic, _environment, _registryReader, _httpRuntimeStatic);
#else
        new TestableLogger(_dnsStatic, _processStatic, _environment);
#endif

    private static JObject LogAndParse(SupportDiagnosticsLogger logger, IConfiguration configuration, out TestLogging logging)
    {
        logging = new TestLogging();
        logger.Log(configuration);
        return ParseSingleLine(logging);
    }

    private JObject LogAndParse(Action<TestableLogger> customize = null)
    {
        var logger = CreateLogger();
        customize?.Invoke(logger);
        return LogAndParse(logger, _configuration, out _);
    }

    // Other code (for example the AgentInstallConfiguration static constructor) may log at DEBUG during a test,
    // so count only the events that start with the prefix.
    private static JObject ParseSingleLine(TestLogging logging)
    {
        var lines = logging.ToString()
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith(Prefix))
            .ToList();
        Assert.That(lines.Count, Is.EqualTo(1), logging.ToString());
        return JObject.Parse(lines[0].Substring(Prefix.Length));
    }

    private static List<string> Keys(JObject json) => json.Properties().Select(p => p.Name).ToList();

    private static string Str(JObject json, string key) => (string)json[key];

#if NETFRAMEWORK
    private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static List<string> ExpectedKeys(bool serverless, bool appPool = true, bool iis = true)
#else
    private static List<string> ExpectedKeys(bool serverless, bool appPool = true)
#endif
    {
        var keys = new List<string>();
#if NETFRAMEWORK
        keys.AddRange(new[] { "targetFramework", "dotnetFrameworkVersion" });
#else
        keys.Add("dotnetRuntime");
#endif
        keys.AddRange(new[] { "hostName", "osVersion", "processPath", "processBitness" });
        if (appPool)
            keys.Add("appPoolId");
#if NETFRAMEWORK
        if (iis)
            keys.Add("iisVersion");
#endif
        keys.AddRange(new[] { "installType", "newrelicConfigPath", "appConfigPath", "appNames" });
        if (!serverless)
            keys.AddRange(new[] { "licenseKey", "collectorTarget" });
        keys.Add("securityProtocol");
#if NETFRAMEWORK
        keys.AddRange(new[]
        {
            "registryView", "schUseStrongCrypto", "systemDefaultTlsVersions",
            "schannelTls12ClientEnabled", "schannelTls12ClientDisabledByDefault",
            "schannelTls13ClientEnabled", "schannelTls13ClientDisabledByDefault"
        });
#endif
        return keys;
    }

    private static IEnumerable<string> ThrowingEnumeration()
    {
        yield return "App1";
        throw new InvalidOperationException("boom");
    }

    // ---- both runtimes ----

    [Test]
    public void Log_WritesExactlyOneInfoEvent_WithParseableJson()
    {
        var logger = CreateLogger();

        var json = LogAndParse(logger, _configuration, out var logging);

        Assert.Multiple(() =>
        {
            Assert.That(logging.InfoCount, Is.EqualTo(1));
            Assert.That(json.Type, Is.EqualTo(JTokenType.Object));
        });
    }

    [Test]
    public void Log_NormalMode_WritesKeysInItemTableOrder()
    {
        var json = LogAndParse();

        Assert.That(Keys(json), Is.EqualTo(ExpectedKeys(serverless: false)));
    }

    [Test]
    public void Log_ServerlessMode_LeavesOutLicenseKeyAndCollectorTarget()
    {
        Mock.Arrange(() => _configuration.ServerlessModeEnabled).Returns(true);

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(json), Is.EqualTo(ExpectedKeys(serverless: true)));
        });
    }

    [Test]
    public void Log_ServerlessMode_DoesNotReadTheLicenseKey()
    {
        Mock.Arrange(() => _configuration.ServerlessModeEnabled).Returns(true);
        Mock.Arrange(() => _configuration.AgentLicenseKey).Throws(new InvalidOperationException("must not be read"));

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Mock.Assert(() => _configuration.AgentLicenseKey, Occurs.Never());
            Assert.That(json.ContainsKey("licenseKey"), Is.False);
        });
    }

    [Test]
    public void Log_NormalMode_WritesObfuscatedLicenseKeyAndCollectorTarget()
    {
        var json = LogAndParse(CreateLogger(), _configuration, out var logging);

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "licenseKey"), Is.EqualTo(Strings.ObfuscateLicenseKey(LicenseKey)));
            Assert.That(logging.ToString(), Does.Not.Contain(LicenseKey));
            Assert.That(Str(json, "collectorTarget"), Is.EqualTo("collector.example.com:443"));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    public void Log_EmptyLicenseKey_WritesNull(string key)
    {
        Mock.Arrange(() => _configuration.AgentLicenseKey).Returns(key);

        var json = LogAndParse();

        Assert.That(json["licenseKey"].Type, Is.EqualTo(JTokenType.Null));
    }

    [Test]
    public void Log_ProxyCredentials_AreNotWritten()
    {
        Mock.Arrange(() => _configuration.ProxyHost).Returns("https://proxyuser:proxysecret@proxy.example");
        Mock.Arrange(() => _configuration.ProxyPort).Returns(8080);
        Mock.Arrange(() => _configuration.ProxyUsername).Returns("proxyuser");
        Mock.Arrange(() => _configuration.ProxyPassword).Returns("proxysecret");
        Mock.Arrange(() => _configuration.ProxyDomain).Returns("corpdomain");
        var logger = CreateLogger();

        var json = LogAndParse(logger, _configuration, out var logging);

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "collectorTarget"), Is.EqualTo("collector.example.com:443 (Proxy: proxy.example:8080)"));
            Assert.That(logging.ToString(), Does.Not.Contain("proxyuser"));
            Assert.That(logging.ToString(), Does.Not.Contain("proxysecret"));
            Assert.That(logging.ToString(), Does.Not.Contain("corpdomain"));
        });
    }

    [Test]
    public void Log_WritesItemValues()
    {
        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "hostName"), Is.EqualTo("myhost"));
            Assert.That(Str(json, "osVersion"), Is.EqualTo(System.Environment.OSVersion.VersionString));
            Assert.That(Str(json, "processPath"), Is.EqualTo(@"C:\apps\myapp.exe"));
            Assert.That(Str(json, "processBitness"), Is.EqualTo("64-bit"));
            Assert.That(Str(json, "appPoolId"), Is.EqualTo("MyPool"));
            Assert.That(Str(json, "newrelicConfigPath"), Is.EqualTo(@"C:\nr\newrelic.config"));
            Assert.That(Str(json, "appConfigPath"), Is.EqualTo(@"C:\apps\app.config"));
            Assert.That(json["appNames"].Select(t => (string)t), Is.EqualTo(new[] { "App1", "App2" }));
            Assert.That(Str(json, "securityProtocol"), Is.Not.Null.And.Not.Empty);
        });
    }

    [Test]
    public void Log_Is32BitProcess_WritesBitness32()
    {
        var json = LogAndParse(l => l.Is64 = false);

        Assert.That(Str(json, "processBitness"), Is.EqualTo("32-bit"));
    }

    [Test]
    public void Log_DefaultSeams_UseTheRealProcessBitnessAndInstallInfo()
    {
#if NETFRAMEWORK
        var logger = new SupportDiagnosticsLogger(_dnsStatic, _processStatic, _environment, _registryReader, _httpRuntimeStatic);
#else
        var logger = new SupportDiagnosticsLogger(_dnsStatic, _processStatic, _environment);
#endif

        var json = LogAndParse(logger, _configuration, out _);

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "processBitness"), Is.EqualTo(System.Environment.Is64BitProcess ? "64-bit" : "32-bit"));
            Assert.That(Str(json, "installType"), Is.EqualTo(AgentInstallConfiguration.AgentInfo?.ToString() ?? "Unknown"));
        });
    }

    [Test]
    public void Log_InstallTypeSet_WritesAgentInfoText()
    {
        var json = LogAndParse(l => l.Info = new AgentInfo { InstallType = "MSI", AzureSiteExtension = true });

        Assert.That(Str(json, "installType"), Is.EqualTo("MSISiteExtension"));
    }

    [Test]
    public void Log_InstallInfoMissing_WritesUnknown()
    {
        var json = LogAndParse(l => l.Info = null);

        Assert.That(Str(json, "installType"), Is.EqualTo("Unknown"));
    }

    [TestCase(null)]
    [TestCase("")]
    public void Log_NullOrEmptyValue_WritesNull(string value)
    {
        Mock.Arrange(() => _configuration.NewRelicConfigFilePath).Returns(value);

        var json = LogAndParse();

        Assert.That(json["newrelicConfigPath"].Type, Is.EqualTo(JTokenType.Null));
    }

    [Test]
    public void Log_SourceThrows_WritesUnavailableAndLaterKeysStillAppear()
    {
        Mock.Arrange(() => _dnsStatic.GetHostName()).Throws(new InvalidOperationException("boom"));

        var json = LogAndParse(CreateLogger(), _configuration, out var logging);

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "hostName"), Is.EqualTo("unavailable"));
            Assert.That(logging.HasMessage("Unable to read support diagnostics item hostName."), Is.True);
            Assert.That(logging.HasErrorMessageThatContains("boom"), Is.True);
            Assert.That(Str(json, "osVersion"), Is.EqualTo(System.Environment.OSVersion.VersionString));
            Assert.That(Keys(json), Is.EqualTo(ExpectedKeys(serverless: false)));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    public void Log_AppPoolIdMissing_LeavesTheKeyOut(string value)
    {
        Mock.Arrange(() => _environment.GetEnvironmentVariableFromList("APP_POOL_ID", "ASPNETCORE_IIS_APP_POOL_ID")).Returns(value);

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(json.ContainsKey("appPoolId"), Is.False);
            Assert.That(Keys(json), Is.EqualTo(ExpectedKeys(serverless: false, appPool: false)));
        });
    }

    [Test]
    public void Log_AppPoolIdSourceThrows_WritesUnavailable()
    {
        Mock.Arrange(() => _environment.GetEnvironmentVariableFromList("APP_POOL_ID", "ASPNETCORE_IIS_APP_POOL_ID")).Throws(new InvalidOperationException("boom"));

        var json = LogAndParse();

        Assert.That(Str(json, "appPoolId"), Is.EqualTo("unavailable"));
    }

    [Test]
    public void Log_InfoDisabled_ReadsNothingAndWritesNothing()
    {
        try
        {
            global::NewRelic.Agent.Extensions.Logging.Log.Initialize(new global::NewRelic.Agent.Extensions.Logging.NoOpLogger());

            CreateLogger().Log(_configuration);

            Mock.Assert(() => _configuration.ServerlessModeEnabled, Occurs.Never());
            Mock.Assert(() => _configuration.ApplicationNames, Occurs.Never());
        }
        finally
        {
            using var _ = new TestLogging(); // restores a real logger for later tests
        }
    }

    [Test]
    public void Log_NoAppNames_WritesEmptyArray()
    {
        Mock.Arrange(() => _configuration.ApplicationNames).Returns(new List<string>());

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(json["appNames"].Type, Is.EqualTo(JTokenType.Array));
            Assert.That(json["appNames"].Count(), Is.EqualTo(0));
        });
    }

    [Test]
    public void Log_AppNamesNull_WritesNull()
    {
        Mock.Arrange(() => _configuration.ApplicationNames).Returns((IEnumerable<string>)null);

        var json = LogAndParse();

        Assert.That(json["appNames"].Type, Is.EqualTo(JTokenType.Null));
    }

    [Test]
    public void Log_AppNamesSourceThrows_WritesUnavailable()
    {
        Mock.Arrange(() => _configuration.ApplicationNames).Throws(new InvalidOperationException("boom"));

        var json = LogAndParse(CreateLogger(), _configuration, out var logging);

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "appNames"), Is.EqualTo("unavailable"));
            Assert.That(logging.HasMessage("Unable to read support diagnostics item appNames."), Is.True);
            Assert.That(logging.HasErrorMessageThatContains("boom"), Is.True);
            Assert.That(Keys(json), Is.EqualTo(ExpectedKeys(serverless: false)));
        });
    }

    [Test]
    public void Log_AppNamesEnumerationThrows_WritesUnavailable()
    {
        Mock.Arrange(() => _configuration.ApplicationNames).Returns(ThrowingEnumeration());

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "appNames"), Is.EqualTo("unavailable"));
            Assert.That(Keys(json), Is.EqualTo(ExpectedKeys(serverless: false)));
        });
    }

    [Test]
    public void Log_ValueWithQuotesBackslashesAndDoubleBraces_RoundTripsExactly()
    {
        const string tricky = "C:\\apps\\\"my{{app}}\"\\run.exe";
        Mock.Arrange(() => _process.MainModuleFileName).Returns(tricky);
        Mock.Arrange(() => _configuration.ApplicationNames).Returns(new List<string> { "App {{0}} \"quoted\" back\\slash" });

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "processPath"), Is.EqualTo(tricky));
            Assert.That((string)json["appNames"][0], Is.EqualTo("App {{0}} \"quoted\" back\\slash"));
        });
    }

    [Test]
    public void Log_IsTheSame_WithHighSecurityModeOnAndOff()
    {
        Mock.Arrange(() => _configuration.HighSecurityModeEnabled).Returns(false);
        var off = LogAndParse();

        Mock.Arrange(() => _configuration.HighSecurityModeEnabled).Returns(true);
        var on = LogAndParse();

        Assert.That(JToken.DeepEquals(on, off), Is.True, $"on: {on}{System.Environment.NewLine}off: {off}");
    }

#if NETFRAMEWORK
    // ---- .NET Framework only ----

    [Test]
    public void Log_WritesFrameworkItems_AndNoRuntimeItem()
    {
        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "targetFramework"), Is.EqualTo(NullIfEmpty(AppDomain.CurrentDomain.SetupInformation.TargetFrameworkName)));
            Assert.That(Str(json, "dotnetFrameworkVersion"), Is.EqualTo(AgentInstallConfiguration.DotnetFrameworkVersion.ToString()));
            Assert.That(json.ContainsKey("dotnetRuntime"), Is.False);
        });
    }

    [Test]
    public void Log_RegistryValues_AreWrittenAsInvariantText()
    {
        const string dotNetKey = @"SOFTWARE\Microsoft\.NETFramework\v4.0.30319";
        const string tls12 = @"SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client";
        const string tls13 = @"SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.3\Client";
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(dotNetKey, "SchUseStrongCrypto")).Returns(1);
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(dotNetKey, "SystemDefaultTlsVersions")).Returns(0);
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(tls12, "Enabled")).Returns(4294967295L);
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(tls12, "DisabledByDefault")).Returns(0);
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(tls13, "Enabled")).Returns("unexpected text");
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(tls13, "DisabledByDefault")).Returns(1);

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "schUseStrongCrypto"), Is.EqualTo("1"));
            Assert.That(Str(json, "systemDefaultTlsVersions"), Is.EqualTo("0"));
            Assert.That(Str(json, "schannelTls12ClientEnabled"), Is.EqualTo("4294967295"));
            Assert.That(Str(json, "schannelTls12ClientDisabledByDefault"), Is.EqualTo("0"));
            Assert.That(Str(json, "schannelTls13ClientEnabled"), Is.EqualTo("unexpected text"));
            Assert.That(Str(json, "schannelTls13ClientDisabledByDefault"), Is.EqualTo("1"));
        });
    }

    [Test]
    public void Log_RegistryValuesMissing_WriteNullAndLeaveIisVersionOut()
    {
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(Arg.IsAny<string>(), Arg.IsAny<string>())).Returns((object)null);

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            foreach (var key in new[] { "schUseStrongCrypto", "systemDefaultTlsVersions", "schannelTls12ClientEnabled", "schannelTls12ClientDisabledByDefault", "schannelTls13ClientEnabled", "schannelTls13ClientDisabledByDefault" })
            {
                Assert.That(json[key].Type, Is.EqualTo(JTokenType.Null), key);
            }
            Assert.That(json.ContainsKey("iisVersion"), Is.False);
        });
    }

    [Test]
    public void Log_RegistryReadThrows_WritesUnavailableAndContinues()
    {
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(Arg.IsAny<string>(), Arg.IsAny<string>())).Throws(new UnauthorizedAccessException());

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "iisVersion"), Is.EqualTo("unavailable"));
            Assert.That(Str(json, "schUseStrongCrypto"), Is.EqualTo("unavailable"));
            Assert.That(Str(json, "schannelTls13ClientDisabledByDefault"), Is.EqualTo("unavailable"));
            Assert.That(Keys(json), Is.EqualTo(ExpectedKeys(serverless: false)));
        });
    }

    [TestCase(true, "64-bit")]
    [TestCase(false, "32-bit")]
    public void Log_RegistryView_FollowsProcessBitness(bool is64Bit, string expected)
    {
        var json = LogAndParse(l => l.Is64 = is64Bit);

        Assert.That(Str(json, "registryView"), Is.EqualTo(expected));
    }

    [Test]
    public void Log_WebApp_WritesIisVersionAsMajorDotMinor()
    {
        var json = LogAndParse();

        Assert.That(Str(json, "iisVersion"), Is.EqualTo("10.0"));
    }

    [Test]
    public void Log_NotWebApp_LeavesIisVersionOutAndReadsNoIisKey()
    {
        Mock.Arrange(() => _httpRuntimeStatic.AppDomainAppId).Returns((string)null);

        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(json), Is.EqualTo(ExpectedKeys(serverless: false, iis: false)));
            Mock.Assert(() => _registryReader.GetLocalMachineValue(@"Software\Microsoft\InetStp", Arg.IsAny<string>()), Occurs.Never());
        });
    }

    [TestCase("MajorVersion")]
    [TestCase("MinorVersion")]
    public void Log_IisVersionValueMissing_LeavesTheKeyOut(string missingValue)
    {
        Mock.Arrange(() => _registryReader.GetLocalMachineValue(@"Software\Microsoft\InetStp", missingValue)).Returns((object)null);

        var json = LogAndParse();

        Assert.That(json.ContainsKey("iisVersion"), Is.False);
    }
#else
    // ---- .NET Core only ----

    [Test]
    public void Log_WritesRuntimeItem_AndNoFrameworkOrRegistryItems()
    {
        var json = LogAndParse();

        Assert.Multiple(() =>
        {
            Assert.That(Str(json, "dotnetRuntime"), Is.EqualTo(RuntimeInformation.FrameworkDescription));
            Assert.That(json.ContainsKey("targetFramework"), Is.False);
            Assert.That(json.ContainsKey("iisVersion"), Is.False);
            Assert.That(json.ContainsKey("registryView"), Is.False);
            Assert.That(json.Properties().Any(p => p.Name.StartsWith("sch")), Is.False);
        });
    }
#endif
}
