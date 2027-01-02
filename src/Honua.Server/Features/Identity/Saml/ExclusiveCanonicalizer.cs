// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;

namespace Honua.Server.Features.Identity.Saml;

// SAML verification uses this exclusive canonicalization because the framework signed-XML types are not trim-friendly.
internal static class ExclusiveCanonicalizer
{
    internal const int MaxElementDepth = 128;

    private static readonly XNamespace XmlNs = "http://www.w3.org/XML/1998/namespace";

    public static byte[] Canonicalize(
        XElement element,
        IReadOnlyList<string> inclusivePrefixes,
        XElement? excludedChild = null)
    {
        ArgumentNullException.ThrowIfNull(element);

        var builder = new StringBuilder(1024);
        var inclusive = new HashSet<string>(
            (inclusivePrefixes ?? []).Select(static prefix =>
                string.Equals(prefix, "#default", StringComparison.Ordinal) ? string.Empty : prefix),
            StringComparer.Ordinal);

        var state = new CanonicalizeState(
            new CanonicalOutput(builder, inclusive, excludedChild),
            element.Parent is { } parent ? XmlPrefixScope.Of(parent) : null,
            Depth: 0);

        // Rendered-namespace context inherited from ancestors: maps prefix -> URI that has
        // already been output by an enclosing (already-rendered) element. For a detached or
        // top-level element this starts empty; Exclusive C14N intentionally does not inherit
        // unused ancestor namespaces.
        WriteElement(state, element, new Dictionary<string, string>(StringComparer.Ordinal));

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private readonly record struct CanonicalOutput(
        StringBuilder Builder,
        HashSet<string> InclusivePrefixes,
        XElement? ExcludedChild);

    private readonly record struct CanonicalizeState(
        CanonicalOutput Output,
        XmlPrefixScope? EnclosingScope,
        int Depth);

    private readonly record struct QualifiedName(string? Prefix, string LocalName, string NamespaceUri)
    {
        public static QualifiedName ForElement(XElement element, XmlPrefixScope scope)
        {
            var namespaceUri = element.Name.NamespaceUri();
            if (namespaceUri.Length == 0)
            {
                return new QualifiedName(null, element.Name.LocalName, string.Empty);
            }

            var writtenPrefix = element.WrittenPrefix();
            var prefix = writtenPrefix is not null
                ? (writtenPrefix.Length == 0 ? null : writtenPrefix)
                : scope.PrefixOf(namespaceUri);
            return new QualifiedName(prefix, element.Name.LocalName, namespaceUri);
        }

        public static QualifiedName ForAttribute(XAttribute attribute, XmlPrefixScope scope)
        {
            var namespaceUri = attribute.Name.NamespaceUri();
            if (namespaceUri.Length == 0)
            {
                return new QualifiedName(null, attribute.Name.LocalName, string.Empty);
            }

            var writtenPrefix = attribute.WrittenPrefix();
            var prefix = writtenPrefix is not null
                ? (writtenPrefix.Length == 0 ? null : writtenPrefix)
                : scope.PrefixOf(namespaceUri);
            return new QualifiedName(prefix, attribute.Name.LocalName, namespaceUri);
        }

        public override string ToString()
            => NamespaceUri.Length == 0 || string.IsNullOrEmpty(Prefix) ? LocalName : $"{Prefix}:{LocalName}";
    }

    private readonly record struct QualifiedAttribute(QualifiedName Name, string Value);

    private static void WriteElement(
        CanonicalizeState state,
        XElement element,
        Dictionary<string, string> renderedNamespaces)
    {
        if (state.Depth >= MaxElementDepth)
        {
            throw new XmlException($"XML element nesting depth exceeds the maximum allowed depth of {MaxElementDepth}.");
        }

        var (builder, inclusivePrefixes, excludedChild) = state.Output;
        var scope = state.EnclosingScope is { } enclosing ? enclosing.Enter(element) : XmlPrefixScope.Of(element);
        var elementName = QualifiedName.ForElement(element, scope);
        var attributes = element.Attributes()
            .Where(static attribute => !attribute.DeclaresNamespace())
            .Select(attribute => new QualifiedAttribute(QualifiedName.ForAttribute(attribute, scope), attribute.Value))
            .ToArray();
        // Determine the namespaces this element must render. Under Exclusive C14N an element
        // renders a namespace node when (a) it is "visibly utilized" by the element name or one
        // of its attributes and not already rendered with the same value by an ancestor, or
        // (b) its prefix appears in the InclusiveNamespaces PrefixList.
        var localRendered = new Dictionary<string, string>(renderedNamespaces, StringComparer.Ordinal);
        var namespacesToOutput = new SortedDictionary<string, string>(PrefixComparer.Instance);

        // (a) the element's own namespace.
        ConsiderNamespace(elementName, localRendered, namespacesToOutput);

        // (a) namespaces used by qualified attributes.
        foreach (var attribute in attributes.Where(static attribute => attribute.Name.NamespaceUri.Length != 0))
        {
            ConsiderNamespace(attribute.Name, localRendered, namespacesToOutput);
        }

        // (b) InclusiveNamespaces PrefixList entries that are in scope on this element.
        if (inclusivePrefixes.Count > 0)
        {
            foreach (var prefix in inclusivePrefixes)
            {
                var uri = ResolveInScopeNamespace(scope, prefix);
                if (uri is null)
                {
                    if (prefix.Length == 0 &&
                        localRendered.TryGetValue(string.Empty, out var renderedDefault) &&
                        renderedDefault.Length != 0)
                    {
                        namespacesToOutput[string.Empty] = string.Empty;
                        localRendered[string.Empty] = string.Empty;
                    }

                    continue;
                }

                if (!localRendered.TryGetValue(prefix, out var alreadyRendered) ||
                    !string.Equals(alreadyRendered, uri, StringComparison.Ordinal))
                {
                    namespacesToOutput[prefix] = uri;
                    localRendered[prefix] = uri;
                }
            }
        }

        var qualifiedName = elementName.ToString();

        builder.Append('<').Append(qualifiedName);

        // Namespace declarations first, ordered by prefix (default namespace, prefix ""), then
        // attributes ordered by (namespace URI, local name).
        foreach (var ns in namespacesToOutput)
        {
            if (ns.Key.Length == 0)
            {
                builder.Append(" xmlns=\"");
            }
            else
            {
                builder.Append(" xmlns:").Append(ns.Key).Append("=\"");
            }

            AppendEscapedAttributeValue(builder, ns.Value);
            builder.Append('"');
        }

        foreach (var attribute in attributes.OrderBy(static attribute => attribute.Name, AttributeNameComparer.Instance))
        {
            builder.Append(' ').Append(attribute.Name.ToString()).Append("=\"");
            AppendEscapedAttributeValue(builder, attribute.Value);
            builder.Append('"');
        }

        builder.Append('>');

        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XElement childElement when !ReferenceEquals(childElement, excludedChild):
                    WriteElement(state with { EnclosingScope = scope, Depth = state.Depth + 1 }, childElement, localRendered);
                    break;
                case XText text:
                    AppendEscapedText(builder, text.Value);
                    break;
                // Comments are excluded (C14N without comments); processing instructions in
                // SAML assertions are not expected and are omitted.
                default:
                    break;
            }
        }

        builder.Append("</").Append(qualifiedName).Append('>');
    }

    private static void ConsiderNamespace(
        QualifiedName name,
        Dictionary<string, string> rendered,
        SortedDictionary<string, string> toOutput)
    {
        var uri = name.NamespaceUri;

        // The XML namespace is implicitly declared and never rendered.
        if (string.Equals(uri, XmlNs.NamespaceName, StringComparison.Ordinal))
        {
            return;
        }

        // A name whose namespace no prefix in scope declares is in the default namespace.
        var prefix = name.Prefix ?? string.Empty;

        // Attributes in no namespace contribute nothing; an element in no namespace only needs
        // a default-namespace undeclaration if an ancestor rendered one (handled below).
        if (uri.Length == 0)
        {
            if (prefix.Length == 0 && rendered.TryGetValue(string.Empty, out var current) && current.Length != 0)
            {
                // Default namespace must be undeclared: xmlns="".
                toOutput[string.Empty] = string.Empty;
                rendered[string.Empty] = string.Empty;
            }

            return;
        }

        if (rendered.TryGetValue(prefix, out var renderedUri) && string.Equals(renderedUri, uri, StringComparison.Ordinal))
        {
            return;
        }

        toOutput[prefix] = uri;
        rendered[prefix] = uri;
    }

    private static string? ResolveInScopeNamespace(XmlPrefixScope scope, string prefix)
    {
        var uri = prefix.Length == 0 ? scope.DefaultNamespaceUri : scope.NamespaceUriOf(prefix);
        return string.IsNullOrEmpty(uri) ? null : uri;
    }

    private static void AppendEscapedAttributeValue(StringBuilder builder, string value)
    {
        foreach (var c in value)
        {
            switch (c)
            {
                case '&': builder.Append("&amp;"); break;
                case '<': builder.Append("&lt;"); break;
                case '"': builder.Append("&quot;"); break;
                case '\t': builder.Append("&#x9;"); break;
                case '\n': builder.Append("&#xA;"); break;
                case '\r': builder.Append("&#xD;"); break;
                default: builder.Append(c); break;
            }
        }
    }

    private static void AppendEscapedText(StringBuilder builder, string value)
    {
        foreach (var c in value)
        {
            switch (c)
            {
                case '&': builder.Append("&amp;"); break;
                case '<': builder.Append("&lt;"); break;
                case '>': builder.Append("&gt;"); break;
                case '\r': builder.Append("&#xD;"); break;
                default: builder.Append(c); break;
            }
        }
    }

    private sealed class PrefixComparer : IComparer<string>
    {
        public static readonly PrefixComparer Instance = new();

        public int Compare(string? x, string? y) => string.CompareOrdinal(x, y);
    }

    private sealed class AttributeNameComparer : IComparer<QualifiedName>
    {
        public static readonly AttributeNameComparer Instance = new();

        public int Compare(QualifiedName x, QualifiedName y)
        {
            // Attributes in no namespace sort before namespaced attributes; otherwise by URI.
            var nsCompare = string.CompareOrdinal(x.NamespaceUri, y.NamespaceUri);
            return nsCompare != 0 ? nsCompare : string.CompareOrdinal(x.LocalName, y.LocalName);
        }
    }
}
