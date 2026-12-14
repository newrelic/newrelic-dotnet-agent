// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Reflection;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// The result of <see cref="DistroCompanionCache.GetOrBuild"/>: the one companion the AppDomain holds for a name and the
/// one <c>method key -&gt; global site index</c> map both instrumenters turn their sites on through.
/// </summary>
public sealed class DistroCompanionBuild
{
    public DistroCompanionBuild(Assembly assembly, bool built, string failure, IReadOnlyDictionary<string, int> indexByKey)
    {
        Assembly = assembly;
        Built = built;
        Failure = failure;
        IndexByKey = indexByKey;
    }

    /// <summary>The loaded companion, or null when it was not built (failed, a key mismatch, or being built re-entrantly).</summary>
    public Assembly Assembly { get; }

    /// <summary>True when THIS call performed the build (append + write + load), false when it returned an already-built or still-building entry.</summary>
    public bool Built { get; }

    /// <summary>Why there is no assembly, or null when there is one.</summary>
    public string Failure { get; }

    /// <summary>The batch's <c>method key -&gt; global site index</c> map, shared by every caller of this companion; null when nothing was appended.</summary>
    public IReadOnlyDictionary<string, int> IndexByKey { get; }
}
