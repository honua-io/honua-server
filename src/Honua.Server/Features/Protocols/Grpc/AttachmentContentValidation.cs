// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Protocols.Grpc;

internal static class AttachmentContentValidation
{
    private const string InvalidSignatureMessage = "The attachment content does not match its declared content type.";
    private const int MarkupInspectLimit = 512;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Gif87Signature = "GIF87a"u8.ToArray();
    private static readonly byte[] Gif89Signature = "GIF89a"u8.ToArray();
    private static readonly byte[] RiffSignature = "RIFF"u8.ToArray();
    private static readonly byte[] WebpSignature = "WEBP"u8.ToArray();
    private static readonly byte[] BmpSignature = "BM"u8.ToArray();
    private static readonly byte[] TiffLittleEndian = [0x49, 0x49, 0x2A, 0x00];
    private static readonly byte[] TiffBigEndian = [0x4D, 0x4D, 0x00, 0x2A];
    private static readonly byte[] BigTiffLittleEndian = [0x49, 0x49, 0x2B, 0x00];
    private static readonly byte[] BigTiffBigEndian = [0x4D, 0x4D, 0x00, 0x2B];
    private static readonly byte[] PdfSignature = "%PDF-"u8.ToArray();
    private static readonly byte[] ZipLocalHeader = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] ZipEmptyArchive = [0x50, 0x4B, 0x05, 0x06];
    private static readonly byte[] ZipSpannedArchive = [0x50, 0x4B, 0x07, 0x08];
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly FrozenSet<string> BlockedMimeTypes = new[]
    {
        "image/svg+xml",
        "text/html",
        "application/xhtml+xml",
        "text/javascript",
        "application/javascript",
        "application/x-javascript",
        "text/ecmascript",
        "application/ecmascript",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool IsBlockedMimeType(string mediaType)
        => BlockedMimeTypes.Contains(mediaType);

    internal static FileValidationResult ValidatePrefix(
        ReadOnlySpan<byte> prefix,
        string fileName,
        string contentType)
    {
        var signatureResult = UploadContentSignature.Validate(prefix, fileName);
        if (!signatureResult.IsValid)
        {
            return signatureResult;
        }

        var mediaType = ExtractMediaType(contentType);
        if (IsBlockedMimeType(mediaType))
        {
            return FileValidationResult.Invalid("The attachment content type is not allowed.");
        }

        if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && LooksLikeActiveMarkup(prefix))
        {
            return FileValidationResult.Invalid(InvalidSignatureMessage);
        }

        return MatchesDeclaredMagicBytes(prefix, mediaType)
            ? FileValidationResult.Valid()
            : FileValidationResult.Invalid(InvalidSignatureMessage);
    }

    private static string ExtractMediaType(string contentType)
        => contentType.Split(';', 2)[0].Trim().ToLowerInvariant();

    private static bool MatchesDeclaredMagicBytes(ReadOnlySpan<byte> prefix, string mediaType) => mediaType switch
    {
        "image/png" => prefix.StartsWith(PngSignature),
        "image/jpeg" or "image/jpg" => prefix.StartsWith(JpegSignature),
        "image/gif" => prefix.StartsWith(Gif87Signature) || prefix.StartsWith(Gif89Signature),
        "image/webp" => prefix.Length >= 12 && prefix.StartsWith(RiffSignature) && prefix.Slice(8, 4).SequenceEqual(WebpSignature),
        "image/bmp" => prefix.StartsWith(BmpSignature),
        "image/tiff" or "image/geotiff" => IsTiffSignature(prefix),
        "application/pdf" => prefix.StartsWith(PdfSignature),
        "application/zip" or "application/x-zip-compressed" => IsZipSignature(prefix),
        _ => true,
    };

    private static bool IsTiffSignature(ReadOnlySpan<byte> prefix)
        => prefix.StartsWith(TiffLittleEndian)
            || prefix.StartsWith(TiffBigEndian)
            || prefix.StartsWith(BigTiffLittleEndian)
            || prefix.StartsWith(BigTiffBigEndian);

    private static bool IsZipSignature(ReadOnlySpan<byte> prefix)
        => prefix.StartsWith(ZipLocalHeader)
            || prefix.StartsWith(ZipEmptyArchive)
            || prefix.StartsWith(ZipSpannedArchive);

    private static bool LooksLikeActiveMarkup(ReadOnlySpan<byte> prefix)
    {
        var sample = TrimLeadingBomAndWhitespace(prefix);
        if (sample.IsEmpty || sample[0] != (byte)'<')
        {
            return false;
        }

        var text = Encoding.ASCII.GetString(sample[..Math.Min(sample.Length, MarkupInspectLimit)]);
        return text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<script", StringComparison.OrdinalIgnoreCase)
            || (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
                && text.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    private static ReadOnlySpan<byte> TrimLeadingBomAndWhitespace(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Utf8Bom))
        {
            bytes = bytes[Utf8Bom.Length..];
        }

        var index = 0;
        while (index < bytes.Length && bytes[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            index++;
        }

        return bytes[index..];
    }
}
