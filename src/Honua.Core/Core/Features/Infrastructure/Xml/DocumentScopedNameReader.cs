// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.Core.Features.Infrastructure.Xml;

// Reports each name in the namespace XmlDocumentNames stores it in, for LINQ to XML to load.
internal sealed class DocumentScopedNameReader(XmlReader inner) : ForwardingXmlReader(inner)
{
    // LINQ to XML ignores the namespace of an attribute that has no prefix.
    private const string PrefixOfUnprefixedAttribute = "document";

    private readonly string _scope = XmlDocumentNames.CreateScope();
    private readonly Dictionary<string, string> _scopedNamespaces = new(StringComparer.Ordinal);

    public override string NamespaceURI
        => IsNameScoped() ? GetScopedNamespace(Inner.NamespaceURI) : Inner.NamespaceURI;

    public override string Prefix
        => Inner.Prefix.Length == 0 && Inner.NodeType == XmlNodeType.Attribute && IsNameScoped()
            ? PrefixOfUnprefixedAttribute
            : Inner.Prefix;

    private bool IsNameScoped()
        => Inner.NodeType switch
        {
            XmlNodeType.Element or XmlNodeType.EndElement
                => XmlDocumentNames.RequiresScope(Inner.LocalName, Inner.NamespaceURI),
            XmlNodeType.Attribute
                => !IsDefaultNamespaceDeclaration()
                   && XmlDocumentNames.RequiresScope(Inner.LocalName, Inner.NamespaceURI),
            _ => false,
        };

    private bool IsDefaultNamespaceDeclaration()
        => Inner.Prefix.Length == 0 && Inner.LocalName == XmlDocumentNames.NamespaceDeclarationName;

    private string GetScopedNamespace(string namespaceUri)
    {
        if (!_scopedNamespaces.TryGetValue(namespaceUri, out var scoped))
        {
            scoped = _scope + namespaceUri;
            _scopedNamespaces.Add(namespaceUri, scoped);
        }

        return scoped;
    }
}
