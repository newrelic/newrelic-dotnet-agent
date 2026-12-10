// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Core.ContinuousProfiling;
using NUnit.Framework;

namespace NewRelic.Agent.Core.UnitTest.ContinuousProfiling;

[TestFixture]
public class ThreadCpuSampleTests
{
    [Test]
    public void ThreadIdentity_clears_only_the_cpu_source_bit()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ThreadCpuSample.ThreadIdentity(0x1234), Is.EqualTo(0x1234));
            Assert.That(ThreadCpuSample.ThreadIdentity(0x1234 | ThreadCpuSample.StatFallbackStampBit), Is.EqualTo(0x1234));
            Assert.That(ThreadCpuSample.ThreadIdentity(0x1235), Is.Not.EqualTo(ThreadCpuSample.ThreadIdentity(0x1234)));
            Assert.That(ThreadCpuSample.ThreadIdentity(0), Is.EqualTo(0), "an unknown stamp stays unknown");
            Assert.That(ThreadCpuSample.ThreadIdentity(-1), Is.EqualTo(long.MaxValue));
        });
    }

    [Test]
    public void StatFallbackStampBit_is_bit_63()
    {
        Assert.That(unchecked((ulong)ThreadCpuSample.StatFallbackStampBit), Is.EqualTo(1UL << 63));
    }
}
