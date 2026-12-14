// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroOtelTargetMatcherTests
{
    [Test]
    public void RemoveWhitespace_NullOrEmpty_ReturnsEmpty()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DistroOtelTargetMatcher.RemoveWhitespace(null), Is.EqualTo(string.Empty));
            Assert.That(DistroOtelTargetMatcher.RemoveWhitespace(string.Empty), Is.EqualTo(string.Empty));
        });
    }

    [Test]
    public void RemoveWhitespace_StripsAllWhitespace()
    {
        Assert.That(DistroOtelTargetMatcher.RemoveWhitespace(" System . Int32\t,\nSystem.String "), Is.EqualTo("System.Int32,System.String"));
    }

    [Test]
    public void AssemblyNamesEqual_CaseInsensitive()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DistroOtelTargetMatcher.AssemblyNamesEqual("System.Net.Http", "system.net.HTTP"), Is.True);
            Assert.That(DistroOtelTargetMatcher.AssemblyNamesEqual("System.Net.Http", "System.Data"), Is.False);
        });
    }

    [Test]
    public void SignaturesMatch_NullCandidate_IsWildcard()
    {
        Assert.That(DistroOtelTargetMatcher.SignaturesMatch(new[] { "System.Int32" }, null), Is.True);
    }

    [Test]
    public void SignaturesMatch_NullOtel_TreatedAsParameterless()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DistroOtelTargetMatcher.SignaturesMatch(null, new string[0]), Is.True);
            Assert.That(DistroOtelTargetMatcher.SignaturesMatch(null, new[] { "System.Int32" }), Is.False);
        });
    }

    [Test]
    public void SignaturesMatch_CountMismatch_False()
    {
        Assert.That(DistroOtelTargetMatcher.SignaturesMatch(new[] { "System.Int32" }, new[] { "System.Int32", "System.String" }), Is.False);
    }

    [Test]
    public void SignaturesMatch_WhitespaceAndCaseInsensitivePerElement()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DistroOtelTargetMatcher.SignaturesMatch(new[] { "System.Int32" }, new[] { " system . int32 " }), Is.True);
            Assert.That(DistroOtelTargetMatcher.SignaturesMatch(new[] { "System.Int32" }, new[] { "System.Int64" }), Is.False);
        });
    }

    [Test]
    public void Matches_AllEqual_True()
    {
        Assert.That(
            DistroOtelTargetMatcher.Matches("System.Net.Http", "NS.T", "M", new[] { "System.Int32" }, "system.net.http", "NS.T", "M", new[] { "System.Int32" }),
            Is.True);
    }

    [Test]
    public void Matches_AssemblyMismatch_False()
    {
        Assert.That(
            DistroOtelTargetMatcher.Matches("System.Net.Http", "NS.T", "M", null, "System.Data", "NS.T", "M", null),
            Is.False);
    }

    [Test]
    public void Matches_TypeMismatch_False()
    {
        Assert.That(
            DistroOtelTargetMatcher.Matches("A", "NS.T", "M", null, "A", "NS.Other", "M", null),
            Is.False);
    }

    [Test]
    public void Matches_MethodMismatch_False()
    {
        Assert.That(
            DistroOtelTargetMatcher.Matches("A", "NS.T", "M", null, "A", "NS.T", "Other", null),
            Is.False);
    }

    [Test]
    public void Matches_SignatureMismatch_False()
    {
        Assert.That(
            DistroOtelTargetMatcher.Matches("A", "NS.T", "M", new[] { "System.Int32" }, "A", "NS.T", "M", new[] { "System.String" }),
            Is.False);
    }
}
