// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Reflection;
using System.Text;
using NewRelic.Agent.Core.OtelDistro.Xml;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Deterministic names for the run-time "companion" integration assemblies that carry the CallTarget integrations generated
/// for <c>[Transaction]</c>/<c>[Trace]</c> methods, and for the keys and ids derived from the methods themselves. Every
/// format here is a contract (the same inputs must produce the same names in every process and every agent version), so
/// each is pinned by golden-value tests.
/// </summary>
public static class DistroAttributeNames
{
    private const ulong HighBit = 0x8000000000000000UL;
    private const string NamespaceName = "NewRelic.OtelDistro.Attr";
    private const string CompanionPrefix = NamespaceName + "._";
    private const string IntegrationTypePrefix = NamespaceName + ".NrAttr_";
    private const int HashLength = 16;

    /// <summary>
    /// <c>&lt;assembly simple name&gt;|&lt;type full name&gt;|&lt;method name&gt;|&lt;comma-joined parameter type full names&gt;</c>.
    /// </summary>
    public static string MethodKey(DistroAttributedMethod method) =>
        method.AssemblyName + "|" + method.TypeName + "|" + method.MethodName + "|" + string.Join(",", method.ParameterTypeNames);

    /// <summary>
    /// 16 uppercase hex digits of FNV-1a 64 over the UTF-8 bytes of <c>&lt;simple name&gt;|&lt;version&gt;|&lt;public key token as
    /// lowercase hex, or "null"&gt;</c>. A null version is written <c>null</c>; a null or empty token is written <c>null</c>.
    /// </summary>
    public static string IdentityHash(string simpleName, Version version, byte[] publicKeyToken)
    {
        var token = "null";
        if (publicKeyToken != null && publicKeyToken.Length > 0)
        {
            var sb = new StringBuilder(publicKeyToken.Length * 2);
            foreach (var b in publicKeyToken)
            {
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }

            token = sb.ToString();
        }

        var versionText = version == null ? "null" : version.ToString();
        return Hash16(simpleName + "|" + versionText + "|" + token);
    }

    /// <summary>
    /// <see cref="IdentityHash(string, Version, byte[])"/> of an assembly name as <see cref="Assembly.GetName()"/>
    /// reports it (the 4-part version and the public key token). Every code path that names a loaded assembly's
    /// companions (registration, resolve, the plugin's lookup of the loaded assembly) goes through this, so all agree.
    /// </summary>
    public static string IdentityHash(AssemblyName name) => IdentityHash(name.Name, name.Version, name.GetPublicKeyToken());

    /// <summary><c>NewRelic.OtelDistro.Attr._&lt;identityHash&gt;_&lt;batch&gt;</c>.</summary>
    public static string CompanionName(string identityHash, int batch) =>
        CompanionPrefix + identityHash + "_" + batch.ToString(CultureInfo.InvariantCulture);

    /// <summary><c>NewRelic.OtelDistro.Attr.NrAttr_&lt;16 hex digits of FNV-1a 64 over the method key&gt;</c>.</summary>
    public static string IntegrationTypeName(string methodKey) => IntegrationTypePrefix + Hash16(methodKey);

    /// <summary>
    /// FNV-1a 64 over the UTF-8 bytes of <c>"attr|" + methodKey</c> with the high bit set (so it never collides with a real
    /// CLR FunctionID). The prefix keeps this input space disjoint from the generators' <c>FunctionIdHasher</c>.
    /// </summary>
    public static ulong FunctionId(string methodKey) => Fnv1a64.AddUtf8(Fnv1a64.OffsetBasis, "attr|" + methodKey) | HighBit;

    /// <summary>
    /// Parses a companion assembly name, given either as a simple name or a full display name
    /// (<c>name, Version=..., Culture=..., PublicKeyToken=...</c>). Returns false for any other name, a hash that is not 16
    /// hex digits, or a batch that is not a positive decimal integer. The hash is returned in uppercase. Never throws.
    /// </summary>
    public static bool TryParseCompanionName(string assemblyName, out string identityHash, out int batch)
    {
        identityHash = null;
        batch = 0;

        if (string.IsNullOrEmpty(assemblyName))
        {
            return false;
        }

        var comma = assemblyName.IndexOf(',');
        var simpleName = (comma < 0 ? assemblyName : assemblyName.Substring(0, comma)).Trim();
        if (!simpleName.StartsWith(CompanionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = simpleName.Substring(CompanionPrefix.Length);
        if (rest.Length < HashLength + 2 || rest[HashLength] != '_')
        {
            return false;
        }

        for (var i = 0; i < HashLength; i++)
        {
            if (!Uri.IsHexDigit(rest[i]))
            {
                return false;
            }
        }

        var batchText = rest.Substring(HashLength + 1);
        foreach (var c in batchText)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        if (!int.TryParse(batchText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedBatch) || parsedBatch < 1)
        {
            return false;
        }

        // IdentityHash writes uppercase; a name can come back lowercased, and every lookup is ordinal.
        identityHash = rest.Substring(0, HashLength).ToUpperInvariant();
        batch = parsedBatch;
        return true;
    }

    private static string Hash16(string text) =>
        Fnv1a64.AddUtf8(Fnv1a64.OffsetBasis, text).ToString("X16", CultureInfo.InvariantCulture);
}
