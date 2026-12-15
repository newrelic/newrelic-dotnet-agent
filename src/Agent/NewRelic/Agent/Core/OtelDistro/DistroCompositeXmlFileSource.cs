// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Feeds the Custom Instrumentation Editor's in-memory XML sets (<see cref="DistroInstrumentationEditorSource"/>) into
/// the same pipeline the NR instrumentation XML on disk uses (<see cref="DistroXmlFileSource"/>), as one
/// <see cref="IDistroXmlFileSource"/>: <see cref="List"/> lists the disk source's entries followed by the editor
/// source's, and <see cref="Read"/> routes a given entry back to whichever source produced it.
/// <see cref="RootDirectory"/>/<see cref="RootExists"/> delegate to the disk source alone -- the editor source has no
/// directory of its own, so it never changes whether the extensions folder is considered to exist. Downstream
/// (<see cref="DistroXmlEffectiveSet.Compute"/>) never knows an editor entry is not a file on disk: it is unknown to
/// the shipped manifest either way, so it is treated exactly as any customer file would be. A null editor source is
/// accepted defensively (disk-only); never throws beyond what the disk source already does.
///
/// <see cref="IsEditorEntry"/> routes by identity, not by name: an editor entry's <see cref="DistroXmlFileEntry.Path"/>
/// is always its own <see cref="DistroXmlFileEntry.HomeName"/> (set that way by
/// <see cref="DistroInstrumentationEditorSource"/>), while a disk entry's <c>Path</c> is always its full path from
/// <see cref="DistroXmlFileSource"/>, which can never equal its own bare file name. '&lt;'/'&gt;' are invalid in a
/// Windows file name but legal on Linux, so the <see cref="DistroInstrumentationEditorSource.HomeNamePrefix"/> alone
/// does not rule out a same-named disk file there; the <c>Path == HomeName</c> check does, on either OS.
/// </summary>
public sealed class DistroCompositeXmlFileSource : IDistroXmlFileSource
{
    private readonly IDistroXmlFileSource _disk;
    private readonly DistroInstrumentationEditorSource _editor;

    public string RootDirectory => _disk.RootDirectory;

    public bool RootExists => _disk.RootExists;

    public DistroCompositeXmlFileSource(IDistroXmlFileSource disk, DistroInstrumentationEditorSource editor)
    {
        _disk = disk ?? throw new ArgumentNullException(nameof(disk));
        _editor = editor;
    }

    public IReadOnlyList<DistroXmlFileEntry> List()
    {
        var diskEntries = _disk.List();
        if (_editor == null)
        {
            return diskEntries;
        }

        var editorEntries = _editor.List();
        if (editorEntries.Count == 0)
        {
            return diskEntries;
        }

        var combined = new List<DistroXmlFileEntry>(diskEntries.Count + editorEntries.Count);
        combined.AddRange(diskEntries);
        combined.AddRange(editorEntries);
        return combined;
    }

    public DistroXmlFile Read(DistroXmlFileEntry file)
    {
        if (IsEditorEntry(file))
        {
            if (_editor != null)
            {
                return _editor.Read(file);
            }

            return new DistroXmlFile(file.HomeName, file.Path, null, "The instrumentation editor is not available.");
        }

        return _disk.Read(file);
    }

    private static bool IsEditorEntry(DistroXmlFileEntry file) =>
        file?.HomeName != null
        && file.HomeName.StartsWith(DistroInstrumentationEditorSource.HomeNamePrefix, StringComparison.Ordinal)
        && string.Equals(file.Path, file.HomeName, StringComparison.Ordinal);
}
