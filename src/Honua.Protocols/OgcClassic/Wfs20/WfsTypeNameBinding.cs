// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Honua.Protocols.Ogc.Classic.Wfs20;

// A client may name a feature type with a prefix of its own, bound to the type's namespace in the
// request. Binding rewrites such a name into one the endpoint resolves without guessing: a service
// namespace becomes "<service>:<layer>", any other namespace becomes "{uri}<layer>", and the shared
// feature namespace leaves the bare layer name. An unbound prefix is kept, so it must name a
// published service.
internal static partial class WfsTypeNameBinding
{
    internal const string FeatureNamespacePrefix = "honua";
    internal const string FeatureNamespaceUri = "http://honua.io/wfs";
    internal const string ServiceNamespaceUriPrefix = FeatureNamespaceUri + "/";

    private const string NamespacesParameter = "NAMESPACES";
    private const string LegacyNamespaceParameter = "NAMESPACE";

    public static string ServiceNamespaceUri(string servicePrefix)
        => ServiceNamespaceUriPrefix + Uri.EscapeDataString(servicePrefix);

    public static bool TryParseExpanded(string typeName, out string namespaceUri, out string localName)
    {
        namespaceUri = string.Empty;
        localName = string.Empty;
        var close = typeName.IndexOf('}', StringComparison.Ordinal);
        if (!typeName.StartsWith('{') || close < 2 || close == typeName.Length - 1)
        {
            return false;
        }

        namespaceUri = typeName[1..close];
        localName = typeName[(close + 1)..];
        return true;
    }

    public static string Bind(string typeName, Func<string, string?> namespaceOfPrefix)
    {
        var trimmed = typeName.Trim();
        var separator = trimmed.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0 || separator == trimmed.Length - 1 || trimmed.StartsWith('{'))
        {
            return trimmed;
        }

        var namespaceUri = namespaceOfPrefix(trimmed[..separator]);
        return string.IsNullOrEmpty(namespaceUri)
            ? trimmed
            : Qualify(namespaceUri, trimmed[(separator + 1)..]);
    }

    public static string Qualify(string namespaceUri, string localName)
    {
        if (string.Equals(namespaceUri, FeatureNamespaceUri, StringComparison.Ordinal) || namespaceUri.Length == 0)
        {
            return localName;
        }

        var servicePrefix = namespaceUri.StartsWith(ServiceNamespaceUriPrefix, StringComparison.Ordinal)
            ? Uri.UnescapeDataString(namespaceUri[ServiceNamespaceUriPrefix.Length..])
            : string.Empty;
        return servicePrefix.Length > 0 && !string.Equals(servicePrefix, FeatureNamespacePrefix, StringComparison.Ordinal)
            ? $"{servicePrefix}:{localName}"
            : $"{{{namespaceUri}}}{localName}";
    }

    // Separators and join parentheses are kept as written.
    public static string? BindList(string? typeNames, Func<string, string?> namespaceOfPrefix)
        => string.IsNullOrWhiteSpace(typeNames)
            ? typeNames
            : TypeNameToken().Replace(typeNames, match => Bind(match.Value, namespaceOfPrefix));

    [GeneratedRegex(@"[^\s,()]+")]
    private static partial Regex TypeNameToken();

    public static Func<string, string?> InScopeOf(XElement element)
        => prefix => element.GetNamespaceOfPrefix(prefix)?.NamespaceName;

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
