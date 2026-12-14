// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace NewRelic.OtelDistro.Generators.Tests;

[TestFixture]
public class TracerArgumentEncoderTests
{
    [Test]
    public void Encode_TransactionNamingPriority_SetsBits24To26()
    {
        var result = TracerArgumentEncoder.Encode(0, 3, null);

        Assert.That(result, Is.EqualTo((uint)3 << 24));
        // Round-trips through TracerFlags.GetTransactionNamingPriority's own bit math: (tracerArguments >> 24) & 0x7.
        Assert.That((int)(result >> 24) & 0x7, Is.EqualTo(3));
    }

    [Test]
    public void Encode_PriorityZero_NoHighBits()
    {
        var result = TracerArgumentEncoder.Encode(0, 0, null);

        Assert.That(result, Is.EqualTo(0u));
    }

    [Test]
    public void Encode_BaseFlagsPreserved()
    {
        const uint baseFlags = 1u << 10; // TracerFlags.TransactionTracerSegment

        var result = TracerArgumentEncoder.Encode(baseFlags, 2, null);

        Assert.That(result, Is.EqualTo(baseFlags | (2u << 24)));
    }

    [Test]
    public void Encode_PriorityClampedToThreeBits()
    {
        var result = TracerArgumentEncoder.Encode(0, 8, null);

        Assert.That(result, Is.EqualTo(0u));
    }

    // level -- InstrumentationConfiguration.h:362-368: packed into bits 18..16, via the same xstoi + 0x7 mask as
    // transactionNamingPriority. Encoded even though no managed reader exists yet (see class remarks).

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(3)]
    [TestCase(7)]
    public void Encode_Level_SetsBits16To18_AsProfiler(int level)
    {
        var result = TracerArgumentEncoder.Encode(0, 0, level.ToString());

        Assert.That(result, Is.EqualTo((uint)level << 16));
    }

    [Test]
    public void Encode_LevelClampedToThreeBits()
    {
        // Mirrors the native `level &= 0x7`: 8 wraps to 0, 15 wraps to 7.
        Assert.Multiple(() =>
        {
            Assert.That(TracerArgumentEncoder.Encode(0, 0, "8"), Is.EqualTo(0u));
            Assert.That(TracerArgumentEncoder.Encode(0, 0, "15"), Is.EqualTo(7u << 16));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("abc")]
    public void Encode_LevelAbsentOrUnknown_ProfilerDefault(string level)
    {
        // Absent/empty: InstrumentationConfiguration.h:363's `if (!levelString.empty())` guard never fires, so no
        // level bits are set at all. Unknown (non-numeric) text has no bit-level equivalent in agent mode (there,
        // xstoi's throw drops the whole instrumentation file) -- XstoiParser's 0 fallback happens to mask to the
        // same "no bits set" result, which is this encoder's stand-in default for that case.
        var result = TracerArgumentEncoder.Encode(0, 0, level);

        Assert.That(result, Is.EqualTo(0u));
    }

    [Test]
    public void Encode_LevelWithTrailingGarbage_FoldsTheLeadingDigits()
    {
        var result = TracerArgumentEncoder.Encode(0, 0, "3abc");

        Assert.That(result, Is.EqualTo(3u << 16));
    }

    [Test]
    public void Encode_LevelAndPriority_BothFolded()
    {
        var result = TracerArgumentEncoder.Encode(0, 3, "5");

        Assert.That(result, Is.EqualTo((3u << 24) | (5u << 16)));
    }
}
