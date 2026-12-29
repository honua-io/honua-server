// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.Raster.CogParser;
using Xunit;

namespace Honua.Core.Tests.Features.Raster;

public sealed class PostgisRasterWkbEncoderTests
{
    public sealed class BandFormatCase
    {
        public required string PixelType { get; init; }
        public required int BitsPerSample { get; init; }
        public required string ExpectedPostgisName { get; init; }
        public required byte ExpectedWkbPixType { get; init; }
        public required int SampleBytes { get; init; }
        public override string ToString() => $"{PixelType}/{BitsPerSample}->{ExpectedPostgisName}";
    }

    public static TheoryData<BandFormatCase> SupportedBandFormats => new()
    {
        new BandFormatCase { PixelType = "int8", BitsPerSample = 8, ExpectedPostgisName = "8BSI", ExpectedWkbPixType = 3, SampleBytes = 1 },
        new BandFormatCase { PixelType = "uint8", BitsPerSample = 8, ExpectedPostgisName = "8BUI", ExpectedWkbPixType = 4, SampleBytes = 1 },
        new BandFormatCase { PixelType = "int16", BitsPerSample = 16, ExpectedPostgisName = "16BSI", ExpectedWkbPixType = 5, SampleBytes = 2 },
        new BandFormatCase { PixelType = "uint16", BitsPerSample = 16, ExpectedPostgisName = "16BUI", ExpectedWkbPixType = 6, SampleBytes = 2 },
        new BandFormatCase { PixelType = "int32", BitsPerSample = 32, ExpectedPostgisName = "32BSI", ExpectedWkbPixType = 7, SampleBytes = 4 },
        new BandFormatCase { PixelType = "uint32", BitsPerSample = 32, ExpectedPostgisName = "32BUI", ExpectedWkbPixType = 8, SampleBytes = 4 },
        new BandFormatCase { PixelType = "float32", BitsPerSample = 32, ExpectedPostgisName = "32BF", ExpectedWkbPixType = 10, SampleBytes = 4 },
        new BandFormatCase { PixelType = "float64", BitsPerSample = 64, ExpectedPostgisName = "64BF", ExpectedWkbPixType = 11, SampleBytes = 8 },
    };

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(SupportedBandFormats))]
    public void Encode_WritesCanonicalHeaderAndPixelTypeForEverySupportedBandFormat(BandFormatCase testCase)
    {
        PostgisRasterWkbEncoder.ToPostgisPixelType(testCase.PixelType, testCase.BitsPerSample)
            .Should().Be(testCase.ExpectedPostgisName);
        var wkb = PostgisRasterWkbEncoder.Encode(new PostgisRasterWkbTile
        {
            ActualWidth = 2,
            ActualHeight = 2,
            StoredTileWidth = 2,
            BandCount = 1,
            PixelType = testCase.PixelType,
            BitsPerSample = testCase.BitsPerSample,
            UpperLeftX = -122.5,
            UpperLeftY = 38.0,
            ScaleX = 0.01,
            ScaleY = -0.01,
            Srid = 4326,
            BandNoData = [-99d],
            ChunkyPixels = new byte[4 * testCase.SampleBytes],
        });

        wkb[0].Should().Be(1);
        BinaryPrimitives.ReadUInt16LittleEndian(wkb.AsSpan(3, 2)).Should().Be(1);
        BinaryPrimitives.ReadInt32LittleEndian(wkb.AsSpan(53, 4)).Should().Be(4326);
        BinaryPrimitives.ReadUInt16LittleEndian(wkb.AsSpan(57, 2)).Should().Be(2);
        BinaryPrimitives.ReadUInt16LittleEndian(wkb.AsSpan(59, 2)).Should().Be(2);
        wkb[61].Should().Be((byte)(testCase.ExpectedWkbPixType | 0x40));
        wkb.Length.Should().Be(61 + 1 + testCase.SampleBytes + (4 * testCase.SampleBytes));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Encode_ClipsEdgeTileFromChunkyMultiBandAndSwapsBigEndianSamples()
    {
        var wkb = PostgisRasterWkbEncoder.Encode(new PostgisRasterWkbTile
        {
            ActualWidth = 2,
            ActualHeight = 2,
            StoredTileWidth = 3,
            BandCount = 2,
            PixelType = "uint16",
            BitsPerSample = 16,
            UpperLeftX = 0,
            UpperLeftY = 2,
            ScaleX = 1,
            ScaleY = -1,
            Srid = 3857,
            BandNoData = [null, null],
            SourceIsLittleEndian = false,
            ChunkyPixels = BuildBigEndianChunkyEdgeTile(),
        });

        AssertUInt16BandPixels(wkb, offset: 61, [100, 300, 500, 700]);
        AssertUInt16BandPixels(wkb, offset: 72, [200, 400, 600, 800]);
    }

    private static byte[] BuildBigEndianChunkyEdgeTile()
    {
        var chunky = new byte[2 * 3 * 2 * 2];
        ushort[] samples = [100, 200, 300, 400, 0, 0, 500, 600, 700, 800, 0, 0];
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(chunky.AsSpan(i * 2, 2), samples[i]);
        }

        return chunky;
    }

    private static void AssertUInt16BandPixels(byte[] wkb, int offset, ushort[] expected)
    {
        wkb[offset].Should().Be(6);
        for (var i = 0; i < expected.Length; i++)
        {
            BinaryPrimitives.ReadUInt16LittleEndian(wkb.AsSpan(offset + 3 + (i * 2), 2)).Should().Be(expected[i]);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Encode_SupportsPlanarBandBuffersWithEdgeClipping()
    {
        var band1 = new byte[] { 10, 11, 99, 20, 21, 99 };
        var band2 = new byte[] { 30, 31, 99, 40, 41, 99 };
        var wkb = PostgisRasterWkbEncoder.Encode(new PostgisRasterWkbTile
        {
            ActualWidth = 2,
            ActualHeight = 2,
            StoredTileWidth = 3,
            BandCount = 2,
            PixelType = "uint8",
            BitsPerSample = 8,
            UpperLeftX = 0,
            UpperLeftY = 2,
            ScaleX = 1,
            ScaleY = -1,
            Srid = 4326,
            BandNoData = [0d, null],
            PlanarBands = [band1, band2],
        });

        wkb[61].Should().Be(4 | 0x40);
        wkb.AsSpan(63, 4).ToArray().Should().Equal(10, 11, 20, 21);
        wkb[67].Should().Be(4);
        wkb.AsSpan(69, 4).ToArray().Should().Equal(30, 31, 40, 41);
    }
}
