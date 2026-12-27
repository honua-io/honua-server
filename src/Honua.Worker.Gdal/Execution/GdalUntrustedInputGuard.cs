// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Worker.Gdal.Execution;

internal static class GdalUntrustedInputGuard
{
    private static readonly string[] IndirectionXmlMarkers =
    [
        "<VRTDataset",         // raster VRT
        "<OGRVRTDataSource",   // vector VRT
        "<GDAL_WMS",           // GDAL WMS service description
        "<GDAL_WMTS",          // GDAL WMTS service description
        "<WMS_GDAL",           // legacy WMS service description alias
        "<WMTS_GDAL",          // legacy WMTS service description alias
        "<WCS_GDAL",           // GDAL WCS service description
        "<WMT_MS_Capabilities", // WMS 1.1 capabilities (openable by the WMS driver)
        "<WMS_Capabilities",   // WMS 1.3 capabilities (openable by the WMS driver)
    ];

    private static readonly string[] DangerousVsiPrefixes =
    [
        "/vsicurl_streaming",
        "/vsicurl",
        "/vsis3",
        "/vsigs",
        "/vsiaz",
        "/vsiadls",
        "/vsioss",
        "/vsiswift",
        "/vsihdfs",
        "/vsiwebhdfs",
        "/vsihttp",
        "/vsizip",
        "/vsitar",
        "/vsitgz",
        "/vsigzip",
        "/vsizstd",
        "/vsilz4",
        "/vsi7z",
        "/vsirar",
        "/vsimem",
        "/vsistdin",
        "/vsistdout",
        "/vsisubfile",
        "/vsisparse",
        "/vsicached",
        "/vsicrypt",
    ];

    public static bool IsAdmissible(ReadOnlySpan<byte> decoded, out string reason)
    {
        reason = "";

        if (ContainsAnyNeedle(decoded, IndirectionXmlMarkers, out var marker))
        {
            reason =
                $"input content is a GDAL indirection / service XML format ('{marker}') — "
                + "VRT / OGR VRT / WMS / WMTS / WCS blobs are refused on the untrusted-input "
                + "path because they can reference arbitrary local files or remote URLs "
                + "(KML / GML and other data formats remain accepted)";
            return false;
        }

        if (ContainsAnyNeedle(decoded, DangerousVsiPrefixes, out var matched))
        {
            reason =
                $"input content references the GDAL virtual filesystem ('{matched}') — "
                + "remote / indirection VSI handlers are refused on the untrusted-input path";
            return false;
        }

        return true;
    }

    private static bool ContainsAnyNeedle(
        ReadOnlySpan<byte> decoded,
        string[] needles,
        out string matched)
    {
        var leadByte = (byte)needles[0][0];
        var offset = 0;
        while (offset < decoded.Length)
        {
            var hit = decoded[offset..].IndexOf(leadByte);
            if (hit < 0)
            {
                break;
            }

            var position = offset + hit;
            var candidate = MatchAnyAt(decoded, position, needles);
            if (candidate is not null)
            {
                matched = candidate;
                return true;
            }

            offset = position + 1;
        }

        matched = "";
        return false;
    }

    private static byte ToLowerAscii(byte b)
        => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;

    // Every marker begins with '<' and every prefix with '/', so scanning only those lead bytes keeps
    // linear-time matching across ASCII/UTF-8, UTF-16LE, and UTF-16BE inputs.
    internal static string? FindRefused(ReadOnlySpan<byte> window)
    {
        var offset = 0;
        while (offset < window.Length)
        {
            var hit = window[offset..].IndexOfAny((byte)'<', (byte)'/');
            if (hit < 0)
            {
                return null;
            }

            var position = offset + hit;
            var needles = window[position] == (byte)'<' ? IndirectionXmlMarkers : DangerousVsiPrefixes;
            var marker = MatchAnyAt(window, position, needles);
            if (marker is not null)
            {
                return $"it references '{marker}', which is refused on the untrusted-input path";
            }

            offset = position + 1;
        }

        return null;
    }

    internal static int LongestRefusedLength { get; } =
        Math.Max(IndirectionXmlMarkers.Max(m => m.Length), DangerousVsiPrefixes.Max(p => p.Length));

    // Doubled to cover 2-byte UTF-16LE/BE code units straddling chunk boundaries.
    internal static int LongestRefusedByteLength { get; } = LongestRefusedLength * 2;

    private static string? MatchAnyAt(ReadOnlySpan<byte> window, int position, string[] needles)
    {
        var tail = window[position..];
        var hasUtf16BeLead = position > 0 && window[position - 1] == 0;
        var utf16BeTail = hasUtf16BeLead ? window[(position - 1)..] : ReadOnlySpan<byte>.Empty;

        foreach (var needle in needles)
        {
            if (MatchesAsciiPrefix(tail, needle)
                || MatchesUtf16LePrefix(tail, needle)
                || (hasUtf16BeLead && MatchesUtf16BePrefix(utf16BeTail, needle)))
            {
                return needle;
            }
        }

        return null;
    }

    private static bool MatchesAsciiPrefix(ReadOnlySpan<byte> candidate, string needle)
    {
        if (candidate.Length < needle.Length)
        {
            return false;
        }

        for (var i = 0; i < needle.Length; i++)
        {
            if (ToLowerAscii(candidate[i]) != ToLowerAscii((byte)needle[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesUtf16LePrefix(ReadOnlySpan<byte> candidate, string needle)
    {
        if (candidate.Length < needle.Length * 2)
        {
            return false;
        }

        for (var i = 0; i < needle.Length; i++)
        {
            if (ToLowerAscii(candidate[i * 2]) != ToLowerAscii((byte)needle[i]) || candidate[(i * 2) + 1] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesUtf16BePrefix(ReadOnlySpan<byte> candidate, string needle)
    {
        if (candidate.Length < needle.Length * 2)
        {
            return false;
        }

        for (var i = 0; i < needle.Length; i++)
        {
            if (candidate[i * 2] != 0 || ToLowerAscii(candidate[(i * 2) + 1]) != ToLowerAscii((byte)needle[i]))
            {
                return false;
            }
        }

        return true;
    }
}

// Applies GdalUntrustedInputGuard to an extracted file in chunks, so a VRT, service description or VSI
// reference that arrived inside a ZIP is refused like a bare upload. A match may straddle two chunks.
internal sealed class GdalUntrustedFileScanner
{
    private const int ChunkSize = 64 * 1024;
    private readonly int _carryLength = GdalUntrustedInputGuard.LongestRefusedByteLength - 1;
    private readonly byte[] _window;
    private readonly int _chunkSize;
    private int _carried;

    public GdalUntrustedFileScanner(int chunkSize)
    {
        _chunkSize = chunkSize;
        _window = new byte[chunkSize + GdalUntrustedInputGuard.LongestRefusedByteLength];
    }

    public static async Task<string?> ScanFileAsync(string path, CancellationToken cancellationToken)
    {
        var scanner = new GdalUntrustedFileScanner(ChunkSize);
        var buffer = new byte[ChunkSize];
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            var reason = scanner.FindRefusal(buffer.AsSpan(0, read));
            if (reason is not null)
            {
                return reason;
            }
        }

        return null;
    }

    public string? FindRefusal(ReadOnlySpan<byte> chunk)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(chunk.Length, _chunkSize);
        chunk.CopyTo(_window.AsSpan(_carried));
        var length = _carried + chunk.Length;
        var reason = GdalUntrustedInputGuard.FindRefused(_window.AsSpan(0, length));
        if (reason is not null)
        {
            return reason;
        }

        _carried = Math.Min(_carryLength, length);
        _window.AsSpan(length - _carried, _carried).CopyTo(_window);
        return null;
    }
}
