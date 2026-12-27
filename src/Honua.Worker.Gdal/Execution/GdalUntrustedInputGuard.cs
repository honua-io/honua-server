// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalUntrustedInputGuard
{
    private const string WmtsCapabilitiesMarker = "<Capabilities";
    private const string WmtsNamespaceMarker = "opengis.net/wmts";
    private const string WmtsToken = "wmts";
    private const byte NonAsciiSentinel = 0xFF;

    private static readonly string[] IndirectionXmlMarkers =
    [
        "<VRTDataset",          // raster VRT
        "<OGRVRTDataSource",    // vector VRT
        "<OGRWFSDataSource",    // vector WFS service description
        "<MRF_META",            // GDAL MRF metadata description
        "<GDAL_WMS",            // GDAL WMS service description
        "<GDAL_WMTS",           // GDAL WMTS service description
        "<WMS_GDAL",            // legacy WMS service description alias
        "<WMTS_GDAL",           // legacy WMTS service description alias
        "<WCS_GDAL",            // GDAL WCS service description
        "<WMT_MS_Capabilities", // WMS 1.1 capabilities (openable by the WMS driver)
        "<WMS_Capabilities",    // WMS 1.3 capabilities (openable by the WMS driver)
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
        var scan = ScanWindow(decoded, default);
        if (scan.Marker is null)
        {
            return true;
        }

        reason = scan.Kind == MarkerKind.XmlIndirection
            ? $"input content is a GDAL indirection / service XML format ('{scan.Marker}') — "
                + "VRT / OGR VRT / WFS / MRF / WMS / WMTS / WCS blobs are refused on the untrusted-input "
                + "path because they can reference arbitrary local files or remote URLs "
                + "(KML / GML and other data formats remain accepted)"
            : $"input content references the GDAL virtual filesystem ('{scan.Marker}') — "
                + "remote / indirection VSI handlers are refused on the untrusted-input path";
        return false;
    }

    // Every marker begins with '<' and every prefix with '/', so scanning only those lead bytes keeps
    // linear-time matching across ASCII/UTF-8, UTF-16LE/BE, and UTF-32LE/BE inputs.
    internal static string? FindRefused(ReadOnlySpan<byte> window)
        => ScanRefusal(window, default).Refusal;

    internal static GuardRefusalResult ScanRefusal(ReadOnlySpan<byte> window, GuardScanState state)
    {
        var scan = ScanWindow(window, state);
        var refusal = scan.Marker is null
            ? null
            : $"it references '{scan.Marker}', which is refused on the untrusted-input path";
        return new GuardRefusalResult { Refusal = refusal, State = scan.State };
    }

    internal static int LongestRefusedLength { get; } =
        Math.Max(IndirectionXmlMarkers.Max(m => m.Length), DangerousVsiPrefixes.Max(p => p.Length));

    // Quadrupled to cover 4-byte UTF-32LE/BE code units straddling chunk boundaries.
    internal static int LongestRefusedByteLength { get; } = LongestRefusedLength * 4;

    private static readonly TextEncoding[] SupportedEncodings =
    [
        TextEncoding.Ascii,
        TextEncoding.Utf16Le,
        TextEncoding.Utf16Be,
        TextEncoding.Utf32Le,
        TextEncoding.Utf32Be,
    ];

    private enum MarkerKind
    {
        None = 0,
        XmlIndirection,
        VsiPrefix,
    }

    private readonly record struct MarkerScanResult
    {
        public string? Marker { get; init; }
        public MarkerKind Kind { get; init; }
        public GuardScanState State { get; init; }
    }

    private readonly record struct WmtsScanResult
    {
        public bool Matched { get; init; }
        public GuardScanState State { get; init; }
    }

    private readonly record struct DecodedWindow
    {
        public byte[]? Rented { get; init; }
        public int Length { get; init; }
    }

    private readonly record struct EntityStart
    {
        public bool Found { get; init; }
        public int UnitStart { get; init; }
        public TextEncoding Encoding { get; init; }
    }

    private readonly record struct EntityParseResult
    {
        public bool Matched { get; init; }
        public int CodePoint { get; init; }
        public int NextCursor { get; init; }
    }

    private readonly record struct EntityDigitScan
    {
        public int DigitCount { get; init; }
        public int Value { get; init; }
        public bool Overflow { get; init; }
        public int EndCursor { get; init; }
    }

    private readonly record struct TextEncoding(int Stride, int CharOffset)
    {
        public static readonly TextEncoding Ascii = new(1, 0);
        public static readonly TextEncoding Utf16Le = new(2, 0);
        public static readonly TextEncoding Utf16Be = new(2, 1);
        public static readonly TextEncoding Utf32Le = new(4, 0);
        public static readonly TextEncoding Utf32Be = new(4, 3);

        public int ReadAsciiUnit(ReadOnlySpan<byte> window, int unitStart)
        {
            if (unitStart < 0 || unitStart + Stride > window.Length)
            {
                return -1;
            }

            if (Stride == 1)
            {
                return window[unitStart];
            }

            for (var i = 0; i < Stride; i++)
            {
                if (i != CharOffset && window[unitStart + i] != 0)
                {
                    return -1;
                }
            }

            return window[unitStart + CharOffset];
        }

        public bool MatchesPrefix(ReadOnlySpan<byte> window, int position, string needle)
        {
            var start = position - CharOffset;
            if (start < 0 || start + (needle.Length * Stride) > window.Length)
            {
                return false;
            }

            for (var i = 0; i < needle.Length; i++)
            {
                var unit = ReadAsciiUnit(window, start + (i * Stride));
                if (unit < 0 || ToLowerAscii((byte)unit) != ToLowerAscii((byte)needle[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public EntityParseResult ParseNumericEntity(ReadOnlySpan<byte> window, int ampStart)
        {
            var hashStart = ampStart + Stride;
            if (ReadAsciiUnit(window, hashStart) != '#')
            {
                return new EntityParseResult { Matched = false, CodePoint = -1, NextCursor = ampStart };
            }

            var cursor = hashStart + Stride;
            var maybeHex = ReadAsciiUnit(window, cursor);
            var isHex = maybeHex is 'x' or 'X';
            if (isHex)
            {
                cursor += Stride;
            }

            var digits = isHex ? ScanHexDigits(window, cursor) : ScanDecimalDigits(window, cursor);
            if (digits.DigitCount > 0 && ReadAsciiUnit(window, digits.EndCursor) == ';')
            {
                return new EntityParseResult
                {
                    Matched = true,
                    CodePoint = digits.Overflow ? -1 : digits.Value,
                    NextCursor = digits.EndCursor + Stride,
                };
            }

            return new EntityParseResult { Matched = false, CodePoint = -1, NextCursor = digits.EndCursor };
        }

        private EntityDigitScan ScanDecimalDigits(ReadOnlySpan<byte> window, int start)
            => ScanDigits(window, start, 10);

        private EntityDigitScan ScanHexDigits(ReadOnlySpan<byte> window, int start)
            => ScanDigits(window, start, 16);

        private EntityDigitScan ScanDigits(ReadOnlySpan<byte> window, int start, int numericBase)
        {
            var cursor = start;
            var count = 0;
            var value = 0;
            var overflow = false;

            while (true)
            {
                var unit = ReadAsciiUnit(window, cursor);
                var digit = unit < 0 ? -1 : ParseDigit((byte)unit, numericBase);
                if (digit < 0)
                {
                    return new EntityDigitScan
                    {
                        DigitCount = count,
                        Value = value,
                        Overflow = overflow,
                        EndCursor = cursor,
                    };
                }

                count++;
                if (!overflow)
                {
                    value = (value * numericBase) + digit;
                    overflow = value > 0x10FFFF;
                }

                cursor += Stride;
            }
        }
    }

    private static MarkerScanResult ScanWindow(ReadOnlySpan<byte> window, GuardScanState state)
    {
        var literal = ScanLiteralWindow(window, state);
        if (literal.Marker is not null)
        {
            return literal;
        }

        var decoded = DecodeNumericEntities(window);
        if (decoded.Rented is null)
        {
            return literal;
        }

        try
        {
            return ScanLiteralWindow(decoded.Rented.AsSpan(0, decoded.Length), literal.State);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(decoded.Rented);
        }
    }

    private static MarkerScanResult ScanLiteralWindow(ReadOnlySpan<byte> window, GuardScanState state)
    {
        var offset = 0;
        while (offset < window.Length)
        {
            var hit = window[offset..].IndexOfAny((byte)'<', (byte)'/');
            if (hit < 0)
            {
                break;
            }

            var position = offset + hit;
            var hitResult = MatchAtPosition(window, position, state);
            state = hitResult.State;
            if (hitResult.Marker is not null)
            {
                return hitResult;
            }

            offset = position + 1;
        }

        if (!state.SawWmtsNamespace && ContainsWmtsNamespace(window))
        {
            state = state with { SawWmtsNamespace = true };
        }

        return state is { SawCapabilities: true, SawWmtsNamespace: true }
            ? new MarkerScanResult { Marker = WmtsCapabilitiesMarker, Kind = MarkerKind.XmlIndirection, State = state }
            : new MarkerScanResult { State = state };
    }

    private static MarkerScanResult MatchAtPosition(ReadOnlySpan<byte> window, int position, GuardScanState state)
    {
        if (window[position] != (byte)'<')
        {
            var vsiMarker = MatchAnyAt(window, position, DangerousVsiPrefixes);
            return new MarkerScanResult
            {
                Marker = vsiMarker,
                Kind = vsiMarker is null ? MarkerKind.None : MarkerKind.VsiPrefix,
                State = state,
            };
        }

        var xmlMarker = MatchAnyAt(window, position, IndirectionXmlMarkers);
        if (xmlMarker is not null)
        {
            return new MarkerScanResult { Marker = xmlMarker, Kind = MarkerKind.XmlIndirection, State = state };
        }

        var wmts = MatchWmtsCapabilitiesAt(window, position, state);
        return wmts.Matched
            ? new MarkerScanResult { Marker = WmtsCapabilitiesMarker, Kind = MarkerKind.XmlIndirection, State = wmts.State }
            : new MarkerScanResult { State = wmts.State };
    }

    private static WmtsScanResult MatchWmtsCapabilitiesAt(
        ReadOnlySpan<byte> window,
        int position,
        GuardScanState state)
    {
        foreach (var encoding in SupportedEncodings)
        {
            if (!encoding.MatchesPrefix(window, position, WmtsCapabilitiesMarker))
            {
                continue;
            }

            var afterTag = position - encoding.CharOffset + (WmtsCapabilitiesMarker.Length * encoding.Stride);
            if (!IsCapabilitiesDelimiter(window, afterTag, encoding))
            {
                continue;
            }

            state = state with { SawCapabilities = true };
            if (state.SawWmtsNamespace || OpeningTagContainsWmts(window, afterTag, encoding))
            {
                return new WmtsScanResult { Matched = true, State = state };
            }

            if (ContainsEncodedNeedle(window, WmtsNamespaceMarker, encoding))
            {
                return new WmtsScanResult { Matched = true, State = state with { SawWmtsNamespace = true } };
            }
        }

        return new WmtsScanResult { Matched = false, State = state };
    }

    private static bool IsCapabilitiesDelimiter(ReadOnlySpan<byte> window, int index, TextEncoding encoding)
        => encoding.ReadAsciiUnit(window, index) is ' ' or '\t' or '\r' or '\n' or '>' or '/';

    private static bool OpeningTagContainsWmts(ReadOnlySpan<byte> window, int start, TextEncoding encoding)
    {
        var cursor = start;
        while (cursor + encoding.Stride <= window.Length)
        {
            var ch = encoding.ReadAsciiUnit(window, cursor);
            if (ch is '>' or '<')
            {
                return false;
            }

            if (ch >= 0
                && ToLowerAscii((byte)ch) == (byte)'w'
                && encoding.MatchesPrefix(window, cursor + encoding.CharOffset, WmtsToken))
            {
                return true;
            }

            cursor += encoding.Stride;
        }

        return false;
    }

    private static bool ContainsWmtsNamespace(ReadOnlySpan<byte> window)
    {
        var offset = 0;
        while (offset < window.Length)
        {
            var hit = window[offset..].IndexOfAny((byte)'o', (byte)'O');
            if (hit < 0)
            {
                return false;
            }

            var position = offset + hit;
            foreach (var encoding in SupportedEncodings)
            {
                if (encoding.MatchesPrefix(window, position, WmtsNamespaceMarker))
                {
                    return true;
                }
            }

            offset = position + 1;
        }

        return false;
    }

    private static bool ContainsEncodedNeedle(ReadOnlySpan<byte> window, string needle, TextEncoding encoding)
    {
        var lowerFirst = ToLowerAscii((byte)needle[0]);
        var upperFirst = (byte)(lowerFirst is >= (byte)'a' and <= (byte)'z' ? lowerFirst - 32 : lowerFirst);
        var offset = 0;
        while (offset < window.Length)
        {
            var hit = window[offset..].IndexOfAny(lowerFirst, upperFirst);
            if (hit < 0)
            {
                return false;
            }

            var position = offset + hit;
            if (encoding.MatchesPrefix(window, position, needle))
            {
                return true;
            }

            offset = position + 1;
        }

        return false;
    }

    private static byte ToLowerAscii(byte b)
        => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;

    private static string? MatchAnyAt(ReadOnlySpan<byte> window, int position, string[] needles)
    {
        foreach (var encoding in SupportedEncodings)
        {
            foreach (var needle in needles)
            {
                if (encoding.MatchesPrefix(window, position, needle))
                {
                    return needle;
                }
            }
        }

        return null;
    }

    private static DecodedWindow DecodeNumericEntities(ReadOnlySpan<byte> window)
    {
        var start = LocateFirstAsciiNumericEntity(window);
        if (!start.Found)
        {
            return default;
        }

        var encoding = start.Encoding;
        var rented = ArrayPool<byte>.Shared.Rent((window.Length / encoding.Stride) + 1);
        var write = DecodeWindowInto(window, start, rented);
        return new DecodedWindow { Rented = rented, Length = write };
    }

    private static int DecodeWindowInto(ReadOnlySpan<byte> window, EntityStart start, byte[] destination)
    {
        var encoding = start.Encoding;
        var cursor = start.UnitStart % encoding.Stride;
        var write = 0;

        while (cursor + encoding.Stride <= window.Length)
        {
            var ch = encoding.ReadAsciiUnit(window, cursor);
            if (ch != '&')
            {
                destination[write++] = ch < 0 ? NonAsciiSentinel : (byte)ch;
                cursor += encoding.Stride;
                continue;
            }

            var parsed = encoding.ParseNumericEntity(window, cursor);
            if (parsed.Matched)
            {
                destination[write++] = parsed.CodePoint is >= 1 and <= 127 ? (byte)parsed.CodePoint : NonAsciiSentinel;
                cursor = parsed.NextCursor;
                continue;
            }

            var copyUntil = Math.Max(parsed.NextCursor, cursor + encoding.Stride);
            while (cursor < copyUntil)
            {
                var raw = encoding.ReadAsciiUnit(window, cursor);
                destination[write++] = raw < 0 ? NonAsciiSentinel : (byte)raw;
                cursor += encoding.Stride;
            }
        }

        return write;
    }

    private static EntityStart LocateFirstAsciiNumericEntity(ReadOnlySpan<byte> window)
    {
        var offset = 0;
        while (offset < window.Length)
        {
            var hit = window[offset..].IndexOf((byte)'&');
            if (hit < 0)
            {
                break;
            }

            var position = offset + hit;
            foreach (var encoding in SupportedEncodings)
            {
                var unitStart = position - encoding.CharOffset;
                if (encoding.ReadAsciiUnit(window, unitStart) != '&')
                {
                    continue;
                }

                var parsed = encoding.ParseNumericEntity(window, unitStart);
                if (parsed.Matched && parsed.CodePoint is >= 1 and <= 127)
                {
                    return new EntityStart { Found = true, UnitStart = unitStart, Encoding = encoding };
                }
            }

            offset = position + 1;
        }

        return default;
    }

    private static int ParseDigit(byte b, int numericBase)
    {
        if (b is >= (byte)'0' and <= (byte)'9')
        {
            return b - (byte)'0';
        }

        if (numericBase == 16)
        {
            if (b is >= (byte)'a' and <= (byte)'f')
            {
                return b - (byte)'a' + 10;
            }

            if (b is >= (byte)'A' and <= (byte)'F')
            {
                return b - (byte)'A' + 10;
            }
        }

        return -1;
    }
}

internal readonly record struct GuardScanState
{
    public bool SawCapabilities { get; init; }
    public bool SawWmtsNamespace { get; init; }
}

internal readonly record struct GuardRefusalResult
{
    public string? Refusal { get; init; }
    public GuardScanState State { get; init; }
}

// Applies GdalUntrustedInputGuard to an extracted file in chunks, so a VRT, service description or VSI
// reference that arrived inside a ZIP or staged artifact is refused like a bare upload. A match may straddle two chunks.
internal sealed class GdalUntrustedFileScanner
{
    private const int ChunkSize = 64 * 1024;
    private readonly int _carryLength = GdalUntrustedInputGuard.LongestRefusedByteLength - 1;
    private readonly byte[] _window;
    private readonly int _chunkSize;
    private int _carried;
    private GuardScanState _state;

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
        var scan = GdalUntrustedInputGuard.ScanRefusal(_window.AsSpan(0, length), _state);
        _state = scan.State;
        if (scan.Refusal is not null)
        {
            return scan.Refusal;
        }

        _carried = Math.Min(_carryLength, length);
        _window.AsSpan(length - _carried, _carried).CopyTo(_window);
        return null;
    }
}
