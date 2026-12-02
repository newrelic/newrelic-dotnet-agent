// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Compiles C# source text to PE image bytes with Roslyn, for tests that need a real assembly to read metadata from or
/// to load (the OTel distro attribute scanner and the companion-assembly generation tests). The image is built against
/// the running test host's own framework assemblies, so it works on both .NET and .NET Framework test hosts.
/// </summary>
public static class DistroAttributeFixtureCompiler
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> _frameworkReferences = new Lazy<IReadOnlyList<MetadataReference>>(LoadFrameworkReferences);

    /// <summary>
    /// Compiles <paramref name="source"/> to a library image.
    /// </summary>
    /// <param name="source">C# source (latest language version, unsafe code allowed).</param>
    /// <param name="assemblyName">The simple name of the produced assembly.</param>
    /// <param name="strongNameKeyFile">Path to an .snk to sign the assembly with, or null for an unsigned assembly.</param>
    /// <param name="extraReferences">References added to the framework references (for example the real NewRelic.Api.Agent assembly).</param>
    /// <param name="outputKind">The kind of module to emit; a net module has no assembly manifest.</param>
    /// <exception cref="InvalidOperationException">The source does not compile.</exception>
    public static byte[] Compile(
        string source,
        string assemblyName = "Fixture",
        string strongNameKeyFile = null,
        IEnumerable<MetadataReference> extraReferences = null,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary)
    {
        var options = new CSharpCompilationOptions(outputKind, allowUnsafe: true);
        if (strongNameKeyFile != null)
        {
            options = options
                .WithCryptoKeyFile(strongNameKeyFile)
                .WithStrongNameProvider(new DesktopStrongNameProvider(ImmutableArray<string>.Empty));
        }

        var references = _frameworkReferences.Value.Concat(extraReferences ?? Enumerable.Empty<MetadataReference>());
        var compilation = CSharpCompilation.Create(assemblyName, new[] { CSharpSyntaxTree.ParseText(source) }, references, options);

        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        if (!result.Success)
        {
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString());
            throw new InvalidOperationException("Fixture source did not compile:" + System.Environment.NewLine + string.Join(System.Environment.NewLine, errors));
        }

        return stream.ToArray();
    }

    /// <summary>A metadata reference to an in-memory image, such as one produced by <see cref="Compile"/>.</summary>
    public static MetadataReference ReferenceTo(byte[] image) => MetadataReference.CreateFromImage(image);

    private static IReadOnlyList<MetadataReference> LoadFrameworkReferences()
    {
        // .NET exposes the full set of platform assemblies through this app-context value; .NET Framework does not, so
        // fall back to the core framework assemblies from the runtime directory.
        var trusted = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(trusted))
        {
            return trusted.Split(Path.PathSeparator).Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
        }

        var runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
        return new[] { "mscorlib.dll", "System.dll", "System.Core.dll", "System.Runtime.dll", "netstandard.dll" }
            .Select(file => Path.Combine(runtimeDirectory, file))
            .Where(File.Exists)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();
    }
}
