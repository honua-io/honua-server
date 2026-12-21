// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Shared.Services;

namespace Honua.Infrastructure.Models;

internal sealed record OwsExceptionEnvelope(
    string Namespace,
    string Version)
{
    internal static readonly OwsExceptionEnvelope Ows10ForWfs11 =
        new("http://www.opengis.net/ows", "1.1.0");

    internal static readonly OwsExceptionEnvelope Ows11 =
        new("http://www.opengis.net/ows/1.1", "1.0.0");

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
        new("http://www.opengis.net/ows/2.0", "2.0.0");

    internal static readonly OwsExceptionEnvelope Ows20WithSchema =
        new("http://www.opengis.net/ows/2.0", "2.0.0")
        {
            SchemaLocation = "http://www.opengis.net/ows/2.0 http://schemas.opengis.net/ows/2.0/owsExceptionReport.xsd"
        };

    public string? SchemaLocation { get; init; }

    public string? Language { get; init; }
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
        AppendExceptionElement(xml, payload);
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

    private static void AppendExceptionElement(StringBuilder xml, OwsExceptionPayload payload)
    {
        xml.Append("  <ows:Exception exceptionCode=\"").Append(Escape(payload.ExceptionCode)).Append('"');
        if (!string.IsNullOrWhiteSpace(payload.Locator))
        {
            xml.Append(" locator=\"").Append(Escape(payload.Locator)).Append('"');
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

    private static string Escape(string value) => OutputText.EscapeXml(value) ?? string.Empty;
}
