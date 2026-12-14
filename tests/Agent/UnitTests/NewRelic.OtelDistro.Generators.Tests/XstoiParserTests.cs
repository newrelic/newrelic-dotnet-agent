// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace NewRelic.OtelDistro.Generators.Tests;

[TestFixture]
public class XstoiParserTests
{
    [Test]
    public void Parse_AllDigits_ParsesTheWholeNumber()
    {
        Assert.That(XstoiParser.Parse("3"), Is.EqualTo(3));
    }

    [Test]
    public void Parse_LeadingDigitsThenGarbage_StopsAtFirstNonDigit()
    {
        // std::stoi("3abc") == 3.
        Assert.That(XstoiParser.Parse("3abc"), Is.EqualTo(3));
    }

    [Test]
    public void Parse_NoDigitsAtAll_ReturnsFallback()
    {
        // std::stoi("abc") throws std::invalid_argument; mapped to the fallback here (default 0).
        Assert.That(XstoiParser.Parse("abc"), Is.EqualTo(0));
        Assert.That(XstoiParser.Parse("abc", 9), Is.EqualTo(9));
    }

    [Test]
    public void Parse_Empty_ReturnsFallback()
    {
        Assert.That(XstoiParser.Parse(""), Is.EqualTo(0));
    }

    [Test]
    public void Parse_Null_ReturnsFallback()
    {
        Assert.That(XstoiParser.Parse(null), Is.EqualTo(0));
    }

    [Test]
    public void Parse_LeadingWhitespace_IsSkipped()
    {
        // std::stoi("  42") == 42.
        Assert.That(XstoiParser.Parse("   42"), Is.EqualTo(42));
    }

    [Test]
    public void Parse_LeadingNegativeSign_IsHonored()
    {
        Assert.That(XstoiParser.Parse("-5"), Is.EqualTo(-5));
    }

    [Test]
    public void Parse_LeadingPositiveSign_IsHonored()
    {
        Assert.That(XstoiParser.Parse("+5"), Is.EqualTo(5));
    }

    [Test]
    public void Parse_NegativeSignWithTrailingGarbage_StopsAtFirstNonDigit()
    {
        Assert.That(XstoiParser.Parse("-5abc"), Is.EqualTo(-5));
    }

    [Test]
    public void Parse_SignWithNoDigits_ReturnsFallback()
    {
        // std::stoi("-") throws std::invalid_argument -- no digits follow the sign.
        Assert.That(XstoiParser.Parse("-"), Is.EqualTo(0));
    }

    [Test]
    public void Parse_OutOfIntRange_ReturnsFallback()
    {
        // std::stoi throws std::out_of_range when the parsed digits don't fit a 32-bit int.
        Assert.That(XstoiParser.Parse("99999999999999999999"), Is.EqualTo(0));
    }
}
