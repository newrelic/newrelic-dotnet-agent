// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Configuration;
using NUnit.Framework;
using Telerik.JustMock;

namespace NewRelic.Agent.Core.Configuration;

[TestFixture]
public class ConfigurationStartupWarningsTests
{
    [Test]
    public void LogWarnings_AllowAllRequestHeadersEnabled_LogsWarning()
    {
        var configuration = Mock.Create<IConfiguration>();
        Mock.Arrange(() => configuration.AllowAllRequestHeaders).Returns(true);

        using var logging = new TestUtilities.Logging();

        ConfigurationStartupWarnings.LogWarnings(configuration);

        Assert.Multiple(() =>
        {
            Assert.That(logging.HasMessage(ConfigurationStartupWarnings.AllowAllRequestHeadersEnabledMessage), Is.True);
            Assert.That(logging.WarnCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void LogWarnings_AllowAllRequestHeadersDisabled_LogsNothing()
    {
        var configuration = Mock.Create<IConfiguration>();
        Mock.Arrange(() => configuration.AllowAllRequestHeaders).Returns(false);

        using var logging = new TestUtilities.Logging();

        ConfigurationStartupWarnings.LogWarnings(configuration);

        Assert.That(logging.MessageCount, Is.EqualTo(0));
    }
}
