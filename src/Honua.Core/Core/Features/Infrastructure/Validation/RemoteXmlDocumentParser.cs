// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;

namespace Honua.Core.Features.Infrastructure.Validation;

public sealed record XmlDocumentLimits(long MaxCharactersInDocument, XmlReaderLimits Reader);

// XML from servers or documents Honua does not control. A DOCTYPE is skipped rather than
// refused (WMS 1.1.1 capabilities carry one); nothing it declares is expanded or resolved.
// Documents Honua parses for authentication (SAML) use SecureXmlDocumentParser in Honua.Hosting,
// which refuses a DOCTYPE outright.
public static partial class RemoteXmlDocumentParser
{
    public const int DefaultMaxElementDepth = 128;

    public const long DefaultMaxCharactersInDocument = 10_000_000;

    public static XDocument Parse(string xml, LoadOptions loadOptions = LoadOptions.None)
    {
        ArgumentNullException.ThrowIfNull(xml);

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = DefaultMaxCharactersInDocument,
            // Same whitespace handling as XDocument.Parse for the given options.
            IgnoreWhitespace = (loadOptions & LoadOptions.PreserveWhitespace) == 0,
        };

        using var stringReader = new StringReader(xml);
        // codeql[cs/xml/missing-validation]: DTDs are ignored, so no entity is declared or expanded,
        // XmlResolver is null, and element depth, count, namespace declarations, and document size are bounded.
        using var innerReader = XmlReader.Create(stringReader, settings);
        using var boundedReader = new BoundedDepthXmlReader(innerReader, DefaultMaxElementDepth);
        return XmlDocumentLoader.Load(boundedReader, loadOptions);
    }

    public static XDocument ParseProhibitingDtd(string xml, LoadOptions loadOptions = LoadOptions.None)
        => ParseProhibitingDtd(xml, loadOptions, DefaultMaxCharactersInDocument);

    public static XDocument ParseProhibitingDtd(
        string xml,
        LoadOptions loadOptions,
        long maxCharactersInDocument)
        => ParseProhibitingDtd(xml, loadOptions, new XmlDocumentLimits(maxCharactersInDocument, XmlReaderLimits.Default));

    public static XDocument ParseProhibitingDtd(
        string xml,
        LoadOptions loadOptions,
        XmlDocumentLimits limits)
    {
        ArgumentNullException.ThrowIfNull(xml);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxCharactersInDocument, 1);

        var settings = CreateProhibitingDtdSettings(limits.MaxCharactersInDocument);

        using var stringReader = new StringReader(xml);
        // codeql[cs/xml/missing-validation]: DtdProcessing is Prohibit, XmlResolver is null,
        // MaxCharactersFromEntities is 0, and element depth, count, namespace declarations, and document size are bounded.
        // codeql[cs/xml/insecure-dtd-handling]: DTD processing is prohibited.
        using var innerReader = XmlReader.Create(stringReader, settings);
        using var boundedReader = new BoundedDepthXmlReader(innerReader, limits.Reader);
        return XmlDocumentLoader.Load(boundedReader, loadOptions);
    }

    public static string? TryReadRootElementName(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);

        using var stringReader = new StringReader(xml);
        // codeql[cs/xml/missing-validation]: only the root element is read, with DtdProcessing prohibited and XmlResolver null.
        // codeql[cs/xml/insecure-dtd-handling]: DTD processing is prohibited.
        using var reader = XmlReader.Create(stringReader, CreateProhibitingDtdSettings(Math.Max(1, xml.Length)));
        try
        {
            return reader.MoveToContent() == XmlNodeType.Element ? reader.LocalName : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    public static bool ExceedsElementDepthLimit(string xml, int maxDepth)
        => ExceedsElementDepthLimit(xml, maxDepth, DefaultMaxCharactersInDocument);

    internal static bool ExceedsElementDepthLimit(string xml, int maxDepth, long maxCharactersInDocument)
    {
        ArgumentNullException.ThrowIfNull(xml);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCharactersInDocument, 1);

        if (xml.Length > maxCharactersInDocument)
        {
            return true;
        }

        try
        {
            return ContainsElementAtOrAboveDepth(xml, CreateIgnoringDtdSettings(maxCharactersInDocument), maxDepth);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static XmlReaderSettings CreateIgnoringDtdSettings(long maxCharactersInDocument)
        => new()
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = maxCharactersInDocument,
        };

    private static XmlReaderSettings CreateProhibitingDtdSettings(long maxCharactersInDocument)
        => new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = maxCharactersInDocument,
        };

    private static bool ContainsElementAtOrAboveDepth(string xml, XmlReaderSettings settings, int maxDepth)
    {
        using var probeStringReader = new StringReader(xml);
        // codeql[cs/xml/missing-validation]: caller supplies hardened XmlReaderSettings with DtdProcessing restricted and XmlResolver null.
        // codeql[cs/xml/insecure-dtd-handling]: caller supplies hardened XmlReaderSettings with DtdProcessing restricted.
        using var probeReader = XmlReader.Create(probeStringReader, settings);
        while (probeReader.Read())
        {
            if (probeReader.Depth >= maxDepth)
            {
                return true;
            }
        }

        return false;
    }
}
