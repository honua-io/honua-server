// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Honua.Core.Features.Infrastructure.Xml;

// The text XNode.ToString produces, with the names the document wrote.
public static class XmlDocumentSerializer
{
    private static readonly XmlWriterSettings _unformatted = new() { OmitXmlDeclaration = true };
    private static readonly XmlWriterSettings _indented = new() { OmitXmlDeclaration = true, Indent = true };

    public static string Serialize(XContainer container) => Serialize(container, _unformatted);

    public static string SerializeIndented(XContainer container) => Serialize(container, _indented);

    public static void Write(XmlWriter writer, XContainer container)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(container);
        if (container is XElement element)
        {
            var enclosing = element.Parent is { } parent ? XmlPrefixScope.Of(parent) : XmlPrefixScope.Outermost;
            WriteElement(writer, element, enclosing);
            return;
        }

        writer.WriteStartDocument();
        WriteNodes(writer, container, XmlPrefixScope.Outermost);
        writer.WriteEndDocument();
    }

    private static string Serialize(XContainer container, XmlWriterSettings settings)
    {
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, settings))
        {
            Write(writer, container);
        }

        return text.ToString();
    }

    private static void WriteNodes(XmlWriter writer, XContainer container, XmlPrefixScope scope)
    {
        foreach (var node in container.Nodes())
        {
            if (node is XElement child)
            {
                WriteElement(writer, child, scope);
            }
            else
            {
                node.WriteTo(writer);
            }
        }
    }

    private static void WriteElement(XmlWriter writer, XElement element, XmlPrefixScope enclosing)
    {
        var scope = enclosing.Enter(element);
        var namespaceUri = element.Name.NamespaceUri();
        writer.WriteStartElement(FindElementPrefix(scope, namespaceUri), element.Name.LocalName, namespaceUri);
        foreach (var attribute in element.Attributes())
        {
            WriteAttribute(writer, attribute, scope);
        }

        WriteNodes(writer, element, scope);
        if (element.IsEmpty)
        {
            writer.WriteEndElement();
        }
        else
        {
            writer.WriteFullEndElement();
        }
    }

    private static string? FindElementPrefix(XmlPrefixScope scope, string namespaceUri)
        => string.Equals(scope.DefaultNamespaceUri, namespaceUri, StringComparison.Ordinal)
            ? string.Empty
            : scope.PrefixOf(namespaceUri);

    private static void WriteAttribute(XmlWriter writer, XAttribute attribute, XmlPrefixScope scope)
    {
        var localName = attribute.Name.LocalName;
        if (attribute.DeclaresNamespace())
        {
            var prefix = attribute.DeclaredPrefix().Length == 0 ? null : XmlDocumentNames.NamespaceDeclarationName;
            writer.WriteAttributeString(prefix, localName, XNamespace.Xmlns.NamespaceName, attribute.Value);
            return;
        }

        var namespaceUri = attribute.Name.NamespaceUri();
        var attributePrefix = namespaceUri.Length == 0 ? null : scope.PrefixOf(namespaceUri);
        writer.WriteAttributeString(attributePrefix, localName, namespaceUri, attribute.Value);
    }
}
