// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroIgnoreRulesTests
{
    private static IDictionary<string, string> Rule(string assemblyName, string className = null)
    {
        var rule = new Dictionary<string, string> { { "assemblyName", assemblyName } };
        if (className != null)
        {
            rule["className"] = className;
        }

        return rule;
    }

    [Test]
    public void IgnoreRules_AssemblyOnly_MatchesAnyType()
    {
        var rules = new DistroIgnoreRules(new[] { Rule("MyAssembly") });

        Assert.Multiple(() =>
        {
            Assert.That(rules.IsIgnored("MyAssembly", "NS.Foo"), Is.True);
            Assert.That(rules.IsIgnored("MyAssembly", "NS.Bar"), Is.True);
            Assert.That(rules.IsIgnored("myassembly", "NS.Bar"), Is.True, "case-insensitive, matching the native Strings::AreEqualCaseInsensitive comparison");
            Assert.That(rules.IsIgnored("MyAssembly", null), Is.True, "an empty class name matches every class, including a null type name");
        });
    }

    [Test]
    public void IgnoreRules_AssemblyAndClass_MatchesThatTypeOnly()
    {
        var rules = new DistroIgnoreRules(new[] { Rule("MyAssembly", "NS.Foo") });

        Assert.Multiple(() =>
        {
            Assert.That(rules.IsIgnored("MyAssembly", "NS.Foo"), Is.True);
            Assert.That(rules.IsIgnored("MyAssembly", "ns.foo"), Is.True, "case-insensitive class comparison");
            Assert.That(rules.IsIgnored("MyAssembly", "NS.Bar"), Is.False);
            Assert.That(rules.IsIgnored("MyAssembly", null), Is.False);
        });
    }

    [Test]
    public void IgnoreRules_NoMatch_False()
    {
        var rules = new DistroIgnoreRules(new[] { Rule("MyAssembly", "NS.Foo") });

        Assert.Multiple(() =>
        {
            Assert.That(rules.IsIgnored("OtherAssembly", "NS.Foo"), Is.False);
            Assert.That(rules.IsIgnored(null, "NS.Foo"), Is.False);
            Assert.That(rules.IsIgnored("", "NS.Foo"), Is.False);
        });
    }

    [Test]
    public void IgnoreRules_Empty_NeverIgnores()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DistroIgnoreRules.Empty.IsIgnored("MyAssembly", "NS.Foo"), Is.False);
            Assert.That(DistroIgnoreRules.Empty.IsIgnored(null, null), Is.False);
            Assert.That(new DistroIgnoreRules(null).IsIgnored("MyAssembly", "NS.Foo"), Is.False);
        });
    }

    [Test]
    public void IgnoreRules_MultipleRules_AnyMatchIgnores()
    {
        var rules = new DistroIgnoreRules(new[] { Rule("Alpha", "NS.A"), Rule("Beta") });

        Assert.Multiple(() =>
        {
            Assert.That(rules.IsIgnored("Alpha", "NS.A"), Is.True);
            Assert.That(rules.IsIgnored("Alpha", "NS.B"), Is.False);
            Assert.That(rules.IsIgnored("Beta", "NS.Anything"), Is.True);
            Assert.That(rules.IsIgnored("Gamma", "NS.A"), Is.False);
        });
    }

    [Test]
    public void IgnoreRules_RuleWithNoAssemblyName_SkippedButLaterValidRuleStillApplies()
    {
        var rules = new DistroIgnoreRules(new[] { new Dictionary<string, string> { { "className", "NS.Foo" } }, Rule(""), Rule("MyAssembly") });

        Assert.Multiple(() =>
        {
            Assert.That(rules.IsIgnored("MyAssembly", "NS.Anything"), Is.True, "a later valid rule is not dropped just because an earlier one had no assemblyName");
            Assert.That(rules.IsIgnored("OtherAssembly", "NS.Foo"), Is.False, "the no-assemblyName entries contributed nothing");
        });
    }

    [Test]
    public void IgnoreRules_NullRuleEntry_NeverThrows()
    {
        var rules = new DistroIgnoreRules(new IDictionary<string, string>[] { null, Rule("MyAssembly") });

        Assert.That(rules.IsIgnored("MyAssembly", "NS.Foo"), Is.True);
    }
}
