// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NewRelic.Agent.Core.OtelDistro;

namespace NewRelic.OtelDistro.Plugin;

/// <summary>
/// The plugin's <see cref="IDistroOtelOwnership"/>: answers whether a method is already owned by one of OTel's own
/// built-in integration definitions for the current runtime, so the <see cref="DistroXmlPrecedenceGate"/> can enforce
/// the reversible precedence NR shipped &gt; OTel built-in &gt; customer XML (owner, 2026-12-02). A customer point that
/// lands on a method an OTel built-in integration owns is not registered and logs a Warn naming the owner.
/// </summary>
/// <remarks>
/// Built once from the loaded OTel assembly's <c>InstrumentMethodAttribute</c> definitions (read with
/// <see cref="OtelConfigProbe.ReadArguments"/>/<see cref="OtelConfigProbe.ReadStringArray"/> — the same reader
/// <see cref="OtelConfigProbe"/> uses, not a copy), minus the NR-636744 disabled trace instrumentation ids (the generated
/// <c>DisabledOtelTraceInstrumentationIds</c>, the single source of the disable list). The set is OTel's definitions,
/// not OTel's live-enabled set: this is constructed from <c>GetAllDefinitionsPayload</c>, before OTel's effective
/// settings are readable (<see cref="Plugin.Initialized"/>), and the owner's reversible-precedence choice is to suppress
/// customer XML wherever an OTel built-in definition could own the method. The loaded OTel assembly is already
/// runtime-specific, so its definitions are the current runtime's. Target matching is delegated to the shared Core
/// <see cref="DistroOtelTargetMatcher"/>, the same matcher <see cref="DistroOtelPrecedenceDiagnostics"/> uses, so the two
/// stay in lockstep. OTel Derived/Interface sites are matched only when the point's type string equals the base/interface
/// type itself; a derived override is not resolvable from the gate's strings alone (a false negative that never produces
/// a false suppression). Never throws from its members.
/// </remarks>
internal sealed class DistroOtelOwnership : IDistroOtelOwnership
{
    private const string InstrumentMethodAttributeName = "OpenTelemetry.AutoInstrumentation.Instrumentations.InstrumentMethodAttribute";

    private readonly Dictionary<string, List<OwnedMethod>> _byMethodName = new Dictionary<string, List<OwnedMethod>>(StringComparer.Ordinal);

    public DistroOtelOwnership(Assembly otelAssembly, IReadOnlyList<string> disabledTraceInstrumentationIds)
    {
        if (otelAssembly == null)
        {
            throw new ArgumentNullException(nameof(otelAssembly));
        }

        var disabled = new HashSet<string>(disabledTraceInstrumentationIds ?? new string[0], StringComparer.OrdinalIgnoreCase);
        Build(otelAssembly, disabled);
    }

    public bool IsOwnedByActiveBuiltInIntegration(string assemblyName, string typeName, string methodName, string[] parameterTypeNames, out string ownerId)
    {
        ownerId = null;
        try
        {
            if (assemblyName == null || typeName == null || methodName == null)
            {
                return false;
            }

            if (!_byMethodName.TryGetValue(MethodNameKey(typeName, methodName), out var candidates))
            {
                return false;
            }

            foreach (var owned in candidates)
            {
                if (DistroOtelTargetMatcher.AssemblyNamesEqual(owned.Assembly, assemblyName)
                    && DistroOtelTargetMatcher.SignaturesMatch(owned.Signature, parameterTypeNames))
                {
                    ownerId = owned.OwnerId;
                    return true;
                }
            }

            return false;
        }
        catch (Exception)
        {
            ownerId = null;
            return false;
        }
    }

    private void Build(Assembly otelAssembly, HashSet<string> disabled)
    {
        Type[] types;
        try
        {
            types = otelAssembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null).ToArray();
        }

        AddDefinitions(otelAssembly.GetCustomAttributesData(), disabled);
        foreach (var type in types)
        {
            AddDefinitions(type.GetCustomAttributesData(), disabled);
        }
    }

    private void AddDefinitions(IList<CustomAttributeData> attributes, HashSet<string> disabled)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.AttributeType.FullName != InstrumentMethodAttributeName)
            {
                continue;
            }

            var arguments = OtelConfigProbe.ReadArguments(attribute);
            if (!TryGetString(arguments, "integrationName", out var integration)
                || !TryGetString(arguments, "assemblyName", out var assembly)
                || !TryGetString(arguments, "typeName", out var type)
                || !TryGetString(arguments, "methodName", out var method))
            {
                continue;
            }

            // The integration id as its env var spells it (ADONET), the comparison key for the disable list.
            var id = integration.ToUpperInvariant();
            if (disabled.Contains(id))
            {
                continue;
            }

            var signature = OtelConfigProbe.ReadStringArray(arguments.TryGetValue("parameterTypeNames", out var parameters) ? parameters.Value : null);
            var key = MethodNameKey(type, method);
            if (!_byMethodName.TryGetValue(key, out var list))
            {
                list = new List<OwnedMethod>();
                _byMethodName[key] = list;
            }

            list.Add(new OwnedMethod(assembly, signature, id + " (" + integration + ")"));
        }
    }

    private static bool TryGetString(Dictionary<string, CustomAttributeTypedArgument> arguments, string name, out string value)
    {
        if (arguments.TryGetValue(name, out var argument) && argument.Value is string s)
        {
            value = s;
            return true;
        }

        value = null;
        return false;
    }

    private static string MethodNameKey(string typeName, string methodName) => typeName + "|" + methodName;

    private readonly struct OwnedMethod
    {
        public readonly string Assembly;
        public readonly IReadOnlyList<string> Signature;
        public readonly string OwnerId;

        public OwnedMethod(string assembly, IReadOnlyList<string> signature, string ownerId)
        {
            Assembly = assembly;
            Signature = signature;
            OwnerId = ownerId;
        }
    }
}
