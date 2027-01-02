// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;

namespace Honua.Protocols.Ogc.Classic.Wfs20;

// A client may name a feature type with a prefix of its own, bound to the type's namespace in the
// request. Binding rewrites such a name into one the endpoint resolves without guessing: a service
// namespace becomes "<service>:<layer>" and the shared feature namespace leaves the bare layer name.
// Names in lists are echoed back to clients, so there any other namespace keeps the name as written;
// a single feature element or action type name may also use "{uri}<layer>". An unbound prefix is kept,
// so it must name a published service.
internal static partial class WfsTypeNameBinding
{
    internal const string FeatureNamespacePrefix = "honua";
    internal const string FeatureNamespaceUri = "http://honua.io/wfs";
    internal const string ServiceNamespaceUriPrefix = FeatureNamespaceUri + "/";

    private const string NamespacesParameter = "NAMESPACES";
    private const string LegacyNamespaceParameter = "NAMESPACE";
    private const int MaxServicePrefixLength = 256;

    public static bool HasNamespaceParameters(IQueryCollection query)
        => query.ContainsKey(NamespacesParameter) || query.ContainsKey(LegacyNamespaceParameter);

    public static string ServiceNamespaceUri(string servicePrefix)
        => ServiceNamespaceUriPrefix + Uri.EscapeDataString(servicePrefix);

    // "{uri}<layer>" names a type by its namespace URI.
    public static (string NamespaceUri, string LocalName)? ParseExpanded(string typeName)
    {
        var close = typeName.IndexOf('}', StringComparison.Ordinal);
        return typeName.StartsWith('{') && close >= 2 && close < typeName.Length - 1
            ? (typeName[1..close], typeName[(close + 1)..])
            : null;
    }

    public static string Bind(string typeName, Func<string, string?> namespaceOfPrefix)
        => Split(typeName, namespaceOfPrefix) is { } name && QualifyByService(name.NamespaceUri, name.LocalName) is { } bound
            ? bound
            : typeName.Trim();

    public static string BindExpanded(string typeName, Func<string, string?> namespaceOfPrefix)
        => Split(typeName, namespaceOfPrefix) is { } name ? Qualify(name.NamespaceUri, name.LocalName) : typeName.Trim();

    public static string Qualify(string namespaceUri, string localName)
        => QualifyByService(namespaceUri, localName) ?? $"{{{namespaceUri}}}{localName}";

    private static (string NamespaceUri, string LocalName)? Split(string typeName, Func<string, string?> namespaceOfPrefix)
    {
        var trimmed = typeName.Trim();
        var separator = trimmed.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0 || separator == trimmed.Length - 1 || trimmed.StartsWith('{'))
        {
            return null;
        }

        var namespaceUri = namespaceOfPrefix(trimmed[..separator]);
        return string.IsNullOrEmpty(namespaceUri) ? null : (namespaceUri, trimmed[(separator + 1)..]);
    }

    private static string? QualifyByService(string namespaceUri, string localName)
    {
        if (string.Equals(namespaceUri, FeatureNamespaceUri, StringComparison.Ordinal) || namespaceUri.Length == 0)
        {
            return localName;
        }

        if (!namespaceUri.StartsWith(ServiceNamespaceUriPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var rawPrefix = namespaceUri[ServiceNamespaceUriPrefix.Length..];
        if (rawPrefix.Length > MaxServicePrefixLength * 3)
        {
            throw new ArgumentException(
                $"WFS service namespace prefix exceeds the maximum allowed length of {MaxServicePrefixLength} characters.");
        }

        var servicePrefix = Uri.UnescapeDataString(rawPrefix);
        if (servicePrefix.Length > MaxServicePrefixLength)
        {
            throw new ArgumentException(
                $"WFS service namespace prefix exceeds the maximum allowed length of {MaxServicePrefixLength} characters.");
        }

        return servicePrefix.Length > 0 && !string.Equals(servicePrefix, FeatureNamespacePrefix, StringComparison.Ordinal)
            ? $"{servicePrefix}:{localName}"
            : null;
    }

    // Separators and join parentheses are kept as written. Lists of one request share its budget.
    public static string? BindList(string? typeNames, Func<string, string?> namespaceOfPrefix, WfsTypeNameBudget budget)
    {
        if (string.IsNullOrWhiteSpace(typeNames))
        {
            return typeNames;
        }

        var builder = new System.Text.StringBuilder(Math.Min(typeNames.Length, WfsTypeNameBudget.MaxBoundLength));
        var position = 0;
        foreach (var match in TypeNameToken().EnumerateMatches(typeNames))
        {
            budget.ChargeName();
            Append(typeNames.AsSpan(position, match.Index - position));
            Append(Bind(typeNames.Substring(match.Index, match.Length), namespaceOfPrefix));
            position = match.Index + match.Length;
        }

        Append(typeNames.AsSpan(position));
        return builder.ToString();

        void Append(ReadOnlySpan<char> value)
        {
            budget.ChargeLength(value.Length);
            builder.Append(value);
        }
    }

    [GeneratedRegex(@"[^\s,()]+")]
    private static partial Regex TypeNameToken();

    public static void BindParameters(Dictionary<string, string> values)
    {
        if (FromParameters(values) is { } namespaceOfPrefix)
        {
            BindParameters(values, namespaceOfPrefix, new WfsTypeNameBudget());
        }
    }

    public static void BindParameters(
        Dictionary<string, string> values, Func<string, string?> namespaceOfPrefix, WfsTypeNameBudget budget)
    {
        foreach (var name in new[] { Wfs20Utilities.ParameterNames.TypeNames, Wfs20Utilities.ParameterNames.TypeName })
        {
            if (values.TryGetValue(name, out var typeNames) && !string.IsNullOrWhiteSpace(typeNames))
            {
                values[name] = BindList(typeNames, namespaceOfPrefix, budget)!;
            }
        }
    }

    public static Func<string, string?> InScopeOf(XElement element)
        => XmlPrefixScope.Of(element).NamespaceUriOf;

    // NAMESPACES=xmlns(prefix,uri),xmlns(prefix2,uri2) in WFS 2.0; WFS 1.1 wrote xmlns(prefix=uri).
    public static Func<string, string?>? FromParameters(IReadOnlyDictionary<string, string> values)
    {
        var bindings = ParseNamespaceBindings(
            values.GetValueOrDefault(NamespacesParameter) ?? values.GetValueOrDefault(LegacyNamespaceParameter));
        return bindings.Count == 0 ? null : prefix => bindings.GetValueOrDefault(prefix);
    }

    private static Dictionary<string, string> ParseNamespaceBindings(string? raw)
    {
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return bindings;
        }

        var position = 0;
        while ((position = raw.IndexOf("xmlns(", position, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var start = position + "xmlns(".Length;
            var end = raw.IndexOf(')', start);
            if (end < 0)
            {
                break;
            }

            var binding = raw[start..end];
            var separator = binding.IndexOfAny([',', '=']);
            if (separator > 0)
            {
                bindings[binding[..separator].Trim()] = binding[(separator + 1)..].Trim();
            }

            position = end + 1;
        }

        return bindings;
    }
}
