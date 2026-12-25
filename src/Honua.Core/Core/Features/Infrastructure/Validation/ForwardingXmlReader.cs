// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;

namespace Honua.Core.Features.Infrastructure.Validation;

public abstract class ForwardingXmlReader : XmlReader
{
    protected ForwardingXmlReader(XmlReader inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Inner = inner;
    }

    protected XmlReader Inner { get; }

    public override XmlNodeType NodeType => Inner.NodeType;

    public override string LocalName => Inner.LocalName;

    public override string NamespaceURI => Inner.NamespaceURI;

    public override string Prefix => Inner.Prefix;

    public override string Value => Inner.Value;

    public override int Depth => Inner.Depth;

    public override string BaseURI => Inner.BaseURI;

    public override bool IsEmptyElement => Inner.IsEmptyElement;

    public override int AttributeCount => Inner.AttributeCount;

    public override bool EOF => Inner.EOF;

    public override ReadState ReadState => Inner.ReadState;

    public override XmlNameTable NameTable => Inner.NameTable;

    public override XmlReaderSettings? Settings => Inner.Settings;

    public override string Name => Inner.Name;

    public override bool HasValue => Inner.HasValue;

    public override bool IsDefault => Inner.IsDefault;

    public override char QuoteChar => Inner.QuoteChar;

    public override XmlSpace XmlSpace => Inner.XmlSpace;

    public override string XmlLang => Inner.XmlLang;

    public override bool CanResolveEntity => Inner.CanResolveEntity;

    public override string? GetAttribute(string name) => Inner.GetAttribute(name);

    public override string? GetAttribute(string name, string? namespaceURI) => Inner.GetAttribute(name, namespaceURI);

    public override string GetAttribute(int i) => Inner.GetAttribute(i);

    public override bool MoveToAttribute(string name) => Inner.MoveToAttribute(name);

    public override bool MoveToAttribute(string name, string? ns) => Inner.MoveToAttribute(name, ns);

    public override bool MoveToFirstAttribute() => Inner.MoveToFirstAttribute();

    public override bool MoveToNextAttribute() => Inner.MoveToNextAttribute();

    public override bool MoveToElement() => Inner.MoveToElement();

    public override bool ReadAttributeValue() => Inner.ReadAttributeValue();

    public override string? LookupNamespace(string prefix) => Inner.LookupNamespace(prefix);

    public override void ResolveEntity() => Inner.ResolveEntity();

    public override bool Read() => Inner.Read();

    public override Task<bool> ReadAsync() => Inner.ReadAsync();

    public override Task<string> GetValueAsync() => Inner.GetValueAsync();

    public override void Close()
    {
        Inner.Close();
        Inner.Dispose();
    }
}
