// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using Xunit;

// Same namespace as the structured log argument tests, which is already selected by CI.
namespace NewRelic.Agent.IntegrationTests.Logging.StructuredLogArgContextData;

/// <summary>
/// The Microsoft.Gen.Logging source generator (part of Microsoft.Extensions.Telemetry) passes the logger a LoggerMessageState
/// instead of MEL's usual state types. Its ToString() is a dump of its tags rather than the rendered message, so the agent has to
/// render the message with the formatter it is handed. The structured arguments must still arrive as context data.
/// </summary>
public abstract class SourceGeneratedLogMessageTestsBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : ConsoleDynamicMethodFixture
{
    private readonly TFixture _fixture;

    // The message template lives in the test application's [LoggerMessage] method: "User {UserName} did thing {ThingId}"
    private const string UserName = "alice";
    private const string ThingId = "42";
    private const string ExpectedMessage = "User alice did thing 42";

    protected SourceGeneratedLogMessageTestsBase(TFixture fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.SetTimeout(TimeSpan.FromMinutes(2));
        _fixture.TestLogger = output;

        _fixture.AddCommand($"LoggingTester SetFramework {LoggingFramework.ExtendedLogger} {RandomPortGenerator.NextPort()}");
        _fixture.AddCommand("LoggingTester Configure");
        _fixture.AddCommand($"LoggingTester CreateSingleLogMessageWithSourceGeneratedMessage {UserName} {ThingId}");
        _fixture.AddActions
        (
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(fixture.DestinationNewRelicConfigFilePath);

                configModifier
                    .EnableContextData(true)
                    .SetLogLevel("debug");
            },
            exerciseApplication: () =>
            {
                _fixture.AgentLog.WaitForLogLine(AgentLogBase.LogDataLogLineRegex, TimeSpan.FromSeconds(30));
            }
        );

        _fixture.Initialize();
    }

    [Fact]
    public void SourceGeneratedMessageIsRenderedAndArgumentsAppearAsContextData()
    {
        var expectedLogLines = new List<Assertions.ExpectedLogLine>
        {
            new Assertions.ExpectedLogLine
            {
                Level = LogUtils.GetLevelName(LoggingFramework.ExtendedLogger, "INFO"),
                LogMessage = ExpectedMessage,
                // Bare names: the matcher adds the "context." prefix the agent puts on log context data
                Attributes = new Dictionary<string, string>
                {
                    { "UserName", UserName },
                    { "ThingId", ThingId },
                }
            }
        };

        var logLines = _fixture.AgentLog.GetLogEventDataLogLines().ToArray();

        Assert.True(logLines.Length == 1, $"Expected exactly one log line, but found {logLines.Length}.");

        Assertions.LogLinesExist(expectedLogLines, logLines);
    }
}

public class SourceGeneratedLogMessageNetCoreLatestTests : SourceGeneratedLogMessageTestsBase<ConsoleDynamicMethodFixtureCoreLatest>
{
    public SourceGeneratedLogMessageNetCoreLatestTests(ConsoleDynamicMethodFixtureCoreLatest fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}

[Trait("Platform", "WindowsOnly")]
public class SourceGeneratedLogMessageFWLatestTests : SourceGeneratedLogMessageTestsBase<ConsoleDynamicMethodFixtureFWLatest>
{
    public SourceGeneratedLogMessageFWLatestTests(ConsoleDynamicMethodFixtureFWLatest fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
