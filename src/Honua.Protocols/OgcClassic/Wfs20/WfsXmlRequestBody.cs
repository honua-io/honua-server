// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Infrastructure.Xml;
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

        var httpEncoding = ResolveHttpCharsetEncoding(context.Request);
        var isTransaction = string.Equals(
            TryReadRootElementName(payload, httpEncoding),
            Wfs20Utilities.Operations.Transaction,
            StringComparison.OrdinalIgnoreCase);
        var limits = isTransaction && acceptsEditSizedTransaction
            ? ResolveTransactionLimits(edits)
            : new XmlDocumentLimits(maxQueryBytes, XmlReaderLimits.Default);
        if (payload.Length > limits.MaxCharactersInDocument)
        {
            throw BodyTooLarge(limits.MaxCharactersInDocument);
        }

        return ParseDocument(payload, httpEncoding, (limits, isTransaction));
    }

    private static XDocument ParseDocument(
        byte[] payload,
        Encoding? httpEncoding,
        (XmlDocumentLimits Limits, bool IsTransaction) options)
    {
        try
        {
            var settings = CreateProhibitingDtdSettings(options.Limits.MaxCharactersInDocument);
            using var stream = new MemoryStream(payload, writable: false);
            using var innerReader = CreateXmlReader(stream, httpEncoding, settings);
            using var boundedReader = new BoundedDepthXmlReader(innerReader, options.Limits.Reader);
            return XmlDocumentLoader.Load(boundedReader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlContentLimitException ex) when (options.IsTransaction)
        {
            throw new RequestBodyTooLargeException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is XmlException or DecoderFallbackException or ArgumentException)
        {
            throw new InvalidDataException("Invalid WFS XML request body.", ex);
        }
    }

    private static string? TryReadRootElementName(byte[] payload, Encoding? httpEncoding)
    {
        try
        {
            var settings = CreateProhibitingDtdSettings(Math.Max(1, payload.Length));
            using var stream = new MemoryStream(payload, writable: false);
            using var reader = CreateXmlReader(stream, httpEncoding, settings);
            return reader.MoveToContent() == XmlNodeType.Element ? reader.LocalName : null;
        }
        catch (Exception ex) when (ex is XmlException or DecoderFallbackException or ArgumentException)
        {
            return null;
        }
    }

    private static XmlReader CreateXmlReader(MemoryStream stream, Encoding? httpEncoding, XmlReaderSettings settings)
    {
        if (httpEncoding is null)
        {
            // codeql[cs/xml/missing-validation]: DtdProcessing is Prohibit, XmlResolver is null,
            // MaxCharactersFromEntities is 0, and element depth, count, namespace declarations, and document size are bounded.
            // codeql[cs/xml/insecure-dtd-handling]: DTD processing is prohibited.
            return XmlReader.Create(stream, settings);
        }

        var textReader = new StreamReader(stream, httpEncoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        try
        {
            // codeql[cs/xml/missing-validation]: DtdProcessing is Prohibit, XmlResolver is null,
            // MaxCharactersFromEntities is 0, and element depth, count, namespace declarations, and document size are bounded.
            // codeql[cs/xml/insecure-dtd-handling]: DTD processing is prohibited.
            return XmlReader.Create(textReader, settings);
        }
        catch
        {
            textReader.Dispose();
            throw;
        }
    }

    private static Encoding? ResolveHttpCharsetEncoding(HttpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ContentType) ||
            !MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType))
        {
            return null;
        }

        var charset = mediaType.CharSet?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(charset))
        {
            return null;
        }

        try
        {
            return Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"Unsupported WFS XML request charset '{charset}'.", ex);
        }
    }

    private static XmlReaderSettings CreateProhibitingDtdSettings(long maxCharactersInDocument)
        => new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = maxCharactersInDocument,
            CloseInput = true,
        };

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
