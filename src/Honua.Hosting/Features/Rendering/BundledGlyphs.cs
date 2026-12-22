// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Signed-distance-field glyph ranges rendered from one bundled sans-serif face (Glyphs folder).

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Honua.Infrastructure.Rendering;

internal static class BundledGlyphs
{
    internal const string DefaultFontStackName = "Honua Default";

    internal const string PbfContentType = "application/x-protobuf";

    // Bundled glyph ranges are embedded as "<prefix><range>.pbf" (see the project file).
    private const string GlyphResourcePrefix = "Honua.Infrastructure.Rendering.Glyphs.";
    private const string GlyphResourceSuffix = ".pbf";

    // Protobuf field keys of the glyph encoding: glyphs.stacks (1), fontstack.name (1),
    // fontstack.range (2) and fontstack.glyphs (3), all length-delimited.
    private const byte StacksFieldKey = (1 << 3) | 2;
    private const byte NameFieldKey = (1 << 3) | 2;
    private const byte RangeFieldKey = (2 << 3) | 2;
    private const int GlyphsFieldNumber = 3;

    private const int GlyphRangeSize = 256;
    private const int MaxFontStackLength = 1024;

    private static readonly string[] SubstitutedFontFamilies =
    [
        DefaultFontStackName,
        "DejaVu Sans",
        "Arial",
        "Helvetica",
        "Open Sans",
        "Noto Sans",
        "Roboto",
        "Tahoma",
        "Verdana",
        "Segoe UI",
        "Calibri",
        "Liberation Sans",
        "Source Sans Pro",
        "Lato",
        "sans-serif",
    ];

    // The glyph records (encoded fontstack.glyphs entries) of every bundled range, keyed by the
    // range name and decoded on first use. Requests for other ranges never allocate an entry.
    private static readonly FrozenDictionary<string, Lazy<byte[]>> GlyphRecordsByRange =
        typeof(BundledGlyphs).Assembly.GetManifestResourceNames()
            .Where(static name => name.StartsWith(GlyphResourcePrefix, StringComparison.Ordinal)
                && name.EndsWith(GlyphResourceSuffix, StringComparison.Ordinal))
            .ToFrozenDictionary(
                static name => name[GlyphResourcePrefix.Length..^GlyphResourceSuffix.Length],
                static name => new Lazy<byte[]>(() => LoadGlyphRecords(name)),
                StringComparer.Ordinal);

    // Answers a fontstack only when one of its fonts names a family the face substitutes for.
    internal static bool TryGetGlyphPbf(
        string fontstack,
        string range,
        [NotNullWhen(true)] out byte[]? glyphPbf)
    {
        glyphPbf = null;
        if (!IsServedFontStack(fontstack)
            || !GlyphRecordsByRange.TryGetValue(range, out var glyphRecords))
        {
            return false;
        }

        glyphPbf = EncodeGlyphStack(fontstack, range, glyphRecords.Value);
        return true;
    }

    // Answers every fontstack with the bundled face, and a range the face does not cover with an empty stack:
    // a renderer drops the whole tile, not only the label, when a glyph request fails.
    internal static bool TryGetSubstituteGlyphPbf(
        string fontstack,
        string range,
        [NotNullWhen(true)] out byte[]? glyphPbf)
    {
        glyphPbf = null;
        if (string.IsNullOrWhiteSpace(fontstack) || fontstack.Length > MaxFontStackLength || !IsGlyphRange(range))
        {
            return false;
        }

        var glyphRecords = GlyphRecordsByRange.TryGetValue(range, out var bundled) ? bundled.Value : [];
        glyphPbf = EncodeGlyphStack(fontstack, range, glyphRecords);
        return true;
    }

    private static bool IsGlyphRange(string range)
    {
        var separator = range.IndexOf('-');
        return separator > 0
            && int.TryParse(range.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var first)
            && first % GlyphRangeSize == 0
            && first <= char.MaxValue
            && range.Equals(string.Create(CultureInfo.InvariantCulture, $"{first}-{first + GlyphRangeSize - 1}"), StringComparison.Ordinal);
    }

    internal static bool IsServedFontStack(string fontstack)
    {
        if (string.IsNullOrWhiteSpace(fontstack))
        {
            return false;
        }

        foreach (var font in fontstack.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var family in SubstitutedFontFamilies)
            {
                if (font.StartsWith(family, StringComparison.OrdinalIgnoreCase)
                    && (font.Length == family.Length || font[family.Length] == ' '))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static byte[] EncodeGlyphStack(string fontstack, string range, byte[] glyphRecords)
    {
        var name = Encoding.UTF8.GetBytes(fontstack);
        var rangeBytes = Encoding.ASCII.GetBytes(range);
        var stackLength = 1 + VarintLength(name.Length) + name.Length
            + 1 + VarintLength(rangeBytes.Length) + rangeBytes.Length
            + glyphRecords.Length;

        var buffer = new byte[1 + VarintLength(stackLength) + stackLength];
        var offset = 0;
        buffer[offset++] = StacksFieldKey;
        WriteVarint(buffer, ref offset, stackLength);
        buffer[offset++] = NameFieldKey;
        WriteVarint(buffer, ref offset, name.Length);
        name.CopyTo(buffer, offset);
        offset += name.Length;
        buffer[offset++] = RangeFieldKey;
        WriteVarint(buffer, ref offset, rangeBytes.Length);
        rangeBytes.CopyTo(buffer, offset);
        offset += rangeBytes.Length;
        glyphRecords.CopyTo(buffer, offset);
        return buffer;
    }

    private static byte[] LoadGlyphRecords(string resourceName)
    {
        using var stream = typeof(BundledGlyphs).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Glyph resource '{resourceName}' is not embedded.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var payload = memory.ToArray();

        var offset = 0;
        if (ReadVarint(payload, ref offset) != StacksFieldKey)
        {
            throw new InvalidDataException($"Glyph resource '{resourceName}' does not start with a fontstack.");
        }

        var stackEnd = checked((int)ReadVarint(payload, ref offset) + offset);
        using var records = new MemoryStream();
        while (offset < stackEnd)
        {
            var fieldStart = offset;
            var key = ReadVarint(payload, ref offset);
            if ((key & 7) != 2)
            {
                throw new InvalidDataException($"Glyph resource '{resourceName}' has an unexpected fontstack field.");
            }

            var length = checked((int)ReadVarint(payload, ref offset));
            offset += length;
            if (key >> 3 == GlyphsFieldNumber)
            {
                records.Write(payload, fieldStart, offset - fieldStart);
            }
        }

        return records.ToArray();
    }

    private static ulong ReadVarint(byte[] payload, ref int offset)
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var current = payload[offset++];
            value |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return value;
            }
        }
    }

    private static void WriteVarint(byte[] buffer, ref int offset, int value)
    {
        var remaining = (uint)value;
        while (remaining >= 0x80)
        {
            buffer[offset++] = (byte)(remaining | 0x80);
            remaining >>= 7;
        }

        buffer[offset++] = (byte)remaining;
    }

    private static int VarintLength(int value)
    {
        var length = 1;
        for (var remaining = (uint)value; remaining >= 0x80; remaining >>= 7)
        {
            length++;
        }

        return length;
    }
}
