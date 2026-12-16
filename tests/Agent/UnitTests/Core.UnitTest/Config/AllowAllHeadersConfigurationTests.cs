// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace NewRelic.Agent.Core.Config;

[TestFixture]
public class AllowAllHeadersConfigurationTests
{
    [Test]
    public void Constructor_DefaultsEnabledToFalse()
    {
        var allowAllHeaders = new configurationAllowAllHeaders();

        Assert.That(allowAllHeaders.enabled, Is.False);
    }

    [Test]
    public void Deserialize_ElementAbsent_EnabledIsFalse()
    {
        var config = Deserialize(@"<?xml version=""1.0""?>
<configuration xmlns=""urn:newrelic-config"">
</configuration>
");

        Assert.That(config.allowAllHeaders.enabled, Is.False);
    }

    [Test]
    public void Deserialize_EnabledAttributeAbsent_EnabledIsFalse()
    {
        var config = Deserialize(@"<?xml version=""1.0""?>
<configuration xmlns=""urn:newrelic-config"">
    <allowAllHeaders />
</configuration>
");

        Assert.That(config.allowAllHeaders.enabled, Is.False);
    }

    [TestCase("true", true)]
    [TestCase("false", false)]
    public void Deserialize_EnabledAttributeSet_EnabledMatches(string enabled, bool expected)
    {
        var config = Deserialize($@"<?xml version=""1.0""?>
<configuration xmlns=""urn:newrelic-config"">
    <allowAllHeaders enabled=""{enabled}"" />
</configuration>
");

        Assert.That(config.allowAllHeaders.enabled, Is.EqualTo(expected));
    }

    private static configuration Deserialize(string configXml)
    {
        return ConfigurationLoader.InitializeFromXml(configXml, () => string.Empty, publishDeserializedEvent: false);
    }
}
