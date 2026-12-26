// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Honua.Server.Features.Operations;

// A picture that a style or a popup carries as base64. It is one only when its bytes are a single file of the declared type.
internal static partial class PictureFile
{
    private const int MatchTimeout = 1000;

    private const int GifHeaderLength = 13;

    private static ReadOnlySpan<byte> PngStart => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> PngEnd => [0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    private static ReadOnlySpan<byte> JpegEnd => [0xFF, 0xD9];

    public static bool StartsLikePicture(string base64) => PictureStart().IsMatch(base64);

    public static bool IsEmbedded(string text) => EmbeddedPicture().IsMatch(text);

    public static string? DescribeEmbedded(string text)
    {
        var picture = EmbeddedPicture().Match(text);
        return Describe(picture.Groups["type"].Value, text[picture.Length..]);
    }

    public static string? Describe(string? contentType, string base64)
    {
        var content = new byte[base64.Length];
        if (!Convert.TryFromBase64String(base64, content, out var length))
        {
            return null;
        }

        var bytes = content.AsSpan(0, length);
        var isPicture = contentType?.ToLowerInvariant() switch
        {
            "image/png" => IsPng(bytes),
            "image/jpeg" or "image/jpg" => IsJpeg(bytes),
            "image/gif" => IsGif(bytes),
            _ => false,
        };
        return isPicture
            ? string.Create(CultureInfo.InvariantCulture, $"[picture {contentType}, {length:N0} bytes, sha256 {Convert.ToHexStringLower(SHA256.HashData(bytes))}]")
            : null;
    }

    private static bool IsPng(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.StartsWith(PngStart))
        {
            return false;
        }

        // Each chunk is its length, a name of four bytes, the content and a checksum of four bytes.
        long position = PngStart.Length;
        while (position + 12 <= bytes.Length)
        {
            var chunk = bytes[(int)position..];
            var length = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            position += 12L + length;
            if (chunk[4..].StartsWith(PngEnd))
            {
                return length == 0 && position == bytes.Length;
            }
        }

        return false;
    }

    private static bool IsJpeg(ReadOnlySpan<byte> bytes)
        => bytes is [0xFF, 0xD8, 0xFF, ..] && bytes.IndexOf(JpegEnd) == bytes.Length - JpegEnd.Length;

    private static bool IsGif(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length <= GifHeaderLength || !(bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)))
        {
            return false;
        }

        var position = GifHeaderLength + ColorTableLength(bytes[10]);
        while (position < bytes.Length && bytes[position] != 0x3B)
        {
            var next = AfterGifBlock(bytes, position);
            if (next is null)
            {
                return false;
            }

            position = next.Value;
        }

        return position == bytes.Length - 1;
    }

    private static int? AfterGifBlock(ReadOnlySpan<byte> bytes, int position)
    {
        if (bytes[position] == 0x21)
        {
            position += 2;
        }
        else if (bytes[position] == 0x2C && position + 9 < bytes.Length)
        {
            position += 11 + ColorTableLength(bytes[position + 9]);
        }
        else
        {
            return null;
        }

        while (position < bytes.Length && bytes[position] != 0)
        {
            position += bytes[position] + 1;
        }

        return position + 1;
    }

    private static int ColorTableLength(byte flags) => (flags & 0x80) == 0 ? 0 : 3 << ((flags & 0x07) + 1);

    [GeneratedRegex("^(iVBORw0KGgo|/9j/|R0lGOD)", RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex PictureStart();

    [GeneratedRegex(@"^data:(?<type>image/[\w.+-]+);base64,", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex EmbeddedPicture();
}
