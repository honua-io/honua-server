// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.ImageServer)]
public sealed class CogWarpedEmptyTileTests
{
    private static readonly CogMetadata UtmMetadata = new(
        Width: 256,
        Height: 256,
        BandCount: 1,
        PixelType: "uint8",
        Srid: 32633,
        Compression: "DEFLATE",
        TileWidth: 256,
        TileHeight: 256,
        OverviewLevels: [new(0, 256, 256, 0, [], [])],
        Extent: new RasterExtent { XMin = 500_000, YMin = 4_100_000, XMax = 510_000, YMax = 4_110_000, Srid = 32633 },
        BitsPerSample: 8,
        NoData: "0",
        PhotometricInterpretation: 1);

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_AllMaskedWarpedBlock_ReturnsNullWithoutReadFailure()
    {
        var result = await ResolveWithBlockAsync(CreateBlock(fillValue: 55, fillMask: 0, noData: null));

        result.Tile.Should().BeNull();
        result.ReadFailed.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_AllNoDataWarpedBlock_ReturnsNullWithoutReadFailure()
    {
        var result = await ResolveWithBlockAsync(CreateBlock(fillValue: 0, fillMask: 1, noData: 0));

        result.Tile.Should().BeNull();
        result.ReadFailed.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_WarpedBlockWithOneValidPixel_ReturnsTile()
    {
        var block = CreateBlock(fillValue: 0, fillMask: 0, noData: 0);
        block.Bands[0][0] = 42;
        block.Mask[0] = 1;

        var result = await ResolveWithBlockAsync(block);

        result.Tile.Should().NotBeNull();
        result.Tile!.Value.ContentType.Should().Be("image/png");
    }

    private static async Task<CogStandaloneTileOutcome> ResolveWithBlockAsync(RasterBlock block)
    {
        var (rangeReader, metadataReader, warpedReader) = CreateMocks(block);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [rangeReader],
            MetadataReader = metadataReader,
            CogStore = Substitute.For<ICogStore>(),
            Cache = cache,
            Logger = NullLogger<CogTileResolver>.Instance,
            WarpedReader = warpedReader,
        });

        var registration = new CogRegistration
        {
            Id = 1,
            LayerId = 1,
            Name = "utm",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "fixtures",
            ObjectKey = "utm.tif",
            Metadata = UtmMetadata,
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        return await resolver.ResolveStandaloneTileAsync(
            new CogStandaloneTileRequest { Registration = registration, Tile = new TileIndex(0, 0, 0), OutputFormat = CogTileOutputFormat.Png },
            CancellationToken.None);
    }

    private static (ICloudRangeReader RangeReader, ICogMetadataReader MetadataReader, ICogWarpedReader WarpedReader) CreateMocks(RasterBlock block)
    {
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.GetObjectMetadataAsync("fixtures", "utm.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { ETag = "etag-1", SizeBytes = 1024 });
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "fixtures", "utm.tif", Arg.Any<CancellationToken>())
            .Returns(UtmMetadata);
        return (rangeReader, metadataReader, new FixedWarpedReader(block));
    }

    private sealed class FixedWarpedReader(RasterBlock block) : ICogWarpedReader
    {
        public ValueTask<WarpedTileReadResult> ReadTileAsync(WarpedTileReadRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(new WarpedTileReadResult { Block = block });
    }

    private static RasterBlock CreateBlock(double fillValue, byte fillMask, double? noData)
    {
        var values = new double[256 * 256];
        var mask = new byte[256 * 256];
        Array.Fill(values, fillValue);
        Array.Fill(mask, fillMask);
        return new RasterBlock
        {
            Width = 256,
            Height = 256,
            Bands = [values],
            Mask = mask,
            SourceSampleType = RasterSampleType.Unsigned8,
            BandNames = ["Band_1"],
            NoData = noData,
        };
    }
}
