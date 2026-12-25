// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Honua.Core.Features.Infrastructure.Xml;

// LINQ to XML keeps a name for as long as its namespace object lives, and all documents share that object.
// A name outside XmlNameVocabulary is therefore stored in a namespace that belongs to one document:
// a scope followed by the namespace the document wrote. These members return what the document wrote.
public static class XmlDocumentNames
{
    internal const string NamespaceDeclarationName = "xmlns";
    internal const string XmlPrefix = "xml";

    private const string ScopePrefix = "urn:honua:xml-document:";
    private const char ScopeTerminator = ':';

    private static readonly ConditionalWeakTable<XNamespace, string> _writtenNamespaceUris = [];

    private static long _scopeCount;

    public static string NamespaceUri(this XName name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ScopeLength(name.NamespaceName) == 0
            ? name.NamespaceName
            : _writtenNamespaceUris.GetValue(name.Namespace, static stored => WrittenNamespaceUri(stored.NamespaceName).ToString());
    }

    public static string ExpandedName(this XName name)
        => name.NamespaceUri() is { Length: > 0 } namespaceUri ? $"{{{namespaceUri}}}{name.LocalName}" : name.LocalName;

    // A renamed document name stays with its document.
    public static XName RenamedTo(this XName name, string localName, string namespaceUri)
    {
        ArgumentNullException.ThrowIfNull(name);
        var stored = name.NamespaceName;
        return RequiresScope(localName, namespaceUri)
            ? XName.Get(localName, stored[..ScopeLength(stored)] + namespaceUri)
            : XName.Get(localName, namespaceUri);
    }

    public static bool DeclaresNamespace(this XAttribute attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        return attribute.IsNamespaceDeclaration
            || WrittenNamespaceUri(attribute.Name.NamespaceName).SequenceEqual(XNamespace.Xmlns.NamespaceName);
    }

    // Empty for a declaration of the default namespace.
    public static string DeclaredPrefix(this XAttribute declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        return declaration.Name.NamespaceName.Length == 0 ? string.Empty : declaration.Name.LocalName;
    }

    public static string DefaultNamespaceUri(this XElement element)
        => FindDeclaredNamespaceUri(element, string.Empty) ?? string.Empty;

    public static string? NamespaceUriOfPrefix(this XElement element, string prefix)
        => ResolvePrefix(prefix, declared => FindDeclaredNamespaceUri(element, declared));

    // To resolve more than one name of a document, keep an XmlPrefixScope.
    public static string? PrefixOfNamespaceUri(this XElement element, string namespaceUri)
        => XmlPrefixScope.Of(element).PrefixOf(namespaceUri);

    internal static string? ResolvePrefix(string prefix, Func<string, string?> findDeclaredNamespaceUri)
        => prefix switch
        {
            NamespaceDeclarationName => XNamespace.Xmlns.NamespaceName,
            "" => null,
            _ => findDeclaredNamespaceUri(prefix) ?? (prefix == XmlPrefix ? XNamespace.Xml.NamespaceName : null),
        };

    internal static string CreateScope()
        => string.Create(
            CultureInfo.InvariantCulture, $"{ScopePrefix}{Interlocked.Increment(ref _scopeCount)}{ScopeTerminator}");

    internal static bool RequiresScope(string localName, string namespaceUri)
        => !XmlNameVocabulary.Contains(localName) || namespaceUri.StartsWith(ScopePrefix, StringComparison.Ordinal);

    private static string? FindDeclaredNamespaceUri(XElement element, string prefix)
        => element.AncestorsAndSelf()
            .SelectMany(static scope => scope.Attributes())
            .FirstOrDefault(attribute => attribute.DeclaresNamespace()
                && string.Equals(attribute.DeclaredPrefix(), prefix, StringComparison.Ordinal))
            ?.Value;

    private static ReadOnlySpan<char> WrittenNamespaceUri(string storedNamespace)
        => storedNamespace.AsSpan(ScopeLength(storedNamespace));

    private static int ScopeLength(string storedNamespace)
        => storedNamespace.StartsWith(ScopePrefix, StringComparison.Ordinal)
            ? storedNamespace.IndexOf(ScopeTerminator, ScopePrefix.Length) + 1
            : 0;
}
