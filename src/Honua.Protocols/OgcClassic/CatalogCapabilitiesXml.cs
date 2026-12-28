// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.Ogc.Classic;

internal static class CatalogCapabilitiesXml
{
    private static readonly XNamespace Xlink = "http://www.w3.org/1999/xlink";

    public static XElement Provider(MetadataV2ObjectMetadata metadata, XNamespace ows)
    {
        var contact = metadata.ContactPoint;
        return new XElement(ows + "ServiceProvider",
            new XElement(ows + "ProviderName", SanitizeXmlText(metadata.Publisher ?? string.Empty)),
            string.IsNullOrWhiteSpace(contact?.Url) ? null : new XElement(ows + "ProviderSite", new XAttribute(Xlink + "href", SanitizeXmlText(contact.Url))),
            new XElement(ows + "ServiceContact",
                string.IsNullOrWhiteSpace(contact?.Name) ? null : new XElement(ows + "IndividualName", SanitizeXmlText(contact.Name)),
                contact is null ? null : new XElement(ows + "ContactInfo",
                    string.IsNullOrWhiteSpace(contact.Phone) ? null : new XElement(ows + "Phone",
                        new XElement(ows + "Voice", SanitizeXmlText(contact.Phone))),
                    string.IsNullOrWhiteSpace(contact.Email) ? null : new XElement(ows + "Address",
                        new XElement(ows + "ElectronicMailAddress", SanitizeXmlText(contact.Email))),
                    string.IsNullOrWhiteSpace(contact.Url) ? null : new XElement(ows + "OnlineResource", new XAttribute(Xlink + "href", SanitizeXmlText(contact.Url))))));
    }

    public static XElement? WmsContact(MetadataV2ObjectMetadata metadata)
    {
        var contact = metadata.ContactPoint;
        if (contact is null && metadata.Publisher is null)
            return null;
        return new XElement("ContactInformation",
            new XElement("ContactPersonPrimary",
                new XElement("ContactPerson", SanitizeXmlText(contact?.Name ?? string.Empty)),
                new XElement("ContactOrganization", SanitizeXmlText(metadata.Publisher ?? string.Empty))),
            string.IsNullOrWhiteSpace(contact?.Phone) ? null : new XElement("ContactVoiceTelephone", SanitizeXmlText(contact.Phone)),
            string.IsNullOrWhiteSpace(contact?.Email) ? null : new XElement("ContactElectronicMailAddress", SanitizeXmlText(contact.Email)));
    }

    public static IEnumerable<XElement> Keywords(MetadataV2ObjectMetadata metadata, XNamespace ows) =>
        Keywords(metadata.Keywords, ows);

    public static IEnumerable<XElement> Keywords(IReadOnlyList<string> keywords, XNamespace ows) =>
        keywords.Count == 0 ? [] : [new XElement(ows + "Keywords", keywords.Select(keyword => new XElement(ows + "Keyword", SanitizeXmlText(keyword))))];

    // Strip characters that XML 1.0 forbids before building XElement values so admin metadata
    // cannot throw ArgumentException during capabilities serialization.
    private static string SanitizeXmlText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var invalidCount = 0;
        foreach (var ch in value)
        {
            if (IsInvalidXml10Char(ch))
            {
                invalidCount++;
            }
        }

        if (invalidCount == 0)
        {
            return value;
        }

        var result = new char[value.Length - invalidCount];
        var index = 0;
        foreach (var ch in value)
        {
            if (!IsInvalidXml10Char(ch))
            {
                result[index++] = ch;
            }
        }

        return new string(result);
    }

    private static bool IsInvalidXml10Char(char ch)
        => ch < 0x20 && ch is not ('\t' or '\n' or '\r');

    // For writers that append serialized fragments to a hand-written document that binds the "ows" prefix.
    public static IEnumerable<XElement> PrefixedKeywords(IReadOnlyList<string> keywords, XNamespace ows) =>
        Keywords(keywords, ows).Select(element =>
        {
            element.SetAttributeValue(XNamespace.Xmlns + "ows", ows.NamespaceName);
            return element;
        });
}
