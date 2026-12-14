// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using NewRelic.Agent.Core.OtelDistro.Xml;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Matches a batch of <see cref="DistroXmlRuntimePoint"/>s against one loaded assembly's metadata, producing one
/// <see cref="DistroResolvedXmlPoint"/> per matching method. Takes the PE image as a <see cref="Stream"/> rather than a
/// <see cref="MetadataReader"/> on purpose -- Core is ILRepacked, and a public member exposing
/// <see cref="System.Reflection.Metadata"/> types would keep that library's types (and <c>ImmutableArray&lt;T&gt;</c>)
/// public in the repacked assembly, where they clash with the framework's copies in the plugin (see
/// <see cref="DistroAttributeScanner.Scan(Stream)"/>, which has the same constraint). Reuses
/// <see cref="DistroAttributeScanner"/>'s type-name and parameter-spelling helpers so the result agrees with what OTel's
/// native signature comparison expects and with what <see cref="DistroAttributeScanner"/>/<see cref="DistroCompanionWriter"/>
/// produce for the same method shape.
/// </summary>
/// <remarks>
/// Batched by assembly, not by point -- resolving every point of one loaded assembly costs one PE/metadata
/// read, not one per point (called once per loaded assembly; at the 2000-point scale, one read per assembly is
/// the difference between a cheap and an expensive run-time resolve).
/// </remarks>
public static class DistroXmlPointResolver
{
    // DistroCallTargetDefinition.TargetSignatureTypes is OTel's own format: the first element stands for the return
    // type wildcard, then one entry per parameter (see DistroAttributeInstrumenter.Register).
    private const string TargetSignatureReturnPlaceholder = "_";

    /// <summary>
    /// Matches every point in <paramref name="points"/> against <paramref name="peImage"/>'s metadata (read once), in
    /// input order. A point with no matching type or method contributes no entries. An explicit parameter list
    /// (<see cref="DistroXmlRuntimePoint.ParameterTypeNames"/> not null) requires an exact match on printed parameter
    /// spelling; a null (overload-wide) list matches every overload of the named method, each becoming its own resolved
    /// point with that overload's own arity and parameter spelling -- including an overload the part-2 eligibility rules
    /// reject (for example more than 8 parameters), which is still returned with its
    /// <see cref="DistroResolvedXmlPoint.SkipReason"/> set rather than silently dropped. Null or empty
    /// <paramref name="points"/>, or a <paramref name="peImage"/> with no readable metadata, returns an empty list.
    /// Never throws.
    /// </summary>
    /// <param name="points">The points to resolve, all targeting the same assembly. The caller keeps ownership.</param>
    /// <param name="peImage">A readable, seekable PE file (an assembly on disk or in memory). The caller keeps ownership of the stream.</param>
    public static IReadOnlyList<DistroResolvedXmlPoint> Resolve(IReadOnlyList<DistroXmlRuntimePoint> points, Stream peImage)
    {
        if (points == null || points.Count == 0 || peImage == null)
        {
            return Array.Empty<DistroResolvedXmlPoint>();
        }

        try
        {
            using var peReader = new PEReader(peImage, PEStreamOptions.LeaveOpen);
            if (!peReader.HasMetadata)
            {
                return Array.Empty<DistroResolvedXmlPoint>();
            }

            var reader = peReader.GetMetadataReader();
            if (!reader.IsAssembly)
            {
                return Array.Empty<DistroResolvedXmlPoint>();
            }

            var results = new List<DistroResolvedXmlPoint>();
            foreach (var point in points)
            {
                if (point == null)
                {
                    continue;
                }

                ResolveOnePoint(point, reader, results);
            }

            return results;
        }
        catch (Exception)
        {
            // An unreadable image (corrupt/truncated PE or metadata, or a stream that fails to read) in any shape
            // PEReader/MetadataReader or the walk below can throw it (BadImageFormatException, IOException,
            // ArgumentOutOfRangeException on a short read, ...): no point can be resolved against it, and this method
            // promises never to throw -- same contract as a caller resolving against an assembly it cannot trust.
            return Array.Empty<DistroResolvedXmlPoint>();
        }
    }

    private static void ResolveOnePoint(DistroXmlRuntimePoint point, MetadataReader reader, List<DistroResolvedXmlPoint> results)
    {
        var range = VersionRangeConverter.Convert(point.MinVersion, point.MaxVersion);
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (!string.Equals(DistroAttributeScanner.TypeName(reader, type), point.TypeName, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if (!reader.StringComparer.Equals(method.Name, point.MethodName))
                {
                    continue;
                }

                var (parameterTypeNames, skipReason) = DistroAttributeScanner.DescribeMethod(reader, type, method);
                if (point.ParameterTypeNames != null && !ParametersMatch(parameterTypeNames, point.ParameterTypeNames))
                {
                    continue;
                }

                results.Add(BuildResolved(point, parameterTypeNames, skipReason, range));
            }
        }
    }

    private static bool ParametersMatch(string[] actual, IReadOnlyList<string> expected)
    {
        if (actual.Length != expected.Count)
        {
            return false;
        }

        for (var i = 0; i < actual.Length; i++)
        {
            if (!string.Equals(actual[i], expected[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static DistroResolvedXmlPoint BuildResolved(DistroXmlRuntimePoint point, string[] parameterTypeNames, string skipReason, VersionRangeConversion range)
    {
        // Keyed on the matched method's own shape (not point.MethodKeyHash, which is shared by every expanded arity of
        // an overload-wide point): FunctionId/IntegrationTypeName must stay distinct per concrete method.
        var methodKey = DistroAttributeNames.MethodKey(new DistroAttributedMethod(point.AssemblyName, point.TypeName, point.MethodName, parameterTypeNames, 0u, skipReason));

        var signatureTypes = new string[parameterTypeNames.Length + 1];
        signatureTypes[0] = TargetSignatureReturnPlaceholder;
        Array.Copy(parameterTypeNames, 0, signatureTypes, 1, parameterTypeNames.Length);

        var definition = new DistroCallTargetDefinition(
            point.AssemblyName,
            point.TypeName,
            point.MethodName,
            signatureTypes,
            DistroAttributeNames.IntegrationTypeName(methodKey),
            range.MinMajor,
            range.MinMinor,
            range.MinPatch,
            range.MaxMajor,
            range.MaxMinor,
            range.MaxPatch);

        var site = new DistroInstrumentationSite(
            point.TracerFactoryName,
            point.MetricName,
            point.TracerArguments,
            point.AssemblyName,
            point.TypeName,
            point.MethodName,
            string.Join(",", parameterTypeNames),
            DistroAttributeNames.FunctionId(methodKey),
            point.PointKey,
            -1,
            defaultOff: false,
            logForwarding: point.LogForwarding);

        return new DistroResolvedXmlPoint(point, methodKey, parameterTypeNames.Length, parameterTypeNames, definition, site, skipReason);
    }
}
