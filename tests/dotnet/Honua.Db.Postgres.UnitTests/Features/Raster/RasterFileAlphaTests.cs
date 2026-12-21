// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class RasterFileAlphaTests
{
    private const byte PngGrayAlpha = 4;
    private const byte PngRgbAlpha = 6;

    private static readonly TiffByteOrder[] TiffByteOrders =
    [
        new("II", BinaryPrimitives.WriteUInt16LittleEndian, LowShortOfLong: 0),
        new("MM", BinaryPrimitives.WriteUInt16BigEndian, LowShortOfLong: 2),
    ];

    private delegate void ShortWriter(Span<byte> destination, ushort value);

    [Fact]
    public void SecondBandIsAlpha_GrayAlphaPng_IsTrue()
        => RasterFileAlpha.SecondBandIsAlpha(PngHeader(PngGrayAlpha)).Should().BeTrue();

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(PngRgbAlpha)]
    public void SecondBandIsAlpha_PngOfAnotherColorType_IsFalse(byte colorType)
        => RasterFileAlpha.SecondBandIsAlpha(PngHeader(colorType)).Should().BeFalse();

    [Fact]
    public void FourthBandIsAlpha_RgbAlphaPng_IsTrue()
        => RasterFileAlpha.FourthBandIsAlpha(PngHeader(PngRgbAlpha)).Should().BeTrue();

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(PngGrayAlpha)]
    public void FourthBandIsAlpha_PngOfAnotherColorType_IsFalse(byte colorType)
        => RasterFileAlpha.FourthBandIsAlpha(PngHeader(colorType)).Should().BeFalse();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FourthBandIsAlpha_FourSampleTiffWithAlphaExtraSample_IsTrue(ushort extraSample)
        => FourthBandIsAlphaInEveryByteOrder(samplesPerPixel: 4, extraSample).Should().AllBeEquivalentTo(true);

    [Theory]
    [InlineData(4, 0)]
    [InlineData(5, 2)]
    public void FourthBandIsAlpha_TiffWithoutAFourthAlphaSample_IsFalse(ushort samplesPerPixel, ushort extraSample)
        => FourthBandIsAlphaInEveryByteOrder(samplesPerPixel, extraSample).Should().AllBeEquivalentTo(false);

    [Fact]
    public void FourthBandIsAlpha_WithoutADeclaration_IsFalse()
    {
        RasterFileAlpha.FourthBandIsAlpha(RasterImportDimensionsTests.ClassicTiffHeader(width: 8, height: 8)).Should().BeFalse();
        RasterFileAlpha.FourthBandIsAlpha([0xFF, 0xD8, 0xFF]).Should().BeFalse();
    }

    private static byte[] PngHeader(byte colorType)
        =>
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13,
            (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, colorType,
        ];

    private static bool[] FourthBandIsAlphaInEveryByteOrder(ushort samplesPerPixel, ushort extraSample)
        => [.. TiffByteOrders.Select(order => RasterFileAlpha.FourthBandIsAlpha(TiffHeader(order, samplesPerPixel, extraSample)))];

    private static byte[] TiffHeader(TiffByteOrder order, ushort samplesPerPixel, ushort extraSample)
    {
        var tiff = new byte[8 + 2 + (2 * 12) + 4];
        Encoding.ASCII.GetBytes(order.Marker).CopyTo(tiff, 0);
        WriteShort(2, 42);
        WriteShort(4 + order.LowShortOfLong, 8);
        WriteShort(8, 2);
        WriteShortEntry(10, tag: 277, samplesPerPixel);
        WriteShortEntry(22, tag: 338, extraSample);
        return tiff;

        void WriteShortEntry(int offset, ushort tag, ushort value)
        {
            WriteShort(offset, tag);
            WriteShort(offset + 2, 3);
            WriteShort(offset + 4 + order.LowShortOfLong, 1);
            WriteShort(offset + 8, value);
        }

        void WriteShort(int offset, ushort value) => order.WriteShort(tiff.AsSpan(offset), value);
    }

    // A SHORT inside a four-byte field sits at its low-order end, which starts later in big-endian files.
    private sealed record TiffByteOrder(string Marker, ShortWriter WriteShort, int LowShortOfLong);
}
