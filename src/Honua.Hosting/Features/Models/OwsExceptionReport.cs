// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Shared.Services;

namespace Honua.Infrastructure.Models;

internal enum OwsLocatorMode
{
    OmitWhenWhitespace,
    OmitWhenNull,
    AlwaysEmit
}

internal sealed record OwsExceptionEnvelope(
    string Namespace,
    string Version)
{
    internal static readonly OwsExceptionEnvelope Ows10ForWfs11 =
        new("http://www.opengis.net/ows", "1.1.0");

    internal static readonly OwsExceptionEnvelope Ows10WithSchema =
        new("http://www.opengis.net/ows", "1.0.0")
        {
            SchemaLocation = "http://www.opengis.net/ows http://schemas.opengis.net/ows/1.0.0/owsExceptionReport.xsd"
        };

    internal static readonly OwsExceptionEnvelope Ows11 =
        new("http://www.opengis.net/ows/1.1", "1.0.0")
        {
            LocatorMode = OwsLocatorMode.AlwaysEmit
        };

    internal static readonly OwsExceptionEnvelope Ows11WithSchema =
        new("http://www.opengis.net/ows/1.1", "1.0.0")
        {
            SchemaLocation = "http://www.opengis.net/ows/1.1 http://schemas.opengis.net/ows/1.1.0/owsExceptionReport.xsd"
        };

    internal static readonly OwsExceptionEnvelope Ows11ForWfs20 =
        new("http://www.opengis.net/ows/1.1", "2.0.0")
        {
            Language = "en"
        };

    internal static readonly OwsExceptionEnvelope Ows20 =
        new("http://www.opengis.net/ows/2.0", "2.0.0")
        {
            LocatorMode = OwsLocatorMode.OmitWhenNull
        };

    internal static readonly OwsExceptionEnvelope Ows20WithSchema =
        new("http://www.opengis.net/ows/2.0", "2.0.0")
        {
            SchemaLocation = "http://www.opengis.net/ows/2.0 http://schemas.opengis.net/ows/2.0/owsExceptionReport.xsd"
        };

    public string? SchemaLocation { get; init; }

    public string? Language { get; init; }

    public OwsLocatorMode LocatorMode { get; init; } = OwsLocatorMode.OmitWhenWhitespace;
}

internal sealed record OwsExceptionPayload(
    string ExceptionCode,
    string Detail)
{
    public string? Locator { get; init; }

    public IReadOnlyList<string>? AdditionalTexts { get; init; }
}

internal static class OwsExceptionReport
{
    internal const string XmlContentType = "application/xml";

    internal static string Build(OwsExceptionEnvelope envelope, OwsExceptionPayload payload)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(payload);

        var xml = new StringBuilder(512);
        xml.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        AppendReportOpenTag(xml, envelope);
        AppendExceptionElement(xml, payload, envelope.LocatorMode);
        xml.Append("</ows:ExceptionReport>");
        return xml.ToString();
    }

    internal static IResult CreateXmlResult(
        OwsExceptionEnvelope envelope,
        OwsExceptionPayload payload,
        int statusCode)
        => Results.Content(Build(envelope, payload), XmlContentType, Encoding.UTF8, statusCode);

    private static void AppendReportOpenTag(StringBuilder xml, OwsExceptionEnvelope envelope)
    {
        xml.Append("<ows:ExceptionReport xmlns:ows=\"").Append(envelope.Namespace).Append('"');
        if (!string.IsNullOrWhiteSpace(envelope.SchemaLocation))
        {
            xml.Append(" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"");
        }

        xml.Append(" version=\"").Append(envelope.Version).Append('"');
        if (!string.IsNullOrWhiteSpace(envelope.Language))
        {
            xml.Append(" language=\"").Append(Escape(envelope.Language)).Append('"');
        }

        if (!string.IsNullOrWhiteSpace(envelope.SchemaLocation))
        {
            xml.Append(" xsi:schemaLocation=\"").Append(envelope.SchemaLocation).Append('"');
        }

        xml.Append(">\n");
    }

    private static void AppendExceptionElement(
        StringBuilder xml,
        OwsExceptionPayload payload,
        OwsLocatorMode locatorMode)
    {
        xml.Append("  <ows:Exception exceptionCode=\"").Append(EscapeAttribute(payload.ExceptionCode)).Append('"');
        if (ShouldEmitLocator(payload.Locator, locatorMode))
        {
            xml.Append(" locator=\"").Append(EscapeAttribute(payload.Locator ?? string.Empty)).Append('"');
        }

        xml.Append(">\n");
        xml.Append("    <ows:ExceptionText>").Append(Escape(payload.Detail)).Append("</ows:ExceptionText>\n");
        if (payload.AdditionalTexts is { Count: > 0 })
        {
            foreach (var text in payload.AdditionalTexts)
            {
                xml.Append("    <ows:ExceptionText>").Append(Escape(text)).Append("</ows:ExceptionText>\n");
            }
        }

        xml.Append("  </ows:Exception>\n");
    }

    private static bool ShouldEmitLocator(string? locator, OwsLocatorMode locatorMode) => locatorMode switch
    {
        OwsLocatorMode.AlwaysEmit => true,
        OwsLocatorMode.OmitWhenNull => locator is not null,
        _ => !string.IsNullOrWhiteSpace(locator)
    };

    private static string Escape(string value) => OutputText.EscapeXml(value) ?? string.Empty;

    // Escape tab/CR/LF so XML attribute whitespace normalization does not alter parsed locator values.
    private static string EscapeAttribute(string value) =>
        Escape(value)
            .Replace("\t", "&#x9;", StringComparison.Ordinal)
            .Replace("\r", "&#xD;", StringComparison.Ordinal)
            .Replace("\n", "&#xA;", StringComparison.Ordinal);
}
