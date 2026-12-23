// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Cog;

public sealed partial class CogWarpedTileReaderTests
{
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_WarpedFallbackExceedsAdmissionBudget_DeniesBeforeRangeRead()
    {
        var tile = Enumerable.Repeat((byte)180, 256 * 256).ToArray();
        var registration = NewGeographicRegistration(tile);
        var rangeReader = new InMemoryRangeReader(tile);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var resolver = NewWarpedResolver(rangeReader, cache, new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions { MaxOutputCells = 64 }));
        SeedMetadataCache(cache, registration);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(0, 0, 0),
            OutputFormat = CogTileOutputFormat.Png,
        });

        outcome.Tile.Should().BeNull();
        outcome.AdmissionDenial.Should().NotBeNull();
        rangeReader.ReadCount.Should().Be(0);
    }

    [UnitTest]
    public async Task ResolveStandaloneTileAsync_GeographicCogWithWarpedReader_ServesWarpedPng()
    {
        var tile = Enumerable.Repeat((byte)180, 256 * 256).ToArray();
        var registration = NewGeographicRegistration(tile);
        var rangeReader = new InMemoryRangeReader(tile);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var resolver = NewWarpedResolver(rangeReader, cache, admissionPolicy: null);
        SeedMetadataCache(cache, registration);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(0, 0, 0),
            OutputFormat = CogTileOutputFormat.Png,
        });

        outcome.SupportFailure.Should().BeNull();
        outcome.Tile.Should().NotBeNull();
        outcome.Tile!.Value.ContentType.Should().Be("image/png");
        outcome.Tile.Value.Data.AsSpan(0, 4).ToArray().Should().Equal(0x89, 0x50, 0x4E, 0x47);
    }

    [UnitTest]
    public async Task ReadTileAsync_PositiveBufferPixels_SamplesActualNeighborOutsideTile()
    {
        var tile0 = Enumerable.Repeat((byte)77, 256 * 256).ToArray();
        var tile1 = Enumerable.Repeat((byte)10, 256 * 256).ToArray();
        var combined = tile0.Concat(tile1).ToArray();
        var bounds = TileMath.GetTileBounds(1, 0, 1);
        var resX = (bounds.XMax - bounds.XMin) / 256.0;
        var baseReg = NewGeographicRegistration(combined);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with
            {
                Width = 512,
                Height = 256,
                Srid = 3857,
                Extent = new RasterExtent { XMin = bounds.XMin - (256.0 * resX), YMin = bounds.YMin, XMax = bounds.XMax, YMax = bounds.YMax },
                OverviewLevels = [new CogOverviewLevel(0, 512, 256, 0, [0, tile0.Length], [tile0.Length, tile1.Length])],
            },
        };
        var windowReq = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 1, TileRow = 0, TileCol = 1 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
            BufferPixels = 2,
        };

        var block = await ReadBlockAsync(NewReader(combined), registration, windowReq);

        block.Should().NotBeNull();
        block!.Width.Should().Be(260);
        var leftBufferIndex = (10 * 260) + 0;
        block.Mask[leftBufferIndex].Should().Be(255);
        block.Bands[0][leftBufferIndex].Should().Be(77);
    }

    [UnitTest]
    public async Task ReadTileAsync_NonMultipleOverviewDimensions_ExcludesEdgeTilePadding()
    {
        var tile0 = Enumerable.Repeat((byte)100, 256 * 256).ToArray();
        var tile1 = Enumerable.Repeat((byte)222, 256 * 256).ToArray();
        var combined = tile0.Concat(tile1).ToArray();
        var baseReg = NewGeographicRegistration(combined);
        var bounds = TileMath.GetTileBounds(0, 0, 0);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with
            {
                Width = 300,
                Height = 256,
                Srid = 3857,
                Extent = new RasterExtent { XMin = bounds.XMin, YMin = bounds.YMin, XMax = bounds.XMin + ((bounds.XMax - bounds.XMin) * (300.0 / 512.0)), YMax = bounds.YMax },
                OverviewLevels = [new CogOverviewLevel(0, 300, 256, 0, [0, tile0.Length], [tile0.Length, tile1.Length])],
            },
        };
        var block = await ReadBlockAsync(NewReader(combined), registration, NewTileRequest(0, RasterResampling.Nearest));

        block.Should().NotBeNull();
        block!.Mask[200].Should().Be(0);
        block.Mask[50].Should().Be(255);
    }

    [UnitTest]
    public async Task ReadTileAsync_RgbWithZeroNoData_PreservesNonAllZeroPixels()
    {
        var tile = new byte[256 * 256 * 3];
        for (var i = 0; i < 256 * 256; i++)
        {
            tile[(i * 3) + 1] = 100;
            tile[(i * 3) + 2] = 200;
        }

        var baseReg = NewGeographicRegistration(tile);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with
            {
                BandCount = 3,
                PhotometricInterpretation = 2,
                NoData = "0",
                OverviewLevels = [new CogOverviewLevel(0, 256, 256, 0, [0], [tile.Length])],
            },
        };

        var block = await ReadBlockAsync(NewReader(tile), registration, NewTileRequest(0, RasterResampling.Nearest));

        block.Should().NotBeNull();
        block!.Bands.Should().HaveCount(3);
        block.Mask[0].Should().Be(255);
        block.Bands[0][0].Should().Be(0);
        block.Bands[1][0].Should().Be(100);
        block.Bands[2][0].Should().Be(200);
    }

    [UnitTest]
    public void Encode_WhiteIsZeroGrayscale_InvertsWithoutMutatingBlock()
    {
        var block = new RasterBlock
        {
            Width = 2,
            Height = 1,
            Bands = [[0, 255]],
            Mask = [255, 255],
            SourceSampleType = RasterSampleType.Unsigned8,
            BandNames = ["b1"],
        };
        var metadata = NewGeographicRegistration([]).Metadata! with { PhotometricInterpretation = 0 };

        var png = EncodePng(block, metadata);

        using var bitmap = SKBitmap.Decode(png);
        bitmap.GetPixel(0, 0).Red.Should().Be(255);
        bitmap.GetPixel(1, 0).Red.Should().Be(0);
        block.Bands[0][0].Should().Be(0);
        block.Bands[0][1].Should().Be(255);
    }

    [UnitTest]
    public async Task ReadTileAsync_Signed16Metadata_ReportsSigned16SampleType()
    {
        var tile = new byte[256 * 256 * 2];
        for (var i = 0; i < 256 * 256; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(tile.AsSpan(i * 2, 2), -1234);
        }

        var baseReg = NewGeographicRegistration(tile);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with
            {
                PixelType = "int16",
                BitsPerSample = 16,
                OverviewLevels = [new CogOverviewLevel(0, 256, 256, 0, [0], [tile.Length])],
            },
        };

        var block = await ReadBlockAsync(NewReader(tile), registration, NewTileRequest(0, RasterResampling.Nearest));

        block.Should().NotBeNull();
        block!.SourceSampleType.Should().Be(RasterSampleType.Signed16);
        block.Bands[0][0].Should().Be(-1234);
    }

    // protects=float32 nodata is transparent whatever its decimal text; fails_when=it is compared at a precision the
    // samples do not have; no_claim=nodata that differs per band.
    [UnitTest]
    public async Task ReadTileAsync_Float32NoDataWithoutExactBinaryForm_MasksTheNoDataSamples()
    {
        var tile = new byte[256 * 256 * 4];
        for (var i = 0; i < 256 * 256; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(tile.AsSpan(i * 4, 4), i % 256 < 128 ? -9999.9f : 2.5f);
        }

        var baseReg = NewGeographicRegistration(tile);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with
            {
                PixelType = "float32",
                BitsPerSample = 32,
                NoData = "-9999.9",
                OverviewLevels = [new CogOverviewLevel(0, 256, 256, 0, [0], [tile.Length])],
            },
        };

        var block = await ReadBlockAsync(NewReader(tile), registration, NewTileRequest(0, RasterResampling.Nearest));

        var row = 128 * 256;
        (block!.Mask[row + 10], block.Mask[row + 200]).Should().Be(((byte)0, (byte)255));
    }

    [UnitTest]
    public async Task ReadTileAsync_NearestSampleOnTileBoundary_FetchesNextTileColumn()
    {
        var tile0 = Enumerable.Repeat((byte)10, 256 * 256).ToArray();
        var tile1 = Enumerable.Repeat((byte)200, 256 * 256).ToArray();
        var combined = tile0.Concat(tile1).ToArray();
        var bounds = TileMath.GetTileBounds(0, 0, 0);
        var resX = (bounds.XMax - bounds.XMin) / 256.0;
        var baseReg = NewGeographicRegistration(combined);
        var originX = bounds.XMin + (0.5 * resX);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with
            {
                Width = 512,
                Height = 256,
                Srid = 3857,
                Extent = new RasterExtent { XMin = originX, YMin = bounds.YMin, XMax = originX + (512.0 * resX), YMax = bounds.YMax },
                OverviewLevels = [new CogOverviewLevel(0, 512, 256, 0, [0, tile0.Length], [tile0.Length, tile1.Length])],
            },
        };
        var windowReq = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 0, TileRow = 0, TileCol = 0 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
            BufferPixels = 1,
        };

        var block = await ReadBlockAsync(NewReader(combined), registration, windowReq);

        block.Should().NotBeNull();
        var rightBufferIndex = (10 * 258) + 257;
        block!.Mask[rightBufferIndex].Should().Be(255);
        block.Bands[0][rightBufferIndex].Should().Be(200);
    }

    [UnitTest]
    public async Task ReadTileAsync_AbbreviatedJpegWithoutTables_ReturnsNullInsteadOfCorruptSamples()
    {
        var abbreviated = new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x08, 0x08, 0x01, 0x00, 0x01, 0x00, 0xFF, 0xD9 };
        var baseReg = NewGeographicRegistration(abbreviated);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with
            {
                Compression = "JPEG",
                OverviewLevels = [new CogOverviewLevel(0, 256, 256, 0, [0], [abbreviated.Length])],
            },
        };

        var block = await ReadBlockAsync(NewReader(abbreviated), registration, NewTileRequest(0, RasterResampling.Nearest));

        block.Should().BeNull();
    }

    [UnitTest]
    public async Task ReadTileAsync_OutOfRangeBandIndex_ThrowsArgumentException()
    {
        var tile = new byte[256 * 256 * 3];
        var baseReg = NewGeographicRegistration(tile);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with
            {
                BandCount = 3,
                PhotometricInterpretation = 2,
                OverviewLevels = [new CogOverviewLevel(0, 256, 256, 0, [0], [tile.Length])],
            },
        };
        var request = NewTileRequest(0, RasterResampling.Nearest) with { BandIndexes = [3, 4, 1] };

        var act = () => ReadBlockAsync(NewReader(tile), registration, request);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*band index 4*");
    }

    private static CogWarpedTileReader NewReader(byte[] data)
    {
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        return new CogWarpedTileReader([new InMemoryRangeReader(data)], registry, new CogControlGridTransformer(null, cache), Options.Create(new RasterDynamicTilingOptions()));
    }

    private static CogTileResolver NewWarpedResolver(ICloudRangeReader rangeReader, IMemoryCache cache, IRasterAdmissionPolicy? admissionPolicy)
    {
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var warpedReader = new CogWarpedTileReader([rangeReader], registry, new CogControlGridTransformer(null, cache), Options.Create(new RasterDynamicTilingOptions()));
        return new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [rangeReader],
            MetadataReader = Substitute.For<ICogMetadataReader>(),
            CogStore = Substitute.For<ICogStore>(),
            Cache = cache,
            Logger = NullLogger<CogTileResolver>.Instance,
            AdmissionPolicy = admissionPolicy,
            WarpedReader = warpedReader,
            TileMatrixSets = registry,
        });
    }

    private static void SeedMetadataCache(IMemoryCache cache, CogRegistration registration)
    {
        var cachedType = typeof(CogTileResolver).GetNestedType("CachedCogMetadata", System.Reflection.BindingFlags.NonPublic)!;
        var entry = Activator.CreateInstance(cachedType, registration.Metadata!, registration.ObjectETag!, 65536L)!;
        cache.Set(CogTileResolver.MetadataCacheKey(registration.Id), entry, new MemoryCacheEntryOptions { Size = 1 });
    }

    private static RasterWindowRequest NewTileRequest(int z, RasterResampling resampling) => new()
    {
        Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = z, TileRow = 0, TileCol = 0 },
        TileSize = 256,
        Resampling = resampling,
    };

    private static async Task<RasterBlock?> ReadBlockAsync(CogWarpedTileReader reader, CogRegistration registration, RasterWindowRequest window)
    {
        var result = await reader.ReadTileAsync(
            new WarpedTileReadRequest { Registration = registration, Window = window }, CancellationToken.None);
        result.Failure.Should().BeNull();
        return result.Block;
    }

    private static byte[] EncodePng(RasterBlock block, CogMetadata metadata)
        => CogWarpedTileEncoder.Encode(block, metadata, (CogTileOutputFormat.Png, default))!.Value.Data;
}
