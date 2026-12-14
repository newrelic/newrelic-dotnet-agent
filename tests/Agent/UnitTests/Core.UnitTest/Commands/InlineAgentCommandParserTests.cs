// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using NewRelic.Agent.Core.DataTransport;
using NewRelic.Agent.Extensions.Logging;
using Newtonsoft.Json;
using NUnit.Framework;
using Telerik.JustMock;

namespace NewRelic.Agent.Core.Commands;

[TestFixture]
public class InlineAgentCommandParserTests
{
    private ILogger _logger;
    private int _warnCount;

    [SetUp]
    public void SetUp()
    {
        _warnCount = 0;
        _logger = Mock.Create<ILogger>();
        Mock.Arrange(() => _logger.Warn(Arg.IsAny<string>(), Arg.IsAny<object[]>())).DoInstead(() => _warnCount++);
        Mock.Arrange(() => _logger.Warn(Arg.IsAny<Exception>(), Arg.IsAny<string>(), Arg.IsAny<object[]>())).DoInstead(() => _warnCount++);
        Log.Initialize(_logger);
    }

    [TearDown]
    public void TearDown()
    {
        // Log is a process-wide static facade; do not leak the mock into other fixtures.
        Log.Initialize(new NoOpLogger());
    }

    private static object ReturnValueOf(string body) =>
        JsonConvert.DeserializeObject<CollectorResponseEnvelope<object>>(body).ReturnValue;

    [Test]
    public void EmptyBody_ReturnsNoCommands()
    {
        Assert.That(InlineAgentCommandParser.Parse(ReturnValueOf("{}")), Is.Empty);
        AssertWarnCount(0);
    }

    [Test]
    public void NullReturnValue_ReturnsNoCommands_WithoutLogging()
    {
        Assert.That(InlineAgentCommandParser.Parse(null), Is.Empty);
        AssertWarnCount(0);
    }

    [Test]
    public void EmptyList_ReturnsNoCommands_WithoutLogging()
    {
        Assert.That(InlineAgentCommandParser.Parse(ReturnValueOf("{\"return_value\":[]}")), Is.Empty);
        AssertWarnCount(0);
    }

    [Test]
    public void SpecExample_ReturnsCommandWithIdNameAndArguments()
    {
        var body = "{\"return_value\":[[886,{\"name\":\"start_profiler\",\"arguments\":{\"sample_period\":0.01,\"duration\":300.0,\"only_runnable_threads\":false,\"profile_id\":103822591.0,\"only_request_threads\":false,\"profile_agent_code\":true}}]]}";

        var commands = InlineAgentCommandParser.Parse(ReturnValueOf(body));

        Assert.That(commands, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(commands[0].CommandId, Is.EqualTo(886));
            Assert.That(commands[0].Details.Name, Is.EqualTo("start_profiler"));
            Assert.That(commands[0].Details.Arguments["duration"], Is.EqualTo(300.0));
        });
        AssertWarnCount(0);
    }

    [TestCase("{\"return_value\":[[1,{\"name\":\"restart\",\"arguments\":{}}],[\"abc\",{\"name\":\"restart\",\"arguments\":{}}]]}")]
    [TestCase("{\"return_value\":[[1,{\"name\":\"restart\",\"arguments\":{}}],7]}")]
    [TestCase("{\"return_value\":[[1,{\"name\":\"restart\",\"arguments\":{}}],null]}")]
    [TestCase("{\"return_value\":[[1,{\"name\":\"restart\",\"arguments\":{}}],[5,null]]}")]
    [TestCase("{\"return_value\":[[1,{\"name\":\"restart\",\"arguments\":{}}],[5,{\"arguments\":{}}]]}")]
    public void MalformedElement_IsSkipped_ValidElementsKept(string body)
    {
        var commands = InlineAgentCommandParser.Parse(ReturnValueOf(body));

        Assert.That(commands.Select(c => c.CommandId), Is.EqualTo(new[] { 1 }));
        AssertWarnCount(1);
    }

    [Test]
    public void NullElement_LogsWarningWithElementIndex()
    {
        InlineAgentCommandParser.Parse(ReturnValueOf("{\"return_value\":[[1,{\"name\":\"restart\",\"arguments\":{}}],null]}"));

        Mock.Assert(() => _logger.Warn(Arg.IsAny<string>(), Arg.Matches<object[]>(a => a.Length == 1 && (int)a[0] == 1)), Occurs.Once());
    }

    [Test]
    public void ThrowingElement_LogsWarningWithElementIndexAndException()
    {
        InlineAgentCommandParser.Parse(ReturnValueOf("{\"return_value\":[[1,{\"name\":\"restart\",\"arguments\":{}}],[\"abc\",{\"name\":\"restart\",\"arguments\":{}}]]}"));

        Mock.Assert(() => _logger.Warn(Arg.IsAny<Exception>(), Arg.IsAny<string>(), Arg.Matches<object[]>(a => a.Length == 1 && (int)a[0] == 1)), Occurs.Once());
    }

    [TestCase("{\"return_value\":{\"a\":1}}", "JObject")]
    [TestCase("{\"return_value\":\"text\"}", "String")]
    [TestCase("{\"return_value\":42}", "Int64")]
    [TestCase("{\"return_value\":true}", "Boolean")]
    public void NonListReturnValue_ReturnsNoCommands_AndLogsTypeName(string body, string expectedTypeName)
    {
        Assert.That(InlineAgentCommandParser.Parse(ReturnValueOf(body)), Is.Empty);

        Mock.Assert(() => _logger.Warn(Arg.IsAny<string>(), Arg.Matches<object[]>(a => a.Length == 1 && (string)a[0] == expectedTypeName)), Occurs.Once());
    }

    [Test]
    public void DuplicateIdsInOneBatch_AreBothReturned_DedupIsTheCallersJob()
    {
        var body = "{\"return_value\":[[5,{\"name\":\"restart\",\"arguments\":{}}],[5,{\"name\":\"restart\",\"arguments\":{}}]]}";

        Assert.That(InlineAgentCommandParser.Parse(ReturnValueOf(body)), Has.Count.EqualTo(2));
    }

    private void AssertWarnCount(int expected)
    {
        Assert.That(_warnCount, Is.EqualTo(expected));
    }
}
