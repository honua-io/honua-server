// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.Core.Features.Infrastructure.Xml;

// Reports each name in the namespace XmlDocumentNames stores it in, for LINQ to XML to load,
// while capturing each element and attribute's original XML prefix from the reader.
internal sealed class DocumentScopedNameReader : ForwardingXmlReader
{
    // LINQ to XML ignores the namespace of an attribute that has no prefix.
    private const string PrefixOfUnprefixedAttribute = "document";
    private const string XmlnsNamespaceUri = "http://www.w3.org/2000/xmlns/";

    private readonly string _scope = XmlDocumentNames.CreateScope();
    private readonly Dictionary<string, string> _scopedNamespaces = new(StringComparer.Ordinal);
    private readonly List<string> _elementPrefixes = [];
    private readonly List<string> _attributePrefixes = [];

    public DocumentScopedNameReader(XmlReader inner)
        : base(inner)
    {
        if (inner.NodeType == XmlNodeType.Element)
        {
            CaptureCurrentElementPrefixes();
        }
    }

    internal IReadOnlyList<string> ElementPrefixes => _elementPrefixes;

    internal IReadOnlyList<string> AttributePrefixes => _attributePrefixes;

    public override string NamespaceURI
        => IsNameScoped() ? GetScopedNamespace(Inner.NamespaceURI) : Inner.NamespaceURI;

    public override string Prefix
        => Inner.Prefix.Length == 0 && Inner.NodeType == XmlNodeType.Attribute && IsNameScoped()
            ? PrefixOfUnprefixedAttribute
            : Inner.Prefix;

    public override bool Read()
    {
        if (!Inner.Read())
        {
            return false;
        }

        if (Inner.NodeType == XmlNodeType.Element)
        {
            CaptureCurrentElementPrefixes();
        }

        return true;
    }

    public override async Task<bool> ReadAsync()
    {
        if (!await Inner.ReadAsync().ConfigureAwait(false))
        {
            return false;
        }

        if (Inner.NodeType == XmlNodeType.Element)
        {
            CaptureCurrentElementPrefixes();
        }

        return true;
    }

    private void CaptureCurrentElementPrefixes()
    {
        _elementPrefixes.Add(Inner.Prefix);
        if (!Inner.HasAttributes)
        {
            return;
        }

        try
        {
            CaptureElementAttributePrefixes();
        }
        finally
        {
            Inner.MoveToElement();
        }
    }

    private void CaptureElementAttributePrefixes()
    {
        for (var i = 0; i < Inner.AttributeCount; i++)
        {
            Inner.MoveToAttribute(i);
            if (!IsNamespaceDeclarationAttribute())
            {
                _attributePrefixes.Add(Inner.Prefix);
            }
        }
    }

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

    private bool IsNamespaceDeclarationAttribute()
        => string.Equals(Inner.NamespaceURI, XmlnsNamespaceUri, StringComparison.Ordinal)
           || string.Equals(Inner.Prefix, XmlDocumentNames.NamespaceDeclarationName, StringComparison.Ordinal)
           || IsDefaultNamespaceDeclaration();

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
