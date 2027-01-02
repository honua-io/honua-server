// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using System.Xml.Linq;

namespace Honua.Core.Features.Infrastructure.Xml;

// Every document Honua did not write is loaded here. Names in it are released with the document;
// read their namespaces and prefixes through XmlDocumentNames.
public static class XmlDocumentLoader
{
    public static XDocument Load(XmlReader reader, LoadOptions loadOptions = LoadOptions.None)
    {
        using var scopedReader = new DocumentScopedNameReader(reader);
        var document = XDocument.Load(scopedReader, loadOptions);
        XmlDocumentNames.AttachWrittenPrefixes(document, scopedReader.ElementPrefixes, scopedReader.AttributePrefixes);
        return document;
    }

    public static async Task<XDocument> LoadAsync(XmlReader reader, CancellationToken cancellationToken)
    {
        using var scopedReader = new DocumentScopedNameReader(reader);
        var document = await XDocument.LoadAsync(scopedReader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        XmlDocumentNames.AttachWrittenPrefixes(document, scopedReader.ElementPrefixes, scopedReader.AttributePrefixes);
        return document;
    }
}
