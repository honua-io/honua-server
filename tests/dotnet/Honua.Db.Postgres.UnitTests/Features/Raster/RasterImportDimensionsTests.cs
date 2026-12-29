// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class RasterImportDimensionsTests
{
    [Fact]
    public void Read_ClassicTiff_ReturnsDeclaredSize()
        => RasterImportDimensions.Read(ClassicTiffHeader(width: 8192, height: 4096), SupportedRasterFormat.GeoTiff)
            .Should().Be(new RasterImportDimensions.PixelSize(8192, 4096));

    [Fact]
    public void Read_PngHeader_ReturnsDeclaredSize()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0x10, 0, 0, 0, 0x08, 0];

        RasterImportDimensions.Read(png, SupportedRasterFormat.PngWorldFile)
            .Should().Be(new RasterImportDimensions.PixelSize(4096, 2048));
    }

    [Fact]
    public void Read_JpegAfterApplicationSegment_ReturnsStartOfFrameSize()
    {
        byte[] jpeg =
        [
            0xFF, 0xD8,
            0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00,
            0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x03, 0x00, 0x05, 0x00, 0x01, 0x01, 0x11, 0x00,
        ];

        RasterImportDimensions.Read(jpeg, SupportedRasterFormat.JpegWorldFile)
            .Should().Be(new RasterImportDimensions.PixelSize(1280, 768));
    }

    [Fact]
    public void FindRefusal_AtTheCeiling_Admits()
        => RasterImportDimensions.FindRefusal(ClassicTiffHeader(width: 4096, height: 4096), SupportedRasterFormat.GeoTiff)
            .Should().BeNull();

    [Fact]
    public void FindRefusal_PngOverflowingLong_Refuses()
    {
        byte[] png =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
            0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF
        ];

        RasterImportDimensions.FindRefusal(png, SupportedRasterFormat.PngWorldFile).Should().NotBeNull();
    }

    [Fact]
    public void FindRefusal_JpegWithStandaloneMarkerBeforeStartOfFrame_RefusesOversized()
    {
        byte[] jpeg =
        [
            0xFF, 0xD8,
            0xFF, 0x01,
            0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x20, 0x00, 0x20, 0x00, 0x01, 0x01, 0x11, 0x00,
        ];

        RasterImportDimensions.FindRefusal(jpeg, SupportedRasterFormat.JpegWorldFile).Should().NotBeNull();
    }

    [Fact]
    public void FindRefusal_JpegWithShortSegmentLength_Refuses()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x01, 0x00, 0x00];

        RasterImportDimensions.FindRefusal(jpeg, SupportedRasterFormat.JpegWorldFile).Should().NotBeNull();
    }

    [Fact]
    public void FindRefusal_TiffWithoutDimensionTags_LeavesTheFileToPostgis()
        => RasterImportDimensions.FindRefusal([0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], SupportedRasterFormat.GeoTiff)
            .Should().BeNull();

    internal static byte[] ClassicTiffHeader(uint width, uint height)
    {
        var tiff = new byte[8 + 2 + (2 * 12) + 4];
        "II"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 2);
        WriteLongEntry(tiff.AsSpan(10), tag: 256, width);
        WriteLongEntry(tiff.AsSpan(22), tag: 257, height);
        return tiff;
    }

    private static void WriteLongEntry(Span<byte> entry, ushort tag, uint value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(entry, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], 4);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], value);
    }
}
