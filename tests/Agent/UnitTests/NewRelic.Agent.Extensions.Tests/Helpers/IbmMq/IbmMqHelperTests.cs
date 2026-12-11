// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NUnit.Framework;

namespace Agent.Extensions.Tests.Helpers.IbmMq;

[TestFixture]
public class IbmMqHelperTests
{
    [TestCase("DEV.QUEUE.1", "DEV.QUEUE.1")]
    [TestCase("DEV.QUEUE.1                                     ", "DEV.QUEUE.1")]
    [TestCase("QM1\0\0\0", "QM1")]
    [TestCase("   ", null)]
    [TestCase("", null)]
    [TestCase(null, null)]
    public void TrimValue_RemovesTrailingPadding(string raw, string expected)
    {
        Assert.That(IbmMqHelper.TrimValue(raw), Is.EqualTo(expected));
    }

    [TestCase("AMQ.5F2A", true)]
    [TestCase("CSQ.X", true)]
    [TestCase("amq.x", false)]
    [TestCase("DEV.AMQ.X", false)]
    [TestCase(null, false)]
    public void IsDynamicQueueName_MatchesUpperCasePrefixesOnly(string name, bool expected)
    {
        Assert.That(IbmMqHelper.IsDynamicQueueName(name), Is.EqualTo(expected));
    }

    // 0x10 FIRST, 0x20 NEXT, 0x800 MSG_UNDER_CURSOR
    [TestCase(0x0, false)]
    [TestCase(0x10, true)]
    [TestCase(0x20, true)]
    [TestCase(0x800, true)]
    [TestCase(0x4, false)]
    [TestCase(0x2004, false)]
    public void IsBrowse_UsesTheBrowseMask(int options, bool expected)
    {
        Assert.That(IbmMqHelper.IsBrowse(options), Is.EqualTo(expected));
    }

    [TestCase(2033, true)]
    [TestCase(2009, false)]
    public void IsNoMessageAvailable_MatchesReason2033Only(int reason, bool expected)
    {
        Assert.That(IbmMqHelper.IsNoMessageAvailable(reason), Is.EqualTo(expected));
    }

    [Test]
    public void Constants_HaveExpectedValues()
    {
        Assert.Multiple(() =>
        {
            Assert.That(IbmMqHelper.MessagingSystemName, Is.EqualTo("ibmmq"));
            Assert.That(IbmMqHelper.NoMessageAvailableReasonCode, Is.EqualTo(2033));
            Assert.That(IbmMqHelper.BrowseOptionsMask, Is.EqualTo(0x830));
            Assert.That(IbmMqHelper.TopicObjectType, Is.EqualTo(8));
        });
    }
}
