// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Migration.Services;

internal static class OgcTileResponseValidator
{
    public static void ValidateContentType(string? mediaType)
    {
        if (!IsAllowedTileContentType(mediaType))
        {
            throw new InvalidOperationException(
                $"WMTS tile response returned unexpected content type '{mediaType}'.");
        }
    }

    public static string ValidatePayload(byte[] payload, string expectedFormat)
    {
        if (payload.Length == 0)
        {
            throw new InvalidOperationException("WMTS tile response returned an empty body.");
        }

        if (!IsRasterImageFormat(expectedFormat))
        {
            return expectedFormat;
        }

        var detectedMediaType = DetectImageMediaType(payload);
        if (detectedMediaType is null)
        {
            throw new InvalidOperationException(
                $"WMTS tile response body did not match a supported image signature for '{expectedFormat}'.");
        }

        return detectedMediaType;
    }

    internal static string? DetectImageMediaType(ReadOnlySpan<byte> bytes)
    {
        if (IsPng(bytes))
        {
            return "image/png";
        }

        if (IsJpeg(bytes))
        {
            return "image/jpeg";
        }

        if (IsGif(bytes))
        {
            return "image/gif";
        }

        if (IsWebp(bytes))
        {
            return "image/webp";
        }

        if (IsTiff(bytes))
        {
            return "image/tiff";
        }

        return IsBmp(bytes) ? "image/bmp" : null;
    }

    private static bool IsAllowedTileContentType(string? mediaType)
        => string.IsNullOrWhiteSpace(mediaType)
            || mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/vnd.mapbox-vector-tile", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/x-protobuf", StringComparison.OrdinalIgnoreCase);

    private static bool IsRasterImageFormat(string? format)
        => !string.IsNullOrWhiteSpace(format) && format.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static bool IsPng(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private static bool IsJpeg(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private static bool IsGif(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F'
            && bytes[3] == '8' && (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a';

    private static bool IsWebp(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P';

    private static bool IsTiff(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 4
            && ((bytes[0] == 'I' && bytes[1] == 'I' && bytes[2] == 0x2A && bytes[3] == 0x00)
                || (bytes[0] == 'M' && bytes[1] == 'M' && bytes[2] == 0x00 && bytes[3] == 0x2A));

    private static bool IsBmp(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 2 && bytes[0] == 'B' && bytes[1] == 'M';
}
