// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Ogc.Classic.Wfs20;

// A signed-in caller's Transaction is bounded by the edit limits. Every other WFS document, and every
// document from an anonymous caller, is bounded by the smaller query limits.
internal static class WfsXmlRequestBody
{
    // Room for a feature with wide attributes and a multi-part geometry.
    private const int MaxElementsPerEdit = 256;
    private const int MaxNamespaceDeclarationsPerEdit = 16;

    public static async Task<XDocument?> ReadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var edits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Edits;
        var acceptsEditSizedTransaction = context.User.Identity?.IsAuthenticated == true;
        var maxQueryBytes = Math.Min(
            Wfs20DispatcherEndpoint.MaxXmlRequestBodyBytes, RequestBodySizeGuard.ResolveMaxBodyBytes(context));

        var payload = await ReadBytesAsync(
            context,
            acceptsEditSizedTransaction ? Math.Max(maxQueryBytes, edits.MaxPayloadSize) : maxQueryBytes,
            cancellationToken).ConfigureAwait(false);
        if (payload.Length == 0 || IsAsciiWhitespaceOnly(payload))
        {
            return null;
        }

        var input = new XmlPayloadInput(payload, context.Request.ContentType);
        var isTransaction = string.Equals(
            RemoteXmlDocumentParser.TryReadRootElementName(input),
            Wfs20Utilities.Operations.Transaction,
            StringComparison.OrdinalIgnoreCase);
        var limits = isTransaction && acceptsEditSizedTransaction
            ? ResolveTransactionLimits(edits)
            : new XmlDocumentLimits(maxQueryBytes, XmlReaderLimits.Default);
        if (payload.Length > limits.MaxCharactersInDocument)
        {
            throw BodyTooLarge(limits.MaxCharactersInDocument);
        }

        return isTransaction ? ParseTransaction(input, limits) : ParseDocument(input, limits);
    }

    private static XDocument ParseTransaction(XmlPayloadInput input, XmlDocumentLimits limits)
    {
        try
        {
            return ParseDocument(input, limits);
        }
        catch (InvalidDataException ex) when (ex.InnerException is XmlContentLimitException limitExceeded)
        {
            throw new RequestBodyTooLargeException(limitExceeded.Message, limitExceeded);
        }
    }

    private static XDocument ParseDocument(XmlPayloadInput input, XmlDocumentLimits limits)
    {
        try
        {
            return RemoteXmlDocumentParser.ParseProhibitingDtd(
                input, LoadOptions.PreserveWhitespace, limits);
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("Invalid WFS XML request body.", ex);
        }
    }

    private static bool IsAsciiWhitespaceOnly(byte[] payload)
    {
        foreach (var value in payload)
        {
            if (value is not (byte)' ' and not (byte)'\t' and not (byte)'\r' and not (byte)'\n')
            {
                return false;
            }
        }

        return true;
    }

    private static XmlDocumentLimits ResolveTransactionLimits(EditLimits edits)
        => new(
            edits.MaxPayloadSize,
            XmlReaderLimits.Default with
            {
                MaxElementCount = Math.Max(
                    BoundedDepthXmlReader.DefaultMaxElementCount, edits.MaxEditsPerTransaction * MaxElementsPerEdit),
                MaxNamespaceDeclarations = Math.Max(
                    BoundedDepthXmlReader.DefaultMaxNamespaceDeclarations,
                    edits.MaxEditsPerTransaction * MaxNamespaceDeclarationsPerEdit),
            });

    private static async Task<byte[]> ReadBytesAsync(
        HttpContext context, long maxBytes, CancellationToken cancellationToken)
    {
        context.Request.EnableBuffering();
        context.Request.Body.Position = 0;
        var read = await RequestBodySizeGuard.ReadBytesAsync(context, maxBytes, cancellationToken).ConfigureAwait(false);
        context.Request.Body.Position = 0;
        return read.TooLarge ? throw BodyTooLarge(maxBytes) : read.Body ?? [];
    }

    private static RequestBodyTooLargeException BodyTooLarge(long maxBytes)
        => new($"The WFS XML request body exceeds the maximum of {maxBytes.ToString(CultureInfo.InvariantCulture)} bytes.");
}
