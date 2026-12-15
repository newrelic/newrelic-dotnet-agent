// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroCompositeXmlFileSourceTests
{
    private string _root;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "nr-distro-composite-xml-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Test]
    public void List_DiskThenEditor()
    {
        Write("A.xml", "<a/>");
        var disk = new DistroXmlFileSource(new[] { _root });
        var editor = new DistroInstrumentationEditorSource();
        editor.Publish(new[] { new KeyValuePair<string, string>("set1", "<extension/>") });
        var composite = new DistroCompositeXmlFileSource(disk, editor);

        var names = composite.List().Select(e => e.HomeName).ToArray();

        Assert.That(names, Is.EqualTo(new[] { "A.xml", "<instrumentation-editor:set1>" }));
    }

    [Test]
    public void Read_EditorEntry_RoutesToEditorSource()
    {
        var disk = new DistroXmlFileSource(new[] { _root });
        var editor = new DistroInstrumentationEditorSource();
        editor.Publish(new[] { new KeyValuePair<string, string>("set1", "<extension/>") });
        var composite = new DistroCompositeXmlFileSource(disk, editor);
        var entry = composite.List().Single();

        var file = composite.Read(entry);

        Assert.Multiple(() =>
        {
            Assert.That(file.HomeName, Is.EqualTo("<instrumentation-editor:set1>"));
            Assert.That(file.ReadError, Is.Null);
            Assert.That(System.Text.Encoding.UTF8.GetString(file.Bytes), Is.EqualTo("<extension/>"));
        });
    }

    [Test]
    public void Read_DiskEntry_RoutesToDiskSource()
    {
        Write("A.xml", "<a/>");
        var disk = new DistroXmlFileSource(new[] { _root });
        var editor = new DistroInstrumentationEditorSource();
        var composite = new DistroCompositeXmlFileSource(disk, editor);
        var entry = composite.List().Single();

        var file = composite.Read(entry);

        Assert.Multiple(() =>
        {
            Assert.That(file.HomeName, Is.EqualTo("A.xml"));
            Assert.That(file.ReadError, Is.Null);
            Assert.That(System.Text.Encoding.UTF8.GetString(file.Bytes), Is.EqualTo("<a/>"));
        });
    }

    [Test]
    public void Read_DiskEntryNamedLikeEditorPrefix_RoutesToDiskSource()
    {
        // On Linux '<'/'>' are legal file-name characters, so a disk file could be named exactly like an editor
        // virtual name. Only a real disk entry's Path (its full path) is distinct from its HomeName -- an editor
        // entry's Path always equals its HomeName -- so routing must key on that, not on the prefix alone.
        var homeName = DistroInstrumentationEditorSource.HomeNamePrefix + "set1>";
        var diskPath = "/ext/" + homeName;
        var diskEntry = new DistroXmlFileEntry(homeName, diskPath, DateTime.UtcNow, 4);
        var disk = new FakeDiskSource(diskEntry, System.Text.Encoding.UTF8.GetBytes("<disk/>"));
        var editor = new DistroInstrumentationEditorSource();
        editor.Publish(new[] { new KeyValuePair<string, string>("set1", "<extension/>") });
        var composite = new DistroCompositeXmlFileSource(disk, editor);

        var file = composite.Read(diskEntry);

        Assert.Multiple(() =>
        {
            Assert.That(file.ReadError, Is.Null);
            Assert.That(System.Text.Encoding.UTF8.GetString(file.Bytes), Is.EqualTo("<disk/>"));
        });
    }

    [Test]
    public void RootExists_FromDiskSource()
    {
        var disk = new DistroXmlFileSource(new[] { _root });
        var composite = new DistroCompositeXmlFileSource(disk, new DistroInstrumentationEditorSource());
        var missing = new DistroCompositeXmlFileSource(new DistroXmlFileSource(new[] { Path.Combine(_root, "missing") }), new DistroInstrumentationEditorSource());

        Assert.Multiple(() =>
        {
            Assert.That(composite.RootDirectory, Is.EqualTo(_root));
            Assert.That(composite.RootExists, Is.True);
            Assert.That(missing.RootExists, Is.False);
        });
    }

    [Test]
    public void NullEditorSource_DiskOnly()
    {
        Write("A.xml", "<a/>");
        var disk = new DistroXmlFileSource(new[] { _root });
        var composite = new DistroCompositeXmlFileSource(disk, null);

        var names = composite.List().Select(e => e.HomeName).ToArray();
        var file = composite.Read(composite.List().Single());

        Assert.Multiple(() =>
        {
            Assert.That(names, Is.EqualTo(new[] { "A.xml" }));
            Assert.That(file.HomeName, Is.EqualTo("A.xml"));
        });
    }

    [Test]
    public void Constructor_NullDiskSource_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new DistroCompositeXmlFileSource(null, new DistroInstrumentationEditorSource()));
    }

    [Test]
    public void Read_UnknownEditorEntry_DoesNotThrow_NullEditorSource()
    {
        var disk = new DistroXmlFileSource(new[] { _root });
        var composite = new DistroCompositeXmlFileSource(disk, null);
        var editorEntry = new DistroXmlFileEntry(DistroInstrumentationEditorSource.HomeNamePrefix + "x>", DistroInstrumentationEditorSource.HomeNamePrefix + "x>", DateTime.UtcNow, 0);

        var file = composite.Read(editorEntry);

        Assert.Multiple(() =>
        {
            Assert.That(file.Bytes, Is.Null);
            Assert.That(file.ReadError, Is.Not.Null);
        });
    }

    // A minimal stand-in for DistroXmlFileSource that lists/reads one fixed entry, used to simulate a disk entry
    // whose HomeName happens to look like an editor virtual name (only possible on an OS where '<'/'>' are legal
    // file-name characters, i.e. not Windows).
    private sealed class FakeDiskSource : IDistroXmlFileSource
    {
        private readonly DistroXmlFileEntry _entry;
        private readonly byte[] _bytes;

        public string RootDirectory => "/ext";

        public bool RootExists => true;

        public FakeDiskSource(DistroXmlFileEntry entry, byte[] bytes)
        {
            _entry = entry;
            _bytes = bytes;
        }

        public IReadOnlyList<DistroXmlFileEntry> List() => new[] { _entry };

        public DistroXmlFile Read(DistroXmlFileEntry file) => new DistroXmlFile(file.HomeName, file.Path, _bytes, null);
    }
}
