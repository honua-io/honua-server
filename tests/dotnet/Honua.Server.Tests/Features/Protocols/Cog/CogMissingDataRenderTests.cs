// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Cog;

// Files of one stored tile that covers the whole Web Mercator world; the left part of each has no data.
[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogMissingDataRenderTests : IDisposable
{
    private const int Size = 256;
    private const byte Value = 200;

    // No real tile starts at the beginning of its file.
    private const int HeaderBytes = 8;

    private readonly CogControlGridCache _grids = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose()
    {
        _grids.Dispose();
        _cache.Dispose();
    }

    // protects=missing data in one band never enters a calculation; fails_when=an enlarged tile adds the nodata code to the
    // other band; no_claim=how the reader blends the remaining samples.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_ExpressionOverMissingBand_LeavesThePixelTransparent()
    {
        const byte noData = 7;
        const byte complete = 100;
        var samples = new byte[Size * Size * 2];
        for (var pixel = 0; pixel < Size * Size; pixel++)
        {
            samples[pixel * 2] = pixel % Size < Size / 4 ? noData : Value;
            samples[(pixel * 2) + 1] = complete;
        }

        using var bitmap = await RenderAsync((samples, Describe(samples.Length, bandCount: 2) with { NoData = $"{noData}" }), new TileIndex(1, 0, 0), new()
        {
            ["expression"] = ["b1+b2"],
            ["rescale"] = [$"0,{Value + complete}"],
            ["resampling"] = ["bilinear"],
        });

        bitmap.Pixels.Should().Contain(static pixel => pixel.Alpha == 0).And.Contain(static pixel => pixel.Alpha == byte.MaxValue);
        bitmap.Pixels.Where(static pixel => pixel.Alpha != 0).Should().OnlyContain(static pixel => pixel.Red == byte.MaxValue);
    }

    // protects=pixels hidden by the mask of a file stay hidden when it is rendered; fails_when=a file on the map grid is drawn
    // without its mask; no_claim=masks of files that have to be reprojected.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_RenderedFileWithMask_HidesTheMaskedPixels()
    {
        var samples = Enumerable.Repeat(Value, Size * Size).ToArray();
        var mask = Enumerable.Range(0, Size * Size / 8).Select(static index => index % (Size / 8) < Size / 16 ? byte.MinValue : byte.MaxValue).ToArray();
        var metadata = Describe(samples.Length, bandCount: 1);
        var masked = metadata with
        {
            OverviewLevels = [metadata.OverviewLevels[0] with { Mask = new CogLevelMask([HeaderBytes + samples.Length], [mask.Length], "NONE") }],
        };

        using var bitmap = await RenderAsync(([.. samples, .. mask], masked), new TileIndex(0, 0, 0), new() { ["bands"] = ["1"] });

        bitmap.Pixels.Select(static pixel => pixel.Alpha).Should().Equal(
            Enumerable.Range(0, Size * Size).Select(static pixel => pixel % Size < Size / 2 ? byte.MinValue : byte.MaxValue));
    }

    private static CogMetadata Describe(int tileBytes, int bandCount) => new(
        Width: Size,
        Height: Size,
        BandCount: bandCount,
        PixelType: "uint8",
        Srid: 3857,
        Compression: "NONE",
        TileWidth: Size,
        TileHeight: Size,
        OverviewLevels: [new CogOverviewLevel(0, Size, Size, 0, [HeaderBytes], [tileBytes])],
        Extent: WorldExtent());

    private static RasterExtent WorldExtent()
    {
        var world = TileMath.GetTileBounds(0, 0, 0);
        return new RasterExtent { XMin = world.XMin, YMin = world.YMin, XMax = world.XMax, YMax = world.YMax, Srid = 3857 };
    }

    private async Task<SKBitmap> RenderAsync((byte[] Data, CogMetadata Metadata) file, TileIndex tile, Dictionary<string, IReadOnlyList<string>> parameters)
    {
        var reader = new CountingRangeReader([.. new byte[HeaderBytes], .. file.Data]);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(default!, default!, default!, default).ReturnsForAnyArgs(file.Metadata);
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var transformer = new CogControlGridTransformer(new Utm33TransformService(), _grids.Entries);
        var resolver = new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [reader],
            MetadataReader = metadataReader,
            CogStore = Substitute.For<ICogStore>(),
            Cache = _cache,
            Logger = NullLogger<CogTileResolver>.Instance,
            TileMatrixSets = registry,
            Footprints = transformer,
            WarpedReader = new CogWarpedTileReader([reader], registry, transformer, Options.Create(new RasterDynamicTilingOptions())),
        });

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = new CogRegistration
            {
                Id = 1,
                LayerId = 1,
                Name = "one-tile",
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "bucket",
                ObjectKey = "one-tile.tif",
                CreatedAt = DateTimeOffset.UnixEpoch,
            },
            Tile = tile,
            OutputFormat = CogTileOutputFormat.Png,
            RenderSpec = RasterRenderSpecQueryBinder.TryBind(parameters).Spec,
        });

        return SKBitmap.Decode(outcome.Tile!.Value.Data);
    }
}
