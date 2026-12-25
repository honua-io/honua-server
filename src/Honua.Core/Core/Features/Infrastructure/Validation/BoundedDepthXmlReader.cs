// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;

namespace Honua.Core.Features.Infrastructure.Validation;

public readonly record struct XmlReaderLimits(
    int MaxDepth,
    int MaxElementCount,
    int MaxNamespaceDeclarations)
{
    public static XmlReaderLimits Default { get; } = new(
        RemoteXmlDocumentParser.DefaultMaxElementDepth,
        BoundedDepthXmlReader.DefaultMaxElementCount,
        BoundedDepthXmlReader.DefaultMaxNamespaceDeclarations);
}

// The document is well formed so far but holds more content than the reader accepts.
public sealed class XmlContentLimitException(string message) : XmlException(message);

public sealed class BoundedDepthXmlReader : ForwardingXmlReader
{
    public const int DefaultMaxElementCount = 10_000;

    public const int DefaultMaxNamespaceDeclarations = 256;

    private const int MaxAttributesPerElement = 1_024;

    private const int MaxNameLength = 1_024;

    private const int MaxNamespaceLength = 1_024;

    private const string XmlnsNamespaceUri = "http://www.w3.org/2000/xmlns/";

    private readonly int _maxDepth;
    private readonly int _maxElementCount;
    private readonly int _maxNamespaceDeclarations;
    private int _elementCount;
    private int _namespaceDeclarationCount;

    public BoundedDepthXmlReader(XmlReader inner, int maxDepth)
        : this(inner, new XmlReaderLimits(maxDepth, DefaultMaxElementCount, DefaultMaxNamespaceDeclarations))
    {
    }

    public BoundedDepthXmlReader(XmlReader inner, XmlReaderLimits limits)
        : base(inner)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxElementCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxNamespaceDeclarations, 1);
        _maxDepth = limits.MaxDepth;
        _maxElementCount = limits.MaxElementCount;
        _maxNamespaceDeclarations = limits.MaxNamespaceDeclarations;
    }

    public override bool Read()
    {
        if (!Inner.Read())
        {
            return false;
        }

        EnsureWithinLimits();
        return true;
    }

    public override async Task<bool> ReadAsync()
    {
        if (!await Inner.ReadAsync().ConfigureAwait(false))
        {
            return false;
        }

        EnsureWithinLimits();
        return true;
    }

    private void EnsureWithinLimits()
    {
        if (Inner.Depth >= _maxDepth)
        {
            throw new XmlException($"XML element nesting depth exceeds the maximum allowed depth of {_maxDepth}.");
        }

        if (Inner.NodeType != XmlNodeType.Element)
        {
            return;
        }

        if (++_elementCount > _maxElementCount)
        {
            throw new XmlContentLimitException($"XML element count exceeds the maximum allowed count of {_maxElementCount}.");
        }

        EnsureNameWithinLimit();
        EnsureAttributesWithinLimits();
    }

    private void EnsureNameWithinLimit()
    {
        if (Inner.LocalName.Length > MaxNameLength)
        {
            throw new XmlContentLimitException($"An XML name exceeds the maximum allowed length of {MaxNameLength} characters.");
        }
    }

    private void EnsureAttributesWithinLimits()
    {
        if (!Inner.HasAttributes)
        {
            return;
        }

        if (Inner.AttributeCount > MaxAttributesPerElement)
        {
            throw new XmlContentLimitException(
                $"XML attribute count exceeds the maximum allowed count of {MaxAttributesPerElement} for one element.");
        }

        try
        {
            for (var i = 0; i < Inner.AttributeCount; i++)
            {
                Inner.MoveToAttribute(i);
                EnsureNameWithinLimit();
                if (IsNamespaceDeclarationAttribute())
                {
                    EnsureNamespaceDeclarationWithinLimits();
                }
            }
        }
        finally
        {
            Inner.MoveToElement();
        }
    }

    private void EnsureNamespaceDeclarationWithinLimits()
    {
        if (++_namespaceDeclarationCount > _maxNamespaceDeclarations)
        {
            throw new XmlContentLimitException(
                $"XML namespace declaration count exceeds the maximum allowed count of {_maxNamespaceDeclarations}.");
        }

        if (Inner.Value.Length > MaxNamespaceLength)
        {
            throw new XmlContentLimitException(
                $"An XML namespace exceeds the maximum allowed length of {MaxNamespaceLength} characters.");
        }
    }

    private bool IsNamespaceDeclarationAttribute()
        => string.Equals(Inner.NamespaceURI, XmlnsNamespaceUri, StringComparison.Ordinal)
           || string.Equals(Inner.Prefix, "xmlns", StringComparison.Ordinal)
           || (Inner.Prefix.Length == 0 && string.Equals(Inner.LocalName, "xmlns", StringComparison.Ordinal));
}
