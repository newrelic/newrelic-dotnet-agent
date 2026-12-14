// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Reversible precedence rule (owner, 2026-12-02): NR shipped &gt; OTel built-in &gt; customer XML. A customer
/// <see cref="DistroResolvedXmlPoint"/> on a method a compiled NR shipped site currently owns (<c>on</c>), or an OTel
/// built-in integration active in this process owns, is not allowed to register. Stateless: <see cref="Check"/> is
/// re-evaluated on every live change by the instrumenter, so a shipped site turning off (or an OTel integration
/// loading later) is picked up on the next call rather than cached here.
/// </summary>
public sealed class DistroXmlPrecedenceGate
{
    private readonly DistroSiteDirectory _directory;
    private readonly IDistroOtelOwnership _otelOwnership;

    // Built once at construction from the fixed compiled table (~2000 points at scale): an explicit-signature
    // method-shape key to every build-time site index that carries it (real shipped tables DO have duplicate exact
    // keys -- SourcedXmlPoint.DistinguishByTracerFactory keeps two points with different tracer factories, at least
    // one default-off, side by side for the same assembly/type/method/parameters) plus each one's human-actionable
    // owner id. "Any ON one owns" is a short list scan, same as the overload-wide index below; the on-state is
    // re-read live through _directory for every call.
    private readonly Dictionary<string, List<ShippedOwner>> _shippedExactByMethodKey;

    // Overload-wide shipped sites (see BuildShippedIndexes), keyed by method name only (no signature): every arity
    // of the same point lands under the same key, so "any ON one owns" is a short list scan (<= MaxParameters + 1).
    private readonly Dictionary<string, List<ShippedOwner>> _shippedOverloadWideByMethodName;

    public DistroXmlPrecedenceGate(DistroInstrumentationSites buildTime, DistroSiteDirectory directory, IDistroOtelOwnership otelOwnership)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _otelOwnership = otelOwnership ?? throw new ArgumentNullException(nameof(otelOwnership));
        BuildShippedIndexes(buildTime, out _shippedExactByMethodKey, out _shippedOverloadWideByMethodName);
    }

    /// <summary>
    /// Whether <paramref name="resolved"/> may be registered: NR-shipped ownership (an explicit-signature compiled
    /// site with the same assembly, type, method and signature, or an overload-wide compiled site for the same
    /// method, that is currently on) wins first, then OTel built-in ownership, then the point is allowed. Never
    /// throws for a non-null <paramref name="resolved"/>.
    /// </summary>
    public DistroPrecedenceDecision Check(DistroResolvedXmlPoint resolved)
    {
        if (resolved == null)
        {
            throw new ArgumentNullException(nameof(resolved));
        }

        var point = resolved.Point;
        var methodKey = MethodKey(point.AssemblyName, point.TypeName, point.MethodName, resolved.ParameterTypeNames);
        if (_shippedExactByMethodKey.TryGetValue(methodKey, out var exactCandidates) && TryFindOn(exactCandidates, out var exactOwner))
        {
            return DistroPrecedenceDecision.Deny("NR", exactOwner.OwnerId);
        }

        var methodNameKey = MethodNameKey(point.AssemblyName, point.TypeName, point.MethodName);
        if (_shippedOverloadWideByMethodName.TryGetValue(methodNameKey, out var overloadWideCandidates) && TryFindOn(overloadWideCandidates, out var overloadWideOwner))
        {
            return DistroPrecedenceDecision.Deny("NR", overloadWideOwner.OwnerId);
        }

        if (_otelOwnership.IsOwnedByActiveBuiltInIntegration(point.AssemblyName, point.TypeName, point.MethodName, resolved.ParameterTypeNames, out var otelOwnerId))
        {
            return DistroPrecedenceDecision.Deny("OTel", otelOwnerId);
        }

        return DistroPrecedenceDecision.Allow();
    }

    private static void BuildShippedIndexes(DistroInstrumentationSites buildTime, out Dictionary<string, List<ShippedOwner>> exactByMethodKey, out Dictionary<string, List<ShippedOwner>> overloadWideByMethodName)
    {
        exactByMethodKey = new Dictionary<string, List<ShippedOwner>>(StringComparer.Ordinal);
        overloadWideByMethodName = new Dictionary<string, List<ShippedOwner>>(StringComparer.Ordinal);
        if (buildTime == null)
        {
            return;
        }

        for (var i = 0; i < buildTime.Count; i++)
        {
            if (!buildTime.TryGet(i, out var site))
            {
                continue;
            }

            var owner = new ShippedOwner(i, OwnerId(site));

            // Per IntegrationSourceEmitter.OverloadWideIntegration (IntegrationSourceEmitter.cs ~209-217): a
            // shipped point with no `parameters` attribute compiles to one site per arity (0..MaxParameters), and
            // every one of those sites carries ArgumentSignature "" -- the real per-arity types live only in the
            // signature TABLE the writer emits, which DistroInstrumentationSite does not expose (it has no arity or
            // signature-types property, and TableEntryFlags carries only DefaultOff/LogForwarding). So there is no
            // bit anywhere on DistroInstrumentationSite/DistroInstrumentationSites that tells an overload-wide site
            // apart from a genuinely explicit zero-parameter site (which also prints ArgumentSignature "").
            // Conservatively, per the owner's ruling, EVERY empty-signature shipped site is treated as overload-wide:
            // it owns every arity of its method, matching agent mode's own "no parameters attribute matches every
            // overload" rule. The customer losing out on the (rare) genuine explicit zero-parameter case is the safe
            // side of the ruling.
            if (site.ArgumentSignature.Length == 0)
            {
                var nameKey = MethodNameKey(site.AssemblyName, site.TypeName, site.MethodName);
                if (!overloadWideByMethodName.TryGetValue(nameKey, out var owners))
                {
                    owners = new List<ShippedOwner>();
                    overloadWideByMethodName[nameKey] = owners;
                }

                owners.Add(owner);
                continue;
            }

            // Real shipped tables DO contain duplicate exact keys: SourcedXmlPoint.DistinguishByTracerFactory keeps
            // two shipped points with different tracer factories, at least one default-off, side by side for the
            // same assembly/type/method/parameters (so each gets its own function id and site). Every site for the
            // key is kept; Check treats "any ON one owns" the same way it does for the overload-wide index.
            var key = MethodKey(site.AssemblyName, site.TypeName, site.MethodName, site.ArgumentSignature);
            if (!exactByMethodKey.TryGetValue(key, out var exactOwners))
            {
                exactOwners = new List<ShippedOwner>();
                exactByMethodKey[key] = exactOwners;
            }

            exactOwners.Add(owner);
        }
    }

    // True, with the first currently-on candidate, when any site in candidates is on (live, via _directory); false,
    // with the default, when none is (including an empty list). "Any ON one owns" applies identically to the exact
    // and overload-wide indexes -- a duplicate exact-key site (DistinguishByTracerFactory) and a per-arity
    // overload-wide site are both just "one of several sites for this key", so one scan covers both.
    private bool TryFindOn(List<ShippedOwner> candidates, out ShippedOwner owner)
    {
        foreach (var candidate in candidates)
        {
            if (_directory.IsOn(candidate.SiteIndex))
            {
                owner = candidate;
                return true;
            }
        }

        owner = default;
        return false;
    }

    // Site.ArgumentSignature is already the comma-joined parameter type names (DistroXmlPointResolver.BuildResolved
    // writes it the same way), so the string form below is the common ground between a compiled site and a resolved
    // point.
    private static string MethodKey(string assemblyName, string typeName, string methodName, string[] parameterTypeNames) =>
        MethodKey(assemblyName, typeName, methodName, string.Join(",", parameterTypeNames));

    private static string MethodKey(string assemblyName, string typeName, string methodName, string argumentSignature) =>
        assemblyName + "|" + typeName + "|" + methodName + "|" + argumentSignature;

    private static string MethodNameKey(string assemblyName, string typeName, string methodName) =>
        assemblyName + "|" + typeName + "|" + methodName;

    // Human-actionable: the shipped integration's tracer factory name, plus the shipped XML file index when the site
    // did not come from the plugin's own XML (-1). The gate has no DistroShippedXmlManifest to resolve that index to
    // a home file name, so the index is what gets logged.
    private static string OwnerId(DistroInstrumentationSite site) =>
        site.SourceFile >= 0 ? site.TracerFactoryName + " (shipped file #" + site.SourceFile + ")" : site.TracerFactoryName;

    private readonly struct ShippedOwner
    {
        public readonly int SiteIndex;
        public readonly string OwnerId;

        public ShippedOwner(int siteIndex, string ownerId)
        {
            SiteIndex = siteIndex;
            OwnerId = ownerId;
        }
    }
}
