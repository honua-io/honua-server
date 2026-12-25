// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;

namespace Honua.Core.Features.Infrastructure.Validation;

// Serializes XElement subtrees with a hard character cap and without re-emitting unused
// ancestor namespace declarations on every element.
public static class BoundedXmlElementSerializer
{
    private static readonly XmlWriterSettings FragmentSettings = new()
    {
        OmitXmlDeclaration = true,
        ConformanceLevel = ConformanceLevel.Fragment,
        Indent = false,
        CheckCharacters = false,
    };

    public static string SerializeInnerNodes(XElement container, int maxCharacters)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCharacters, 1);

        using var buffer = new BoundedStringWriter(maxCharacters);
        using (var writer = XmlWriter.Create(buffer, FragmentSettings))
        {
            var enclosing = new EnclosingNamespaces(XmlPrefixScope.Of(container));
            foreach (var node in container.Nodes())
            {
                WriteNode(writer, node, enclosing);
            }
        }

        return buffer.ToString();
    }

    public static string SerializeElementWithReferencedNamespaces(XElement element, int maxCharacters)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCharacters, 1);

        var ancestorNamespaces = CollectReferencedAncestorNamespaces(element);
        using var buffer = new BoundedStringWriter(maxCharacters);
        using (var writer = XmlWriter.Create(buffer, FragmentSettings))
        {
            WriteElement(writer, element, new EnclosingNamespaces(EnclosingScope(element), ancestorNamespaces));
        }

        return buffer.ToString();
    }

    private static XmlPrefixScope EnclosingScope(XElement element)
        => element.Parent is { } parent ? XmlPrefixScope.Of(parent) : XmlPrefixScope.Outermost;

    private readonly record struct EnclosingNamespaces(
        XmlPrefixScope Scope,
        Dictionary<string, string>? DeclareOnElement = null);

    private static void WriteNode(XmlWriter writer, XNode node, EnclosingNamespaces enclosing)
    {
        switch (node)
        {
            case XElement childElement:
                WriteElement(writer, childElement, enclosing);
                break;
            case XCData cdata:
                writer.WriteCData(cdata.Value);
                break;
            case XText text:
                writer.WriteString(text.Value);
                break;
        }
    }

    private static void WriteElement(XmlWriter writer, XElement element, EnclosingNamespaces enclosing)
    {
        var scope = enclosing.Scope.Enter(element);
        var ns = element.Name.NamespaceUri();
        var prefix = string.IsNullOrEmpty(ns)
            ? string.Empty
            : scope.PrefixOf(ns) ?? string.Empty;

        writer.WriteStartElement(prefix, element.Name.LocalName, ns);
        WriteNamespaceAttributes(writer, element, new ElementWriteContext(prefix, ns, enclosing.DeclareOnElement));
        WriteValueAttributes(writer, element, scope);

        foreach (var child in element.Nodes())
        {
            WriteNode(writer, child, new EnclosingNamespaces(scope));
        }

        writer.WriteEndElement();
    }

    private readonly record struct ElementWriteContext(
        string ElementPrefix,
        string ElementNs,
        Dictionary<string, string>? ExtraNamespaces);

    private static void WriteNamespaceAttributes(
        XmlWriter writer,
        XElement element,
        ElementWriteContext context)
    {
        var declaredPrefixes = WriteElementNamespaceDeclarations(writer, element, context);
        if (context.ExtraNamespaces is null)
        {
            return;
        }

        WriteExtraNamespaceDeclarations(writer, context, declaredPrefixes);
    }

    private static HashSet<string>? WriteElementNamespaceDeclarations(
        XmlWriter writer,
        XElement element,
        ElementWriteContext context)
    {
        HashSet<string>? declaredPrefixes = null;
        foreach (var attribute in element.Attributes())
        {
            if (!attribute.DeclaresNamespace())
            {
                continue;
            }

            var declaredPrefix = attribute.DeclaredPrefix();
            declaredPrefixes ??= new HashSet<string>(StringComparer.Ordinal);
            declaredPrefixes.Add(declaredPrefix);

            if (!IsElementOwnNamespace(declaredPrefix, attribute.Value, context))
            {
                WriteNamespaceDeclaration(writer, declaredPrefix, attribute.Value);
            }
        }

        return declaredPrefixes;
    }

    private static void WriteExtraNamespaceDeclarations(
        XmlWriter writer,
        ElementWriteContext context,
        HashSet<string>? declaredPrefixes)
    {
        foreach (var (prefix, uri) in context.ExtraNamespaces!)
        {
            if ((declaredPrefixes is not null && declaredPrefixes.Contains(prefix))
                || IsElementOwnNamespace(prefix, uri, context))
            {
                continue;
            }

            WriteNamespaceDeclaration(writer, prefix, uri);
        }
    }

    private static bool IsElementOwnNamespace(string prefix, string uri, ElementWriteContext context)
        => string.Equals(prefix, context.ElementPrefix, StringComparison.Ordinal)
           && string.Equals(uri, context.ElementNs, StringComparison.Ordinal);

    private static void WriteNamespaceDeclaration(XmlWriter writer, string prefix, string uri)
    {
        if (prefix.Length == 0)
        {
            writer.WriteAttributeString("xmlns", uri);
        }
        else
        {
            writer.WriteAttributeString("xmlns", prefix, null, uri);
        }
    }

    private static void WriteValueAttributes(XmlWriter writer, XElement element, XmlPrefixScope scope)
    {
        foreach (var attribute in element.Attributes())
        {
            if (attribute.DeclaresNamespace())
            {
                continue;
            }

            var attrNs = attribute.Name.NamespaceUri();
            if (string.IsNullOrEmpty(attrNs))
            {
                writer.WriteAttributeString(attribute.Name.LocalName, attribute.Value);
                continue;
            }

            var attrPrefix = scope.PrefixOf(attrNs);
            writer.WriteAttributeString(attrPrefix, attribute.Name.LocalName, attrNs, attribute.Value);
        }
    }

    private static Dictionary<string, string>? CollectReferencedAncestorNamespaces(XElement element)
    {
        var ancestorMap = CollectAncestorNamespaceMap(element);
        if (ancestorMap is null || ancestorMap.Count == 0)
        {
            return null;
        }

        var referenced = new Dictionary<string, string>(StringComparer.Ordinal);
        CollectReferencedPrefixes(element, new PrefixCollectionState(ancestorMap, referenced, EnclosingScope(element)));
        return referenced.Count == 0 ? null : referenced;
    }

    private static Dictionary<string, string>? CollectAncestorNamespaceMap(XElement element)
    {
        Dictionary<string, string>? map = null;
        for (var ancestor = element.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            foreach (var attribute in ancestor.Attributes())
            {
                if (!attribute.DeclaresNamespace())
                {
                    continue;
                }

                var prefix = attribute.DeclaredPrefix();
                map ??= new Dictionary<string, string>(StringComparer.Ordinal);
                map.TryAdd(prefix, attribute.Value);
            }
        }

        return map;
    }

    private static void CollectReferencedPrefixes(XElement element, PrefixCollectionState enclosing)
    {
        var state = enclosing with { Scope = enclosing.Scope.Enter(element) };
        TryRecordNamespace(element.Name.NamespaceUri(), state);
        foreach (var attribute in element.Attributes().Where(static attribute => !attribute.DeclaresNamespace()))
        {
            TryRecordNamespace(attribute.Name.NamespaceUri(), state);
            ScanQNamePrefixes(attribute.Value, state);
        }

        foreach (var textNode in element.Nodes().OfType<XText>())
        {
            ScanQNamePrefixes(textNode.Value, state);
        }

        foreach (var child in element.Elements())
        {
            CollectReferencedPrefixes(child, state);
        }
    }

    private static void TryRecordNamespace(string namespaceUri, PrefixCollectionState state)
    {
        if (namespaceUri.Length == 0)
        {
            return;
        }

        var prefix = state.Scope.PrefixOf(namespaceUri) ?? string.Empty;
        if (state.AncestorMap.TryGetValue(prefix, out var uri)
            && string.Equals(uri, namespaceUri, StringComparison.Ordinal))
        {
            state.Referenced.TryAdd(prefix, uri);
        }
    }

    private static void ScanQNamePrefixes(string value, PrefixCollectionState state)
    {
        var span = value.AsSpan();
        var index = span.IndexOf(':');
        while (index >= 0)
        {
            var start = index;
            while (start > 0 && IsNcNameChar(span[start - 1]))
            {
                start--;
            }

            if (start < index)
            {
                var candidate = span[start..index].ToString();
                if (state.AncestorMap.TryGetValue(candidate, out var uri))
                {
                    state.Referenced.TryAdd(candidate, uri);
                }
            }

            var nextOffset = index + 1;
            var nextRel = nextOffset < span.Length ? span[nextOffset..].IndexOf(':') : -1;
            index = nextRel >= 0 ? nextOffset + nextRel : -1;
        }
    }

    private readonly record struct PrefixCollectionState(
        Dictionary<string, string> AncestorMap,
        Dictionary<string, string> Referenced,
        XmlPrefixScope Scope);

    private static bool IsNcNameChar(char ch)
        => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.';

    private sealed class BoundedStringWriter(int maxCharacters) : StringWriter(CultureInfo.InvariantCulture)
    {
        private readonly int _maxCharacters = maxCharacters;
        private int _written;

        public override void Write(char value)
        {
            Reserve(1);
            base.Write(value);
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            Reserve(value.Length);
            base.Write(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            Reserve(count);
            base.Write(buffer, index, count);
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            Reserve(buffer.Length);
            base.Write(buffer);
        }

        private void Reserve(int count)
        {
            if (count > _maxCharacters - _written)
            {
                throw new InvalidOperationException(
                    $"Serialized XML exceeds the maximum allowed length of {_maxCharacters} characters.");
            }

            _written += count;
        }
    }
}
