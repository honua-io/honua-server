// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public sealed class BundledGlyphsTests
{
    [UnitTheory]
    [InlineData("Arial Regular")]
    [InlineData("Arial Unicode MS Bold")]
    [InlineData("Open Sans Semibold")]
    [InlineData("Noto Sans Italic")]
    [InlineData("Honua Default")]
    [InlineData("DejaVu Sans Book")]
    [InlineData("sans-serif")]
    [InlineData("Unknown Face Regular, Roboto Medium")]
    public void Issue5535_SansSerifFontstack_IsServed(string fontstack)
        => BundledGlyphs.IsServedFontStack(fontstack).Should().BeTrue();

    [UnitTheory]
    [InlineData("")]
    [InlineData(" , ")]
    [InlineData("Unknown Face Regular")]
    [InlineData("Arialish Regular")]
    [InlineData("Times New Roman Regular")]
    public void Issue5535_UnknownFontstack_IsNotServed(string fontstack)
    {
        BundledGlyphs.IsServedFontStack(fontstack).Should().BeFalse();
        BundledGlyphs.TryGetGlyphPbf(fontstack, "0-255", out var glyphPbf).Should().BeFalse();
        glyphPbf.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("1024-1279")]
    [InlineData("99-1234")]
    [InlineData("0-255.pbf")]
    public void Issue5535_UnbundledRange_IsNotServed(string range)
        => BundledGlyphs.TryGetGlyphPbf("Arial Regular", range, out _).Should().BeFalse();

    [UnitTheory]
    [InlineData("Times New Roman", "0-255")]
    [InlineData("Arial Regular", "1024-1279")]
    [InlineData("Avenir Next LT Pro Demi", "65280-65535")]
    public void SubstituteGlyphs_AnyFontstackAndRange_NameTheRequestedStack(string fontstack, string range)
    {
        BundledGlyphs.TryGetSubstituteGlyphPbf(fontstack, range, out var glyphPbf).Should().BeTrue();

        Encoding.UTF8.GetString(glyphPbf!).Should().Contain(fontstack).And.Contain(range);
    }

    [UnitTest]
    public void SubstituteGlyphs_UnknownFontstack_CarriesTheBundledGlyphs()
    {
        BundledGlyphs.TryGetSubstituteGlyphPbf("Times New Roman", "0-255", out var glyphPbf).Should().BeTrue();

        ReadGlyphMetrics(glyphPbf!, 'H').Width.Should().BePositive();
    }

    [UnitTheory]
    [InlineData("Arial", "0-256")]
    [InlineData("Arial", "1-256")]
    [InlineData("Arial", "00-255")]
    [InlineData("Arial", "65536-65791")]
    [InlineData("Arial", "-255")]
    [InlineData("Arial", "latin")]
    [InlineData(" ", "0-255")]
    public void SubstituteGlyphs_MalformedRequest_IsNotServed(string fontstack, string range)
        => BundledGlyphs.TryGetSubstituteGlyphPbf(fontstack, range, out _).Should().BeFalse();

    [UnitTest]
    public void SubstituteGlyphs_OverlongFontstack_IsNotServed()
        => BundledGlyphs.TryGetSubstituteGlyphPbf(new string('a', 1025), "0-255", out _).Should().BeFalse();

    [UnitTest]
    public void Issue5535_GlyphPbf_CarriesTheRequestedFontstackAndEveryPrintableLatin1Glyph()
    {
        BundledGlyphs.TryGetGlyphPbf("Arial Regular", "0-255", out var glyphPbf).Should().BeTrue();

        var payload = glyphPbf!;
        var offset = 0;
        ReadVarint(payload, ref offset).Should().Be(0x0A, "the payload is a single fontstack message");
        var stackEnd = (int)ReadVarint(payload, ref offset) + offset;
        stackEnd.Should().Be(payload.Length);

        string? name = null;
        string? range = null;
        var glyphIds = new List<int>();
        while (offset < stackEnd)
        {
            var key = ReadVarint(payload, ref offset);
            var length = (int)ReadVarint(payload, ref offset);
            var value = payload.AsSpan(offset, length);
            offset += length;
            switch (key)
            {
                case 0x0A:
                    name = Encoding.UTF8.GetString(value);
                    break;
                case 0x12:
                    range = Encoding.UTF8.GetString(value);
                    break;
                case 0x1A:
                    var glyphOffset = 0;
                    var glyph = value.ToArray();
                    ReadVarint(glyph, ref glyphOffset).Should().Be(0x08, "a glyph starts with its id");
                    glyphIds.Add((int)ReadVarint(glyph, ref glyphOffset));
                    break;
                default:
                    throw new InvalidDataException($"Unexpected fontstack field key {key}.");
            }
        }

        if (name is null || range is null)
        {
            throw new InvalidOperationException("font stack name and range were not decoded");
        }

        name.Should().Be("Arial Regular");
        range.Should().Be("0-255");
        var printable = Enumerable.Range(0x20, 0x7F - 0x20).Concat(Enumerable.Range(0xA0, 0x100 - 0xA0));
        glyphIds.Should().BeEquivalentTo(printable);
    }

    // Place names and labels outside Latin-1: Polish, Romanian, a curly apostrophe, the euro sign.
    [UnitTheory]
    [InlineData("256-511", 0x0142)]
    [InlineData("512-767", 0x0219)]
    [InlineData("8192-8447", 0x2019)]
    [InlineData("8192-8447", 0x20AC)]
    public void ExtendedRange_IsServedWithInkedGlyphs(string range, int codepoint)
    {
        BundledGlyphs.TryGetGlyphPbf("Open Sans Regular", range, out var glyphPbf).Should().BeTrue();

        ReadGlyphMetrics(glyphPbf!, codepoint).Width.Should().BePositive();
    }

    [UnitTest]
    public void ExtendedRange_LeavesOutCodepointsTheFaceDoesNotMap()
    {
        // U+2065 is unassigned: a glyph for it would be the face's missing-glyph box.
        BundledGlyphs.TryGetGlyphPbf("Arial Regular", "8192-8447", out var glyphPbf).Should().BeTrue();

        var read = () => ReadGlyphMetrics(glyphPbf!, 0x2065);

        read.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    public void Issue5535_GlyphTops_AreMeasuredFromTheRendererShapingBaseline()
    {
        // Renderers shape against a fixed 25 px baseline at a 24 px em, whatever the font's
        // ascender; a glyph that sits on the baseline ("H", "x") therefore has top = height - 25.
        BundledGlyphs.TryGetGlyphPbf("Arial Regular", "0-255", out var glyphPbf).Should().BeTrue();

        foreach (var codepoint in "Hx")
        {
            var (width, height, top) = ReadGlyphMetrics(glyphPbf!, codepoint);
            width.Should().BePositive();
            (top + 25).Should().Be(height, $"'{codepoint}' sits on the baseline");
        }
    }

    private static (int Width, int Height, int Top) ReadGlyphMetrics(byte[] payload, int codepoint)
    {
        var offset = 0;
        ReadVarint(payload, ref offset);
        var stackEnd = (int)ReadVarint(payload, ref offset) + offset;
        while (offset < stackEnd)
        {
            var key = ReadVarint(payload, ref offset);
            var length = (int)ReadVarint(payload, ref offset);
            var glyph = payload.AsSpan(offset, length).ToArray();
            offset += length;
            if (key != 0x1A)
            {
                continue;
            }

            int id = -1, width = 0, height = 0, top = 0;
            var glyphOffset = 0;
            while (glyphOffset < glyph.Length)
            {
                var glyphKey = ReadVarint(glyph, ref glyphOffset);
                if ((glyphKey & 7) == 2)
                {
                    var skip = (int)ReadVarint(glyph, ref glyphOffset);
                    glyphOffset += skip;
                    continue;
                }

                var value = ReadVarint(glyph, ref glyphOffset);
                switch (glyphKey >> 3)
                {
                    case 1: id = (int)value; break;
                    case 3: width = (int)value; break;
                    case 4: height = (int)value; break;
                    case 6: top = (int)(value >> 1) ^ -(int)(value & 1); break;
                }
            }

            if (id == codepoint)
            {
                return (width, height, top);
            }
        }

        throw new InvalidDataException($"Glyph {codepoint} is not in the payload.");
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
}
