// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Source for a stand-in of OTel's CallTarget types (same full names and shapes, ref structs included) plus
/// <c>TestDoubles.DistroCompanionTestCallTarget</c>, which has the plugin <c>DistroCallTarget</c>'s public signatures and
/// records each call in <c>Calls</c>: <c>{ "Begin", typeof(TIntegration), siteIndex, instance, args, argTypes }</c>,
/// <c>{ "End", state.State, exception }</c> and <c>{ "End`1", state.State, typeof(TReturn), returnValue, exception }</c>.
/// </summary>
public static class DistroCompanionStandIn
{
    public static byte[] Compile(string assemblyName, bool strongNamed) =>
        DistroAttributeFixtureCompiler.Compile(Source(), assemblyName, strongNamed ? RepositoryKeyFile() : null);

    /// <summary>The path of <c>build/keys/NewRelicStrongNameKey.snk</c>, the key Core embeds, found above the test directory.</summary>
    public static string RepositoryKeyFile()
    {
        for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "build", "keys", "NewRelicStrongNameKey.snk");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("build/keys/NewRelicStrongNameKey.snk was not found above the test directory.");
    }

    private static string Source()
    {
        var builder = new StringBuilder(@"
using System;
using System.Collections.Generic;
using OpenTelemetry.AutoInstrumentation.CallTarget;

namespace OpenTelemetry.AutoInstrumentation.CallTarget
{
    public readonly struct CallTargetState
    {
        public CallTargetState(object activity, object state) { Activity = activity; State = state; }
        public object Activity { get; }
        public object State { get; }
    }

    public readonly ref struct CallTargetReturn<T>
    {
        private readonly T _returnValue;
        public CallTargetReturn(T returnValue) { _returnValue = returnValue; }
        public T GetReturnValue() => _returnValue;
    }

    public readonly ref struct CallTargetReturn
    {
        public static CallTargetReturn GetDefault() => default;
    }
}

namespace TestDoubles
{
    public static class DistroCompanionTestCallTarget
    {
        public static readonly List<object[]> Calls = new List<object[]>();

        public static void End<TReturn>(in CallTargetState state, TReturn returnValue, Exception exception) =>
            Calls.Add(new object[] { ""End`1"", state.State, typeof(TReturn), returnValue, exception });

        public static void End(in CallTargetState state, Exception exception) =>
            Calls.Add(new object[] { ""End"", state.State, exception });

        private static CallTargetState Record(Type integration, int siteIndex, object instance, object[] args, Type[] argTypes)
        {
            Calls.Add(new object[] { ""Begin"", integration, siteIndex, instance, args, argTypes });
            return new CallTargetState(null, ""state-"" + siteIndex);
        }
");
        for (var arity = 0; arity <= 8; arity++)
        {
            var range = Enumerable.Range(1, arity).ToList();
            var typeParameters = string.Concat(range.Select(i => ", TArg" + i));
            var parameters = string.Concat(range.Select(i => ", TArg" + i + " arg" + i));
            var args = string.Join(", ", range.Select(i => "arg" + i));
            var argTypes = string.Join(", ", range.Select(i => "typeof(TArg" + i + ")"));
            builder.AppendLine($"        public static CallTargetState Begin<TIntegration, TTarget{typeParameters}>(int siteIndex, TTarget instance{parameters}) =>");
            builder.AppendLine($"            Record(typeof(TIntegration), siteIndex, instance, new object[] {{ {args} }}, new Type[] {{ {argTypes} }});");
        }

        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString();
    }
}
