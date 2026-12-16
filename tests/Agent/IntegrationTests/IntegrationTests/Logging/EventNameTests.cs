// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Agent.IntegrationTestHelpers.RemoteServiceFixtures;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.Logging.StructuredLogArgContextData;

/// <summary>
/// Verifies that the EventId.Name of a Microsoft.Extensions.Logging call (how an OTel event is logged) is sent as an
/// unprefixed "event.name" attribute whatever the context data prefix setting.
/// </summary>
public abstract class EventNameTestsBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : ConsoleDynamicMethodFixture
{
    private const string EventName = "my.event";
    // No whitespace: the message is passed to the console app as a command line argument
    private const string Message = "NamedEventMessage";

    private readonly TFixture _fixture;
    protected EventNameTestsBase(TFixture fixture, ITestOutputHelper output, bool prefixContextData) : base(fixture)
    {
        _fixture = fixture;
        _fixture.SetTimeout(TimeSpan.FromMinutes(2));
        _fixture.TestLogger = output;

        _fixture.AddCommand($"LoggingTester SetFramework {LoggingFramework.MicrosoftLogging} {RandomPortGenerator.NextPort()}");
        _fixture.AddCommand("LoggingTester Configure");
        _fixture.AddCommand($"LoggingTester CreateSingleNamedEventLogMessage {Message} {EventName}");
        _fixture.AddActions
        (
            setupConfiguration: () =>
            {
                new NewRelicConfigModifier(fixture.DestinationNewRelicConfigFilePath)
                    .EnableContextData(true)
                    .EnableContextDataPrefix(prefixContextData)
                    .EnableOpenTelemetry(true)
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
    public void EventNameIsSentAsBareAttribute()
    {
        var logLine = Assert.Single(_fixture.AgentLog.GetLogEventDataLogLines(), l => l.Message == Message);

        Assert.Equal(EventName, logLine.Attributes["event.name"]);
        Assert.DoesNotContain("context.event.name", logLine.Attributes.Keys);
    }
}

/// <summary>
/// The event name is only sent when OpenTelemetry is enabled, so ordinary named-EventId logs are unchanged.
/// </summary>
public class EventNameOpenTelemetryDisabledNetCoreLatestTests : NewRelicIntegrationTest<ConsoleDynamicMethodFixtureCoreLatest>
{
    private const string Message = "NamedEventMessage";

    private readonly ConsoleDynamicMethodFixtureCoreLatest _fixture;

    public EventNameOpenTelemetryDisabledNetCoreLatestTests(ConsoleDynamicMethodFixtureCoreLatest fixture, ITestOutputHelper output) : base(fixture)
    {
        _fixture = fixture;
        _fixture.SetTimeout(TimeSpan.FromMinutes(2));
        _fixture.TestLogger = output;

        _fixture.AddCommand($"LoggingTester SetFramework {LoggingFramework.MicrosoftLogging} {RandomPortGenerator.NextPort()}");
        _fixture.AddCommand("LoggingTester Configure");
        _fixture.AddCommand($"LoggingTester CreateSingleNamedEventLogMessage {Message} my.event");
        _fixture.AddActions
        (
            setupConfiguration: () =>
            {
                new NewRelicConfigModifier(fixture.DestinationNewRelicConfigFilePath)
                    .EnableContextData(true)
                    .EnableOpenTelemetry(false)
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
    public void EventNameIsNotSent_WhenOpenTelemetryIsDisabled()
    {
        var logLine = Assert.Single(_fixture.AgentLog.GetLogEventDataLogLines(), l => l.Message == Message);

        // With OpenTelemetry off there is no context data either, so the attributes object may be absent entirely
        Assert.True(logLine.Attributes is null || !logLine.Attributes.ContainsKey("event.name"));
    }
}

public class EventNamePrefixOnNetCoreLatestTests : EventNameTestsBase<ConsoleDynamicMethodFixtureCoreLatest>
{
    public EventNamePrefixOnNetCoreLatestTests(ConsoleDynamicMethodFixtureCoreLatest fixture, ITestOutputHelper output)
        : base(fixture, output, true)
    {
    }
}

public class EventNamePrefixOffNetCoreLatestTests : EventNameTestsBase<ConsoleDynamicMethodFixtureCoreLatest>
{
    public EventNamePrefixOffNetCoreLatestTests(ConsoleDynamicMethodFixtureCoreLatest fixture, ITestOutputHelper output)
        : base(fixture, output, false)
    {
    }
}

public class EventNamePrefixOnNetCoreOldestTests : EventNameTestsBase<ConsoleDynamicMethodFixtureCoreOldest>
{
    public EventNamePrefixOnNetCoreOldestTests(ConsoleDynamicMethodFixtureCoreOldest fixture, ITestOutputHelper output)
        : base(fixture, output, true)
    {
    }
}

public class EventNamePrefixOffNetCoreOldestTests : EventNameTestsBase<ConsoleDynamicMethodFixtureCoreOldest>
{
    public EventNamePrefixOffNetCoreOldestTests(ConsoleDynamicMethodFixtureCoreOldest fixture, ITestOutputHelper output)
        : base(fixture, output, false)
    {
    }
}
