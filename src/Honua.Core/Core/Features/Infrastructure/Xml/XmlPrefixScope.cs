// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;

namespace Honua.Core.Features.Infrastructure.Xml;

// The namespace declarations in effect on one element. A walk through a document enters each child from the
// scope of its parent, so every declaration is read once however many names use it.
public sealed class XmlPrefixScope
{
    internal static readonly XmlPrefixScope Outermost = new([]);

    // Nearest first, without the declarations a nearer one replaces.
    private readonly List<Declaration> _declarations = [];
    private readonly Dictionary<string, string> _namespaceUris = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _prefixes = new(StringComparer.Ordinal);

    private XmlPrefixScope(IEnumerable<Declaration> declarationsNearestFirst)
    {
        foreach (var declaration in declarationsNearestFirst)
        {
            if (!_namespaceUris.TryAdd(declaration.Prefix, declaration.NamespaceUri))
            {
                continue;
            }

            _declarations.Add(declaration);
            if (declaration.Prefix.Length > 0)
            {
                _prefixes.TryAdd(declaration.NamespaceUri, declaration.Prefix);
            }
        }
    }

    public string DefaultNamespaceUri => _namespaceUris.GetValueOrDefault(string.Empty, string.Empty);

    public static XmlPrefixScope Of(XElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var declarations = element.AncestorsAndSelf().SelectMany(ReadDeclarations).ToArray();
        return declarations.Length == 0 ? Outermost : new XmlPrefixScope(declarations);
    }

    public XmlPrefixScope Enter(XElement child)
    {
        ArgumentNullException.ThrowIfNull(child);
        var declarations = ReadDeclarations(child).ToArray();
        return declarations.Length == 0 ? this : new XmlPrefixScope(declarations.Concat(_declarations));
    }

    public string? NamespaceUriOf(string prefix)
        => XmlDocumentNames.ResolvePrefix(prefix, _namespaceUris.GetValueOrDefault);

    // Null when only the default namespace, or no declaration, names it.
    public string? PrefixOf(string namespaceUri)
        => _prefixes.GetValueOrDefault(namespaceUri)
           ?? (string.Equals(namespaceUri, XNamespace.Xml.NamespaceName, StringComparison.Ordinal)
               ? XmlDocumentNames.XmlPrefix
               : null);

    private static IEnumerable<Declaration> ReadDeclarations(XElement element)
        => element.Attributes()
            .Where(static attribute => attribute.DeclaresNamespace())
            .Select(static attribute => new Declaration(attribute.DeclaredPrefix(), attribute.Value));

    private readonly record struct Declaration(string Prefix, string NamespaceUri);
}
