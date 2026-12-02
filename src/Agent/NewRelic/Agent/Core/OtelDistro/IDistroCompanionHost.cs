// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// What <see cref="DistroAttributeInstrumenter"/> needs from the runtime and from OTel, implemented by the OTel plugin:
/// loading companion images, reading a loaded assembly's PE image, finding this AppDomain's loaded assembly of an
/// identity, and registering native CallTarget definitions. Core has no OTel reference, so it reaches all of it here.
/// Any member may throw; the instrumenter catches everything.
/// </summary>
public interface IDistroCompanionHost
{
    /// <summary>
    /// Loads a companion image into this AppDomain (<c>Assembly.Load(byte[])</c> on .NET Framework,
    /// <c>AssemblyLoadContext.Default.LoadFromStream</c> on .NET). Never writes it to disk. May raise <c>AssemblyLoad</c>
    /// on the calling thread.
    /// </summary>
    Assembly Load(byte[] image);

    /// <summary>
    /// A readable, seekable stream over the PE image to scan for <paramref name="assembly"/> (its <c>Location</c> file,
    /// otherwise the host's best fallback), owned and disposed by the caller; null when no image can be read.
    /// </summary>
    Stream OpenImage(Assembly assembly);

    /// <summary>
    /// Registers <paramref name="definitions"/> with OTel's native CallTarget registration, each naming its integration
    /// type in the assembly <paramref name="integrationAssemblyFullName"/> (the companion's full display name). Blocks
    /// until native ReJIT is done. False, with <paramref name="failure"/> saying why, when registration failed.
    /// </summary>
    bool Register(IReadOnlyList<DistroCallTargetDefinition> definitions, string integrationAssemblyFullName, out string failure);

    /// <summary>
    /// This AppDomain's loaded assembly whose <see cref="DistroAttributeNames.IdentityHash(AssemblyName)"/> is
    /// <paramref name="identityHash"/>, or null when none is loaded.
    /// </summary>
    Assembly FindLoaded(string identityHash);
}
