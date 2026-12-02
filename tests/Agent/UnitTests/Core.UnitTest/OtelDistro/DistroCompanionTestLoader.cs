// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Reflection;
#if NET
using System.IO;
using System.Runtime.Loader;
#endif

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Loads a set of in-memory assemblies that reference each other by name (an OTel stand-in, a companion written by
/// <see cref="DistroCompanionWriter"/>, a compiled harness) so that each reference binds to the image loaded here. On .NET
/// they share one collectible <c>AssemblyLoadContext</c>, unloaded on dispose; on .NET Framework they are loaded with
/// <c>Assembly.Load(byte[])</c> and bound through an <c>AssemblyResolve</c> handler, removed on dispose (a .NET Framework
/// AppDomain cannot unload an assembly, so callers give each test its own assembly names).
/// </summary>
public sealed class DistroCompanionTestLoader : IDisposable
{
    private readonly Dictionary<string, Assembly> _loaded = new Dictionary<string, Assembly>(StringComparer.Ordinal);
#if NET
    private readonly Context _context = new Context();
#endif

    public DistroCompanionTestLoader()
    {
#if NET
        _context.Loaded = _loaded;
#else
        AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
#endif
    }

    public Assembly Load(byte[] image)
    {
#if NET
        var assembly = _context.LoadFromStream(new MemoryStream(image));
#else
        var assembly = Assembly.Load(image);
#endif
        _loaded[assembly.GetName().Name] = assembly;
        return assembly;
    }

    public void Dispose()
    {
#if NET
        _context.Unload();
#else
        AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;
#endif
    }

#if NET
    private sealed class Context : AssemblyLoadContext
    {
        public Context() : base(isCollectible: true)
        {
        }

        public Dictionary<string, Assembly> Loaded { get; set; }

        protected override Assembly Load(AssemblyName assemblyName) =>
            Loaded.TryGetValue(assemblyName.Name, out var assembly) ? assembly : null;
    }
#else
    private Assembly OnAssemblyResolve(object sender, ResolveEventArgs args) =>
        _loaded.TryGetValue(new AssemblyName(args.Name).Name, out var assembly) ? assembly : null;
#endif
}
