// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;

namespace Honua.Core.Features.Infrastructure.Validation;

public readonly record struct XmlPayloadInput(ReadOnlyMemory<byte> Payload, string? ContentType = null);

public static partial class RemoteXmlDocumentParser
{
    private const int MaxXmlDeclarationScanBytes = 256;
    private const int XmlDeclarationPrefixLength = 5;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Le = new UnicodeEncoding(false, false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf16Be = new UnicodeEncoding(true, false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUtf32Le = new UTF32Encoding(false, false, throwOnInvalidCharacters: true);
    private static readonly Encoding StrictUtf32Be = new UTF32Encoding(true, false, throwOnInvalidCharacters: true);

    private static ReadOnlySpan<byte> Utf32BeBom => [0x00, 0x00, 0xFE, 0xFF];
    private static ReadOnlySpan<byte> Utf32LeBom => [0xFF, 0xFE, 0x00, 0x00];
    private static ReadOnlySpan<byte> Utf16BeBom => [0xFE, 0xFF];
    private static ReadOnlySpan<byte> Utf16LeBom => [0xFF, 0xFE];
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private readonly record struct ResolvedXmlEncoding(Encoding Encoding, int BomLength);

    public static XDocument ParseProhibitingDtd(
        XmlPayloadInput input,
        LoadOptions loadOptions,
        XmlDocumentLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxCharactersInDocument, 1);

        var resolved = ResolveStrictEncoding(input.Payload.Span, input.ContentType);
        var settings = CreateProhibitingDtdSettings(limits.MaxCharactersInDocument);

        using var stream = CreatePayloadStream(input.Payload, resolved.BomLength);
        using var textReader = new StreamReader(
            stream, resolved.Encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        // codeql[cs/xml/missing-validation]: DtdProcessing is Prohibit, XmlResolver is null,
        // MaxCharactersFromEntities is 0, and element depth, count, namespace declarations, and document size are bounded.
        // codeql[cs/xml/insecure-dtd-handling]: DTD processing is prohibited.
        using var innerReader = XmlReader.Create(textReader, settings);
        using var boundedReader = new BoundedDepthXmlReader(innerReader, limits.Reader);
        return XmlDocumentLoader.Load(boundedReader, loadOptions);
    }

    public static string? TryReadRootElementName(XmlPayloadInput input)
    {
        try
        {
            var resolved = ResolveStrictEncoding(input.Payload.Span, input.ContentType);
            var settings = CreateProhibitingDtdSettings(Math.Max(1, input.Payload.Length));
            using var stream = CreatePayloadStream(input.Payload, resolved.BomLength);
            using var textReader = new StreamReader(
                stream, resolved.Encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            // codeql[cs/xml/missing-validation]: only the root element is read, with DtdProcessing prohibited and XmlResolver null.
            // codeql[cs/xml/insecure-dtd-handling]: DTD processing is prohibited.
            using var reader = XmlReader.Create(textReader, settings);
            return reader.MoveToContent() == XmlNodeType.Element ? reader.LocalName : null;
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static string? TryDecodePrefixForInspection(ReadOnlySpan<byte> prefix, string? contentType)
    {
        if (prefix.IsEmpty)
        {
            return string.Empty;
        }

        try
        {
            var resolved = ResolveStrictEncoding(prefix, contentType);
            var body = prefix[resolved.BomLength..];
            if (body.IsEmpty)
            {
                return string.Empty;
            }

            var decoder = resolved.Encoding.GetDecoder();
            var chars = new char[resolved.Encoding.GetMaxCharCount(body.Length)];
            var charCount = decoder.GetChars(body, chars, flush: false);
            if (charCount == 0 || chars.AsSpan(0, charCount).Contains('\0'))
            {
                return null;
            }

            return new string(chars, 0, charCount);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static ResolvedXmlEncoding ResolveStrictEncoding(ReadOnlySpan<byte> payload, string? contentType)
    {
        if (TryDetectBom(payload) is { } bom)
        {
            return bom;
        }

        if (TryExtractHttpCharset(contentType) is { } httpCharset)
        {
            return new ResolvedXmlEncoding(CreateStrictEncoding(httpCharset), 0);
        }

        if (TryDetectBomLessUnicode(payload) is { } unicode)
        {
            return unicode;
        }

        if (TryReadXmlDeclarationEncoding(payload) is { } declaredCharset)
        {
            return new ResolvedXmlEncoding(CreateStrictEncoding(declaredCharset), 0);
        }

        return new ResolvedXmlEncoding(StrictUtf8, 0);
    }

    private static ResolvedXmlEncoding? TryDetectBom(ReadOnlySpan<byte> payload)
    {
        if (payload.StartsWith(Utf32BeBom))
        {
            return new ResolvedXmlEncoding(StrictUtf32Be, Utf32BeBom.Length);
        }

        if (payload.StartsWith(Utf32LeBom))
        {
            return new ResolvedXmlEncoding(StrictUtf32Le, Utf32LeBom.Length);
        }

        if (payload.StartsWith(Utf16BeBom))
        {
            return new ResolvedXmlEncoding(StrictUtf16Be, Utf16BeBom.Length);
        }

        if (payload.StartsWith(Utf16LeBom))
        {
            return new ResolvedXmlEncoding(StrictUtf16Le, Utf16LeBom.Length);
        }

        if (payload.StartsWith(Utf8Bom))
        {
            return new ResolvedXmlEncoding(StrictUtf8, Utf8Bom.Length);
        }

        return null;
    }

    private static ResolvedXmlEncoding? TryDetectBomLessUnicode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
        {
            return null;
        }

        if (payload[0] == 0x00 && payload[1] == 0x00 && payload[2] == 0x00 && payload[3] == (byte)'<')
        {
            return new ResolvedXmlEncoding(StrictUtf32Be, 0);
        }

        if (payload[0] == (byte)'<' && payload[1] == 0x00 && payload[2] == 0x00 && payload[3] == 0x00)
        {
            return new ResolvedXmlEncoding(StrictUtf32Le, 0);
        }

        if (payload[0] == 0x00 && payload[1] == (byte)'<' && payload[2] == 0x00 && payload[3] is > 0x00 and < 0x80)
        {
            return new ResolvedXmlEncoding(StrictUtf16Be, 0);
        }

        if (payload[0] == (byte)'<' && payload[1] == 0x00 && payload[2] is > 0x00 and < 0x80 && payload[3] == 0x00)
        {
            return new ResolvedXmlEncoding(StrictUtf16Le, 0);
        }

        return null;
    }

    private static string? TryExtractHttpCharset(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)
            || !MediaTypeHeaderValue.TryParse(contentType, out var mediaType))
        {
            return null;
        }

        var charset = mediaType.CharSet?.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(charset) ? null : charset;
    }

    private static string? TryReadXmlDeclarationEncoding(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 8 || !payload.StartsWith("<?xml"u8) || !IsAsciiWhitespace(payload[XmlDeclarationPrefixLength]))
        {
            return null;
        }

        var endIndex = FindAsciiDeclarationEnd(payload);
        if (endIndex < 0)
        {
            return null;
        }

        var declarationBody = Encoding.ASCII.GetString(payload[XmlDeclarationPrefixLength..endIndex]);
        var match = XmlDeclarationEncodingRegex().Match(declarationBody);
        if (!match.Success)
        {
            return null;
        }

        var declared = match.Groups["enc"].Value.Trim();
        return declared.Length > 0 ? declared : null;
    }

    private static int FindAsciiDeclarationEnd(ReadOnlySpan<byte> payload)
    {
        var limit = Math.Min(payload.Length, MaxXmlDeclarationScanBytes);
        for (var i = XmlDeclarationPrefixLength; i < limit - 1; i++)
        {
            if (payload[i] is 0x00 or >= 0x80)
            {
                return -1;
            }

            if (payload[i] == (byte)'?' && payload[i + 1] == (byte)'>')
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsAsciiWhitespace(byte value)
        => value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static Encoding CreateStrictEncoding(string charset)
        => Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static MemoryStream CreatePayloadStream(ReadOnlyMemory<byte> payload, int offset)
    {
        if (MemoryMarshal.TryGetArray(payload, out var segment) && segment.Array is not null)
        {
            return new MemoryStream(segment.Array, segment.Offset + offset, segment.Count - offset, writable: false);
        }

        return new MemoryStream(payload[offset..].ToArray(), writable: false);
    }

    [GeneratedRegex(@"(?<=\s)encoding\s*=\s*(?:""(?<enc>[^""]+)""|'(?<enc>[^']+)')", RegexOptions.CultureInvariant)]
    private static partial Regex XmlDeclarationEncodingRegex();
}
