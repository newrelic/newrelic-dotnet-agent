// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Reflection;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroAttributeFixtureCompilerTests
{
    private static string FindRepositoryFile(params string[] relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "FullAgent.sln")))
        {
            directory = directory.Parent;
        }

        Assert.That(directory, Is.Not.Null, "FullAgent.sln not found above " + AppContext.BaseDirectory);
        return Path.Combine(directory.FullName, Path.Combine(relativePath));
    }

    [Test]
    public void Compile_SourceWithErrors_Throws()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => DistroAttributeFixtureCompiler.Compile("public class { "));

        Assert.That(exception.Message, Does.Contain("did not compile"));
    }

    [Test]
    public void Compile_StrongNameKeyFile_SignsTheAssembly()
    {
        var keyFile = FindRepositoryFile("build", "keys", "NewRelicStrongNameKey.snk");
        Assert.That(File.Exists(keyFile), Is.True, "strong name key not found at " + keyFile);

        var image = DistroAttributeFixtureCompiler.Compile("public class Signed { }", "SignedFixture", keyFile);

        Assert.That(Assembly.Load(image).GetName().GetPublicKeyToken(), Is.Not.Empty);
    }

    [Test]
    public void Compile_WithoutKeyFile_IsUnsigned()
    {
        var image = DistroAttributeFixtureCompiler.Compile("public class Unsigned { }", "UnsignedFixture");

        Assert.That(Assembly.Load(image).GetName().GetPublicKeyToken(), Is.Empty);
    }
}
