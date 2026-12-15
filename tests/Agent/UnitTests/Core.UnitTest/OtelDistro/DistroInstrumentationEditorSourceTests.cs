// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NewRelic.Agent.Extensions.Logging;
using NUnit.Framework;
using static NewRelic.Agent.Core.OtelDistro.DistroShippedXmlTestData;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroInstrumentationEditorSourceTests
{
    private static readonly string SetAXml = File(Factory("F1", "M1", "Asm", "NS.Foo", "Run", "System.String"));
    private static readonly string SetBXml = File(Factory("F2", "M2", "Asm2", "NS.Bar", "Go", ""));

    private DistroInstrumentationEditorSource _source;

    [SetUp]
    public void SetUp()
    {
        _source = new DistroInstrumentationEditorSource();
    }

    [Test]
    public void Publish_ThenListAndRead_RoundTripsUtf8()
    {
        _source.Publish(new[] { new KeyValuePair<string, string>("a", SetAXml) });

        var entries = _source.List();

        Assert.That(entries, Has.Count.EqualTo(1));
        var entry = entries[0];
        var file = _source.Read(entry);

        Assert.Multiple(() =>
        {
            Assert.That(entry.HomeName, Is.EqualTo("<instrumentation-editor:a>"));
            Assert.That(entry.Path, Is.EqualTo(entry.HomeName));
            Assert.That(entry.Length, Is.EqualTo(Encoding.UTF8.GetByteCount(SetAXml)));
            Assert.That(file.HomeName, Is.EqualTo(entry.HomeName));
            Assert.That(file.Path, Is.EqualTo(entry.Path));
            Assert.That(file.ReadError, Is.Null);
            Assert.That(Encoding.UTF8.GetString(file.Bytes), Is.EqualTo(SetAXml));
            Assert.That(file.Bytes[0], Is.Not.EqualTo(0xEF), "no BOM");
        });
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public void Publish_EmptyOrWhitespaceSet_NotListed(string value)
    {
        _source.Publish(new[] { new KeyValuePair<string, string>("a", value) });

        Assert.That(_source.List(), Is.Empty);
    }

    [Test]
    public void Publish_FullReplace_DropsRemovedNames()
    {
        _source.Publish(new[]
        {
            new KeyValuePair<string, string>("a", SetAXml),
            new KeyValuePair<string, string>("b", SetBXml),
        });

        _source.Publish(new[] { new KeyValuePair<string, string>("b", SetBXml) });

        var names = _source.List().Select(e => e.HomeName).ToArray();
        Assert.That(names, Is.EqualTo(new[] { "<instrumentation-editor:b>" }));
    }

    [Test]
    public void Publish_MultipleSets_ListedOrderedByNameOrdinal()
    {
        _source.Publish(new[]
        {
            new KeyValuePair<string, string>("z", SetAXml),
            new KeyValuePair<string, string>("a", SetBXml),
        });

        var names = _source.List().Select(e => e.HomeName).ToArray();
        Assert.That(names, Is.EqualTo(new[] { "<instrumentation-editor:a>", "<instrumentation-editor:z>" }));
    }

    [Test]
    public void VirtualHomeName_NeverMatchesManifestOrShippedFileName()
    {
        _source.Publish(new[] { new KeyValuePair<string, string>("my-set", SetAXml) });

        var entry = _source.List().Single();

        Assert.Multiple(() =>
        {
            Assert.That(entry.HomeName, Does.StartWith(DistroInstrumentationEditorSource.HomeNamePrefix));
            Assert.That(entry.HomeName, Does.StartWith("<"));
            Assert.That(entry.HomeName, Does.EndWith(">"));
            Assert.That(entry.HomeName, Does.Contain("my-set"));
            Assert.That(entry.HomeName, Is.Not.EqualTo("my-set.xml"), "cannot collide with a shipped/manifest file name");
        });
    }

    [Test]
    public void Read_UnknownName_ReadErrorNoThrow()
    {
        _source.Publish(new[] { new KeyValuePair<string, string>("a", SetAXml) });

        var unknown = new DistroXmlFileEntry("<instrumentation-editor:gone>", "<instrumentation-editor:gone>", DateTime.UtcNow, 0);

        DistroXmlFile file = null;
        Assert.DoesNotThrow(() => file = _source.Read(unknown));

        Assert.Multiple(() =>
        {
            Assert.That(file.Bytes, Is.Null);
            Assert.That(file.ReadError, Is.Not.Null.And.Not.Empty);
            Assert.That(file.HomeName, Is.EqualTo(unknown.HomeName));
        });
    }

    [Test]
    public void Read_NullEntry_ReadErrorNoThrow()
    {
        DistroXmlFile file = null;
        Assert.DoesNotThrow(() => file = _source.Read(null));

        Assert.Multiple(() =>
        {
            Assert.That(file.Bytes, Is.Null);
            Assert.That(file.ReadError, Is.Not.Null);
            Assert.That(file.HomeName, Is.Null);
        });
    }

    [Test]
    public void List_StampStable_ForUnchangedContent_AndDiffers_ForChangedContent()
    {
        _source.Publish(new[] { new KeyValuePair<string, string>("a", SetAXml) });
        var first = _source.List().Single();

        _source.Publish(new[] { new KeyValuePair<string, string>("a", SetAXml) });
        var same = _source.List().Single();

        _source.Publish(new[] { new KeyValuePair<string, string>("a", SetBXml) });
        var changed = _source.List().Single();

        Assert.Multiple(() =>
        {
            Assert.That(same.SameAs(first), Is.True, "unchanged content -> same stamp");
            Assert.That(changed.SameAs(first), Is.False, "changed content -> different stamp or length");
        });
    }

    [Test]
    public void ApplyAndWait_Unwired_ReturnsFalseAndLogsInfo()
    {
        var logger = new DistroRecordingLogger();
        Log.Initialize(logger);
        try
        {
            var result = _source.ApplyAndWait(TimeSpan.FromSeconds(5));

            Assert.That(result, Is.False);
            Assert.That(logger.Messages(Level.Info), Has.One.EqualTo(
                "OTel distro mode: custom instrumentation editor update received before instrumentation start-up; it will be applied at start-up."));
        }
        finally
        {
            Log.Initialize(new NoOpLogger());
        }
    }

    [Test]
    public void ApplyAndWait_Wired_DelegatesWithTimeout()
    {
        TimeSpan? received = null;
        _source.SetApplyTrigger(timeout =>
        {
            received = timeout;
            return true;
        });

        var result = _source.ApplyAndWait(TimeSpan.FromSeconds(7));

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(received, Is.EqualTo(TimeSpan.FromSeconds(7)));
        });
    }

    [Test]
    public void ApplyAndWait_WiredTriggerThrows_ReturnsFalseNoThrow()
    {
        _source.SetApplyTrigger(_ => throw new InvalidOperationException("boom"));

        bool result = true;
        Assert.DoesNotThrow(() => result = _source.ApplyAndWait(TimeSpan.FromSeconds(1)));
        Assert.That(result, Is.False);
    }

    // The virtual home name ("<instrumentation-editor:{set}>") must survive every path it flows through without a
    // System.IO.Path API throwing ArgumentException on net481 for the '<'/'>' characters. DistroXmlEffectiveSet.Compute
    // and DistroShippedXmlManifest.TryFindFile are the two production call sites that look an on-disk-shaped entry's
    // HomeName up by equality/dictionary key (never Path.*); this proves an editor entry runs the same gauntlet cleanly.
    [Test]
    public void VirtualHomeName_SurvivesEffectiveSetCompute_NoThrow()
    {
        var shipped = new Shipped(new[] { ("Shipped.xml", File(Factory("FS", "MS", "AsmS", "NS.Shipped", "Run", "")), true) });
        _source.Publish(new[] { new KeyValuePair<string, string>("a", SetAXml) });
        var editorEntry = _source.List().Single();
        var editorFile = _source.Read(editorEntry);

        DistroXmlEffectiveSetResult result = null;
        Assert.DoesNotThrow(() =>
        {
            result = DistroXmlEffectiveSet.Compute(shipped.Sites, shipped.Manifest, new[] { editorFile }, skipInvalid: false, ignore: DistroIgnoreRules.Empty);
        });

        Assert.Multiple(() =>
        {
            Assert.That(result.Rejected, Is.False);
            Assert.That(result.ParsedFiles, Does.Contain(editorEntry.HomeName));
            Assert.That(shipped.Manifest.TryFindFile(editorEntry.HomeName, out _), Is.False, "the editor entry is unknown to the shipped manifest, as any customer file is");
        });
    }

    [Test]
    public void Constructor_DefaultState_EmptyListing()
    {
        Assert.That(_source.List(), Is.Empty);
    }

    [Test]
    public void Publish_Null_ClearsEverySet()
    {
        _source.Publish(new[] { new KeyValuePair<string, string>("a", SetAXml) });

        _source.Publish(null);

        Assert.That(_source.List(), Is.Empty);
    }

    [Test]
    public void Publish_DuplicateSetNameInSamePublish_LaterValueWins()
    {
        _source.Publish(new[]
        {
            new KeyValuePair<string, string>("a", SetAXml),
            new KeyValuePair<string, string>("a", SetBXml),
        });

        var entries = _source.List();
        var file = _source.Read(entries.Single());

        Assert.Multiple(() =>
        {
            Assert.That(entries, Has.Count.EqualTo(1));
            Assert.That(Encoding.UTF8.GetString(file.Bytes), Is.EqualTo(SetBXml));
        });
    }

    [Test]
    public void ApplyAndWait_Unwired_LoggingThrows_StillReturnsFalseNoThrow()
    {
        Log.Initialize(new ThrowingLogger());
        try
        {
            var result = true;
            Assert.DoesNotThrow(() => result = _source.ApplyAndWait(TimeSpan.FromSeconds(1)));
            Assert.That(result, Is.False);
        }
        finally
        {
            Log.Initialize(new NoOpLogger());
        }
    }

    private sealed class ThrowingLogger : ILogger
    {
        public bool IsDebugEnabled => true;
        public bool IsErrorEnabled => true;
        public bool IsFinestEnabled => true;
        public bool IsInfoEnabled => true;
        public bool IsWarnEnabled => true;

        public void Debug(Exception exception, string message, params object[] args) { }
        public void Debug(string message, params object[] args) { }
        public void Error(Exception exception, string message, params object[] args) { }
        public void Error(string message, params object[] args) { }
        public void Finest(Exception exception, string message, params object[] args) { }
        public void Finest(string message, params object[] args) { }
        public void Info(Exception exception, string message, params object[] args) => throw new InvalidOperationException("boom");
        public void Info(string message, params object[] args) => throw new InvalidOperationException("boom");
        public void Warn(Exception exception, string message, params object[] args) { }
        public void Warn(string message, params object[] args) { }

        public bool IsEnabledFor(Level level) => true;
        public void Log(Level level, string message) { }
        public void Log(Level level, Exception ex, string message) { }
    }
}
