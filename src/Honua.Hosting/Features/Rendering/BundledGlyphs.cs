// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Signed-distance-field glyph ranges rendered from one bundled sans-serif face (Glyphs folder).

using System.Collections.Frozen;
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
    internal static byte[]? FindGlyphPbf(string fontstack, string range)
        => IsServedFontStack(fontstack) && GlyphRecordsByRange.TryGetValue(range, out var glyphRecords)
            ? EncodeGlyphStack(fontstack, range, glyphRecords.Value)
            : null;

    // Answers every fontstack with the bundled face, and a range the face does not cover with an empty stack:
    // a renderer drops the whole tile, not only the label, when a glyph request fails.
    internal static byte[]? FindSubstituteGlyphPbf(string fontstack, string range)
    {
        if (string.IsNullOrWhiteSpace(fontstack) || fontstack.Length > MaxFontStackLength || !IsGlyphRange(range))
        {
            return null;
        }

        var glyphRecords = GlyphRecordsByRange.TryGetValue(range, out var bundled) ? bundled.Value : [];
        return EncodeGlyphStack(fontstack, range, glyphRecords);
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
        using var stack = new MemoryStream();
        using var stackWriter = new BinaryWriter(stack);
        WriteField(stackWriter, NameFieldKey, Encoding.UTF8.GetBytes(fontstack));
        WriteField(stackWriter, RangeFieldKey, Encoding.ASCII.GetBytes(range));
        stackWriter.Write(glyphRecords);

        using var glyphs = new MemoryStream();
        using var glyphsWriter = new BinaryWriter(glyphs);
        WriteField(glyphsWriter, StacksFieldKey, stack.ToArray());
        return glyphs.ToArray();
    }

    // The writer's 7-bit encoded integer is the protobuf varint.
    private static void WriteField(BinaryWriter writer, byte fieldKey, byte[] content)
    {
        writer.Write(fieldKey);
        writer.Write7BitEncodedInt(content.Length);
        writer.Write(content);
    }

    private static byte[] LoadGlyphRecords(string resourceName)
    {
        using var resource = typeof(BundledGlyphs).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Glyph resource '{resourceName}' is not embedded.");
        using var reader = new BinaryReader(resource);
        if (reader.Read7BitEncodedInt() != StacksFieldKey)
        {
            throw new InvalidDataException($"Glyph resource '{resourceName}' does not start with a fontstack.");
        }

        using var stack = new MemoryStream(ReadContent(reader));
        using var stackReader = new BinaryReader(stack);
        using var records = new MemoryStream();
        using var recordsWriter = new BinaryWriter(records);
        while (stack.Position < stack.Length)
        {
            var key = stackReader.Read7BitEncodedInt();
            if ((key & 7) != 2)
            {
                throw new InvalidDataException($"Glyph resource '{resourceName}' has an unexpected fontstack field.");
            }

            var content = ReadContent(stackReader);
            if (key >> 3 == GlyphsFieldNumber)
            {
                WriteField(recordsWriter, checked((byte)key), content);
            }
        }

        return records.ToArray();
    }

    // Throws when the declared length is negative or runs past the end of the payload.
    private static byte[] ReadContent(BinaryReader reader)
    {
        var content = new byte[reader.Read7BitEncodedInt()];
        reader.BaseStream.ReadExactly(content);
        return content;
    }
}
