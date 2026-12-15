// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using NewRelic.Agent.Tests.TestSerializationHelpers.Models;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.OtelDistro;

// A Labs/FIT-style module in OTel distro mode (spike 03 part 5): a third-party IWrapper assembly and its instrumentation
// XML dropped into the agent home's top-level extensions folder before the app starts. One point names its wrapper in
// the XML (picked by name); the other names none (picked by the wrapper's own CanWrap). The XML is customer XML, so the
// distro precedence (NR shipped > OTel built-in > customer XML) applies; the targets are plain test methods nothing else
// owns. .NET uses CoreOldest (net10): OTel v1.18.0 has no net11. This namespace is deliberately not in integration_all
// (.github/workflows/test_selection.yml): not run by CI until the distro is packaged. Requires NR_DEV_OTEL_HOME.
// The wrapper is not built with the test solution: LabsTestWrapperBuild builds it at test time, once per test process,
// against the installed agent home's NewRelic.Agent.Extensions.dll, so the test build needs no agent home.

[Trait("Platform", "WindowsOnly")]
public class LabsModuleDistroTestsCoreOldest : LabsModuleDistroTestsBase<ConsoleDynamicMethodFixtureCoreOldestDistro>
{
    public LabsModuleDistroTestsCoreOldest(ConsoleDynamicMethodFixtureCoreOldestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class LabsModuleDistroTestsFWLatest : LabsModuleDistroTestsBase<ConsoleDynamicMethodFixtureFWLatestDistro>
{
    public LabsModuleDistroTestsFWLatest(ConsoleDynamicMethodFixtureFWLatestDistro fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

public abstract class LabsModuleDistroTestsBase<TFixture> : NewRelicIntegrationTest<TFixture> where TFixture : ConsoleDynamicMethodFixture
{
    private const string WrapperNamespace = "NewRelic.Agent.IntegrationTests.LabsTestWrapper";
    private const string NameMatchTransactionName = "OtherTransaction/Custom/LabsTest/NameMatch";
    private const string NoNameSegmentMetricName = "Custom/LabsTestNoName";
    private const string NameMatchSegmentMetricName = "DotNet/LabsTest/NameMatch";

    // WrapperService: an IsTransactionRequired wrapper outside a transaction is skipped, and the no-op transaction logs
    // "Trx Noop: No transaction, skipping method {type}.{method}({signature})".
    private const string NoNameSkippedOutsideTransactionRegex = AgentLogBase.FinestLogLinePrefixRegex + @"Trx Noop: No transaction, skipping method MultiFunctionApplicationHelpers\.Libraries\.LabsTargets\.NoNameTarget\(\)";

    // DistroXmlRuntimeDiagnostics.ReportApplied: both Labs points applied, none suppressed or unsupported.
    private const string LabsPointsAppliedRegex = AgentLogBase.InfoLogLinePrefixRegex + @"OTel distro mode: custom instrumentation applied: 2 added, 0 removed, 0 edited, 0 suppressed by precedence, 0 unsupported\.";

    // TransactionTransformer: "Transaction {guid} ({metric name}) transform completed." for the name-match transaction.
    private const string NameMatchTransformedRegex = AgentLogBase.FinestLogLinePrefixRegex + @"Transaction .* \(OtherTransaction/Custom/LabsTest/NameMatch\) transform completed\.";

    protected readonly TFixture Fixture;

    protected LabsModuleDistroTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        Fixture = fixture;
        Fixture.TestLogger = output;
        Fixture.SetTimeout(TimeSpan.FromMinutes(3));

        // The no-name target runs once inside the name-match transaction (NameMatchTarget calls it), then once outside
        // any transaction, where its IsTransactionRequired wrapper must not run.
        Fixture.AddCommand("LabsTargets RunNameMatch");
        Fixture.AddCommand("LabsTargets RunNoNameOnly");

        // AddActions (not Actions): Actions replaces the ConsoleDynamicMethodFixture's own exercise step, which is what
        // sends the queued commands to the app, so the commands would never run.
        Fixture.AddActions
        (
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(Fixture.DestinationNewRelicConfigFilePath);
                configModifier.SetLogLevel("finest");
                configModifier.ConfigureFasterMetricsHarvestCycle(10);

                // Only the wrapper assembly and its XML, at the top level of extensions/ (the only folder the extension
                // loader scans), before the app starts. Never NewRelic.Agent.Extensions.dll, never the wrapper's doc XML.
                var wrapperOutputDirectoryPath = LabsTestWrapperBuild.GetOutputDirectoryPath();
                CopyToExtensions(wrapperOutputDirectoryPath, LabsTestWrapperBuild.WrapperAssemblyFileName);
                CopyToExtensions(wrapperOutputDirectoryPath, LabsTestWrapperBuild.WrapperXmlFileName);
            },
            exerciseApplication: () =>
            {
                Fixture.AgentLog.WaitForLogLine(NameMatchTransformedRegex, TimeSpan.FromMinutes(2));

                // A metric and a transaction-event harvest that started after the transaction was transformed.
                var metricHarvests = Fixture.AgentLog.TryGetLogLines(AgentLogBase.MetricDataLogLineRegex).Count();
                var eventHarvests = Fixture.AgentLog.TryGetLogLines(AgentLogBase.AnalyticsEventDataLogLineRegex).Count();
                Fixture.AgentLog.WaitForLogLines(AgentLogBase.MetricDataLogLineRegex, TimeSpan.FromMinutes(1), metricHarvests + 1);
                Fixture.AgentLog.WaitForLogLines(AgentLogBase.AnalyticsEventDataLogLineRegex, TimeSpan.FromMinutes(2), eventHarvests + 1);
            }
        );

        Fixture.Initialize();
    }

    [Fact]
    public void NameMatchWrapper_PickedByName()
    {
        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = NameMatchTransactionName, CallCountAllHarvests = 1 },
            // The method segment the name-match wrapper starts inside its own transaction.
            new Assertions.ExpectedMetric { metricName = NameMatchSegmentMetricName, metricScope = NameMatchTransactionName, CallCountAllHarvests = 1 }
        };

        Assertions.MetricsExist(expectedMetrics, Fixture.AgentLog.GetMetrics());
    }

    [Fact]
    public void NoNameWrapper_PickedByCanWrap()
    {
        var metrics = Fixture.AgentLog.GetMetrics().ToList();

        // Only the Labs no-name wrapper makes this segment and this attribute (a DefaultWrapper pick would not).
        var expectedMetrics = new List<Assertions.ExpectedMetric>
        {
            new Assertions.ExpectedMetric { metricName = NoNameSegmentMetricName, metricScope = NameMatchTransactionName, CallCountAllHarvests = 1 },
            // Only the in-transaction call is counted. On its own this would also hold if the out-of-transaction
            // call never reached the wrapper, so the skip line below is what shows IsTransactionRequired was honoured.
            new Assertions.ExpectedMetric { metricName = NoNameSegmentMetricName, CallCountAllHarvests = 1 }
        };

        var transactionEvent = Fixture.AgentLog.TryGetTransactionEvent(NameMatchTransactionName);

        // The RunNoNameOnly call reached the Labs wrapper outside any transaction and was skipped.
        var skippedOutsideTransaction = Fixture.AgentLog.TryGetLogLines(NoNameSkippedOutsideTransactionRegex).Count();

        NrAssert.Multiple
        (
            () => Assertions.MetricsExist(expectedMetrics, metrics),
            () => Assert.Equal(1, skippedOutsideTransaction),
            () => Assert.NotNull(transactionEvent),
            () => Assertions.TransactionEventHasAttributes(new Dictionary<string, string> { { "labsTestNoName", "fired" } }, TransactionEventAttributeType.User, transactionEvent)
        );
    }

    [Fact]
    public void LabsWrapperAssembly_LoadedFromExtensions()
    {
        // ExtensionsLoader has no per-assembly load line. WrapperMap's finest "WrapperMap has NonDefaultWrappers: ..." lists
        // every wrapper instantiated from the scanned extension assemblies, so both Labs wrappers in it prove the load.
        var nonDefaultWrappersLine = Fixture.AgentLog.TryGetLogLine(AgentLogBase.FinestLogLinePrefixRegex + @"WrapperMap has NonDefaultWrappers: (.*)");

        // Load failures: ExtensionsLoader's Warn "An exception occurred while loading an extension" carries a
        // TypeInstantiator exception naming the assembly ("Error occurred while loading types from <assembly>") or the
        // type ("An exception was thrown while constructing an instance of type <type>").
        var loadFailureLines = Fixture.AgentLog.TryGetLogLines(@"(Error occurred while loading types from|An exception was thrown while constructing an instance of type) " + Regex.Escape(WrapperNamespace)).ToList();

        NrAssert.Multiple
        (
            () => Assert.NotNull(nonDefaultWrappersLine),
            () => Assert.Contains(WrapperNamespace + ".LabsTestNameMatchWrapper", nonDefaultWrappersLine?.Groups[1].Value ?? string.Empty),
            () => Assert.Contains(WrapperNamespace + ".LabsTestNoNameWrapper", nonDefaultWrappersLine?.Groups[1].Value ?? string.Empty),
            () => Assert.Empty(loadFailureLines)
        );
    }

    [Fact]
    public void NoPrecedenceSuppression_ForLabsTargets()
    {
        // DistroXmlRuntimeDiagnostics.ReportPrecedenceSuppressed text for any point on LabsTargets.
        var suppressedLines = Fixture.AgentLog.TryGetLogLines(
            AgentLogBase.WarnLogLinePrefixRegex
            + @"OTel distro mode: custom instrumentation point MultiFunctionApplicationHelpers\.Libraries\.LabsTargets\..* not applied: owned by ").ToList();

        // Positive control: the customer-XML pass ran and applied both Labs points, so the absence above is not vacuous.
        var appliedLine = Fixture.AgentLog.TryGetLogLine(LabsPointsAppliedRegex);

        NrAssert.Multiple
        (
            () => Assert.Empty(suppressedLines),
            () => Assert.NotNull(appliedLine)
        );
    }

    private void CopyToExtensions(string sourceDirectoryPath, string fileName)
    {
        File.Copy(Path.Combine(sourceDirectoryPath, fileName), Path.Combine(Fixture.DestinationNewRelicExtensionsDirectoryPath, fileName), true);
    }
}

// Builds the Labs test wrapper project once per test process, at test time, so neither the test solution build nor CI's
// test build job needs an agent home. Both test classes run in parallel in one process and share this one build; a
// failed build fails every class's setup with the build output (Lazy caches the exception), never a silent skip.
// Each process builds into its own directory with its own intermediate output (--artifacts-path), so concurrent test
// processes never share the project's obj/ either.
public static class LabsTestWrapperBuild
{
    public const string WrapperAssemblyFileName = "NewRelic.Agent.IntegrationTests.LabsTestWrapper.dll";
    public const string WrapperXmlFileName = "Custom.Providers.Wrapper.LabsTest.xml";

    private const string ExtensionsAssemblyFileName = "NewRelic.Agent.Extensions.dll";
    private const int BuildTimeoutMilliseconds = 5 * 60 * 1000;

    private static readonly string ProjectFilePath = Path.Combine(RemoteApplication.RepositoryRootPath, "tests", "Agent", "IntegrationTests", "SharedApplications", "Common", "LabsTestWrapper", "LabsTestWrapper.csproj");

    private static readonly Lazy<string> OutputDirectoryPath = new Lazy<string>(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string GetOutputDirectoryPath()
    {
        return OutputDirectoryPath.Value;
    }

    private static string Build()
    {
        // The netstandard2.0 Extensions assembly of the same .NET agent home the fixtures copy (NR_DEV_HOMEROOT or the
        // repo's src/Agent). .NET Framework apps load the .NET Framework home's net462 copy at run time instead; both
        // have the same assembly identity.
        var extensionsAssemblyPath = Path.Combine(RemoteApplication.SourceNewRelicHomeCoreClrDirectoryPath, ExtensionsAssemblyFileName);

        var buildRootDirectoryPath = Path.Combine(Path.GetTempPath(), "NewRelicIntegrationTests", $"LabsTestWrapper-{System.Environment.ProcessId}-{Guid.NewGuid():N}");
        var outputDirectoryPath = Path.Combine(buildRootDirectoryPath, "out");
        var artifactsDirectoryPath = Path.Combine(buildRootDirectoryPath, "artifacts");
        Directory.CreateDirectory(buildRootDirectoryPath);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDeleteDirectory(buildRootDirectoryPath);

        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"build \"{ProjectFilePath}\" -c Release \"-p:LabsTestExtensionsPath={extensionsAssemblyPath}\" --artifacts-path \"{artifactsDirectoryPath}\" -o \"{outputDirectoryPath}\"",
            // The project directory, so the same global.json applies as for every other test app build.
            WorkingDirectory = Path.GetDirectoryName(ProjectFilePath),
            WindowStyle = ProcessWindowStyle.Hidden,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        Console.WriteLine($"[{DateTime.Now}] LabsTestWrapperBuild: executing 'dotnet {startInfo.Arguments}'");
        var stopwatch = Stopwatch.StartNew();

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var processOutput = new RemoteApplication.ProcessOutput(null, process, true);

        var exited = process.WaitForExit(BuildTimeoutMilliseconds);
        if (!exited)
        {
            try
            {
                process.Kill(true);
            }
            catch (Exception e)
            {
                Console.WriteLine($"[{DateTime.Now}] LabsTestWrapperBuild: failed to kill the timed-out build: {e}");
            }
        }

        var standardOutput = processOutput.ReturnProcessOutput();
        var standardError = processOutput.StandardError;
        stopwatch.Stop();

        if (!exited || process.ExitCode != 0)
        {
            var failure = exited ? $"exited with code {process.ExitCode}" : $"timed out after {BuildTimeoutMilliseconds} ms";
            throw new Exception($"Building {ProjectFilePath} against {extensionsAssemblyPath} {failure}.{System.Environment.NewLine}"
                + $"Standard output:{System.Environment.NewLine}{standardOutput}{System.Environment.NewLine}Standard error:{System.Environment.NewLine}{standardError}");
        }

        Console.WriteLine($"[{DateTime.Now}] LabsTestWrapperBuild: built {WrapperAssemblyFileName} against {extensionsAssemblyPath} into {outputDirectoryPath} in {stopwatch.Elapsed}");
        return outputDirectoryPath;
    }

    private static void TryDeleteDirectory(string directoryPath)
    {
        try
        {
            Directory.Delete(directoryPath, true);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[{DateTime.Now}] LabsTestWrapperBuild: failed to delete {directoryPath}: {e.Message}");
        }
    }
}
