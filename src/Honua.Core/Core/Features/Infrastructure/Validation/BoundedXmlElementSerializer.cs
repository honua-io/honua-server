// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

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
            foreach (var node in container.Nodes())
            {
                WriteNode(writer, node);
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
            WriteElement(writer, element, ancestorNamespaces);
        }

        return buffer.ToString();
    }

    private static void WriteNode(XmlWriter writer, XNode node)
    {
        switch (node)
        {
            case XElement childElement:
                WriteElement(writer, childElement, extraNamespaces: null);
                break;
            case XCData cdata:
                writer.WriteCData(cdata.Value);
                break;
            case XText text:
                writer.WriteString(text.Value);
                break;
        }
    }

    private static void WriteElement(
        XmlWriter writer,
        XElement element,
        Dictionary<string, string>? extraNamespaces)
    {
        var ns = element.Name.NamespaceName;
        var prefix = string.IsNullOrEmpty(ns)
            ? string.Empty
            : element.GetPrefixOfNamespace(element.Name.Namespace) ?? string.Empty;

        writer.WriteStartElement(prefix, element.Name.LocalName, ns);
        WriteNamespaceAttributes(writer, element, new ElementWriteContext(prefix, ns, extraNamespaces));
        WriteValueAttributes(writer, element);

        foreach (var child in element.Nodes())
        {
            WriteNode(writer, child);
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
            if (!attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            var declaredPrefix = attribute.Name.NamespaceName.Length == 0 ? string.Empty : attribute.Name.LocalName;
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

    private static void WriteValueAttributes(XmlWriter writer, XElement element)
    {
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            var attrNs = attribute.Name.NamespaceName;
            if (string.IsNullOrEmpty(attrNs))
            {
                writer.WriteAttributeString(attribute.Name.LocalName, attribute.Value);
                continue;
            }

            var attrPrefix = element.GetPrefixOfNamespace(attribute.Name.Namespace);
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
        CollectReferencedPrefixes(element, new PrefixCollectionState(ancestorMap, referenced));
        return referenced.Count == 0 ? null : referenced;
    }

    private static Dictionary<string, string>? CollectAncestorNamespaceMap(XElement element)
    {
        Dictionary<string, string>? map = null;
        for (var ancestor = element.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            foreach (var attribute in ancestor.Attributes())
            {
                if (!attribute.IsNamespaceDeclaration)
                {
                    continue;
                }

                var prefix = attribute.Name.NamespaceName.Length == 0 ? string.Empty : attribute.Name.LocalName;
                map ??= new Dictionary<string, string>(StringComparer.Ordinal);
                map.TryAdd(prefix, attribute.Value);
            }
        }

        return map;
    }

    private static void CollectReferencedPrefixes(
        XElement root,
        PrefixCollectionState state)
    {
        foreach (var current in root.DescendantsAndSelf())
        {
            TryRecordNamespace(current, current.Name.Namespace, state);
            foreach (var attribute in current.Attributes())
            {
                if (!attribute.IsNamespaceDeclaration)
                {
                    TryRecordNamespace(current, attribute.Name.Namespace, state);
                    ScanQNamePrefixes(attribute.Value, state);
                }
            }

            foreach (var textNode in current.Nodes().OfType<XText>())
            {
                ScanQNamePrefixes(textNode.Value, state);
            }
        }
    }

    private static void TryRecordNamespace(
        XElement element,
        XNamespace ns,
        PrefixCollectionState state)
    {
        if (string.IsNullOrEmpty(ns.NamespaceName))
        {
            return;
        }

        var prefix = element.GetPrefixOfNamespace(ns) ?? string.Empty;
        if (state.AncestorMap.TryGetValue(prefix, out var uri)
            && string.Equals(uri, ns.NamespaceName, StringComparison.Ordinal))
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
        Dictionary<string, string> Referenced);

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
