// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class RasterFileAlphaTests
{
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(2, false, false)]
    [InlineData(4, true, false)]
    [InlineData(6, false, true)]
    public void BandIsAlpha_Png_FollowsTheHeaderColorType(byte colorType, bool secondBand, bool fourthBand)
    {
        byte[] png =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13,
            (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, colorType,
        ];

        RasterFileAlpha.SecondBandIsAlpha(png).Should().Be(secondBand);
        RasterFileAlpha.FourthBandIsAlpha(png).Should().Be(fourthBand);
    }

    [Theory]
    [InlineData(4, 0, false)]
    [InlineData(4, 1, true)]
    [InlineData(4, 2, true)]
    [InlineData(5, 2, false)]
    public void FourthBandIsAlpha_Tiff_FollowsTheExtraSampleOfFour(ushort samples, ushort extraSample, bool expected)
    {
        RasterFileAlpha.FourthBandIsAlpha(TiffHeader(samples, extraSample, littleEndian: true)).Should().Be(expected);
        RasterFileAlpha.FourthBandIsAlpha(TiffHeader(samples, extraSample, littleEndian: false)).Should().Be(expected);
    }

    [Fact]
    public void FourthBandIsAlpha_WithoutADeclaration_IsFalse()
    {
        RasterFileAlpha.FourthBandIsAlpha(RasterImportDimensionsTests.ClassicTiffHeader(width: 8, height: 8)).Should().BeFalse();
        RasterFileAlpha.FourthBandIsAlpha([0xFF, 0xD8, 0xFF]).Should().BeFalse();
    }

    private static byte[] TiffHeader(ushort samplesPerPixel, ushort extraSample, bool littleEndian)
    {
        var tiff = new byte[8 + 2 + (2 * 12) + 4];
        (littleEndian ? "II"u8 : "MM"u8).CopyTo(tiff);
        WriteShort(2, 42);
        WriteShort(littleEndian ? 4 : 6, 8);
        WriteShort(8, 2);
        WriteShortEntry(10, tag: 277, samplesPerPixel);
        WriteShortEntry(22, tag: 338, extraSample);
        return tiff;

        void WriteShortEntry(int offset, ushort tag, ushort value)
        {
            WriteShort(offset, tag);
            WriteShort(offset + 2, 3);
            WriteShort(littleEndian ? offset + 4 : offset + 6, 1);
            WriteShort(offset + 8, value);
        }

        void WriteShort(int offset, ushort value)
        {
            if (littleEndian)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(offset), value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(offset), value);
            }
        }
    }
}
