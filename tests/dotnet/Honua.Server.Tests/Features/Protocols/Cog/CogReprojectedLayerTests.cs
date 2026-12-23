// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Rasters.Warp;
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

[Protocol(TestProtocols.Cog)]
public sealed class CogReprojectedLayerTests : IDisposable
{
    private readonly CogControlGridCache _grids = new();
    private readonly MemoryCache _metadata = new(new MemoryCacheOptions());
    private readonly ICogStore _store = Substitute.For<ICogStore>();
    private ICogMetadataReader _metadataReader = new CogMetadataExtractor();

    public void Dispose()
    {
        _grids.Dispose();
        _metadata.Dispose();
    }

    // protects=a COG in another projection keeps serving once its metadata is cached; fails_when=its extent is compared
    // with Web Mercator bounds; no_claim=extents that change in object storage.
    [UnitTest]
    public async Task GetTileForLayerAsync_CachedUtmMetadata_StillServesTheTile()
    {
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);

        (await resolver.GetTileForLayerAsync(TileOverSource(12))).Result.Should().NotBeNull();
        (await resolver.GetTileForLayerAsync(TileOverSource(13))).Result.Should().NotBeNull();
    }

    // protects=one unusable file does not blank a layer that has a usable one; fails_when=the first refusal ends the
    // search or a refusal with no alternative is dropped; no_claim=compositing several files into one tile.
    [UnitTest]
    public async Task GetTileForLayerAsync_FirstCogHasNoOverview_UsesTheNextAndOtherwiseReportsTheRefusal()
    {
        var alone = await CreateResolverAsync(ReprojectedCogFixtures.NoOverviews);
        var refused = await alone.GetTileForLayerAsync(TileOverSource(8));
        var both = await CreateResolverAsync(ReprojectedCogFixtures.NoOverviews, ReprojectedCogFixtures.RgbUint16);
        var served = await both.GetTileForLayerAsync(TileOverSource(8));

        refused.Result.Should().BeNull();
        refused.Failure!.Reason.Should().Be(CogTileFailureReason.BudgetExceeded);
        served.Failure.Should().BeNull();
        served.Result!.Value.ContentType.Should().Be("image/png");
    }

    // protects=clients learn why a source cannot be drawn; fails_when=an unreadable source looks like a missing tile;
    // no_claim=sources refused at registration.
    [UnitTheory]
    [InlineData("LERC", "uint16", 16, CogTileFailureReason.UnsupportedCodec)]
    [InlineData("DEFLATE", "int64", 64, CogTileFailureReason.UnsupportedSampleType)]
    public async Task GetTileForLayerAsync_SourceNeitherPathCanDecode_ReportsWhy(
        string compression, string pixelType, int bits, CogTileFailureReason expected)
    {
        var (registration, _) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);
        _metadataReader = Substitute.For<ICogMetadataReader>();
        _metadataReader.ReadMetadataAsync(null!, null!, null!, default)
            .ReturnsForAnyArgs(registration.Metadata! with { Compression = compression, PixelType = pixelType, BitsPerSample = bits });
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);

        var lookup = await resolver.GetTileForLayerAsync(TileOverSource(12));

        lookup.Result.Should().BeNull();
        lookup.Failure!.Reason.Should().Be(expected);
        lookup.Failure.IsUnsupportedMedia.Should().BeTrue();
    }

    // protects=registration refuses files no tile can come from; fails_when=a striped or ungeoreferenced file is accepted
    // and then every tile is missing; no_claim=damage inside the image data.
    [UnitTheory]
    [InlineData(ReprojectedCogFixtures.Striped, "COG_UNTILED_SOURCE")]
    [InlineData(ReprojectedCogFixtures.ControlPointsOnly, "COG_NOT_GEOREFERENCED")]
    [InlineData(ReprojectedCogFixtures.MaskedSmallOverviewTiles, "COG_DIRECT_SERVE")]
    public async Task EvaluateSource_FileReadFromStorage_ReportsWhetherTilesCanBeServed(string file, string code)
    {
        var (registration, _) = await ReprojectedCogFixtures.OpenAsync(file);

        CogSupportMatrix.EvaluateSource(registration.Metadata!).Code.Should().Be(code);
    }

    // protects=what the server remembers of a file is enough to serve it; fails_when=tile sizes or masks are lost when the
    // tile index is stored and read back; no_claim=indexes written by earlier versions, which are read again from the file.
    [UnitTest]
    public async Task Serialize_LevelsWithMaskAndOwnTileSize_SurviveTheRoundTrip()
    {
        var (registration, _) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.MaskedSmallOverviewTiles);
        var levels = registration.Metadata!.OverviewLevels;

        var restored = CogIfdCacheSerializer.ToOverviewLevels(
            CogIfdCacheSerializer.DeserializeOrNull(CogIfdCacheSerializer.Serialize("etag", 1, levels))!);

        restored.Should().BeEquivalentTo(levels);
        restored.Should().OnlyContain(level => level.Mask != null);
        restored[1].TileWidth.Should().Be(128);
    }

    // protects=render parameters are never silently ignored; fails_when=a reprojected tile is served without the requested
    // rendering; no_claim=render parameters on tiles stored on the Web Mercator grid.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_RenderParametersOnReprojectedTile_AreRefused()
    {
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);
        var tile = TileOverSource(12);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = (await _store.ListByLayerAsync(1))[0],
            Tile = new TileIndex(tile.Level, tile.Col, tile.Row),
            OutputFormat = CogTileOutputFormat.Png,
            RenderSpec = new RasterRenderSpec { IsDefault = false, Rescale = [new RasterRescaleRange(0, 1000)] },
        });

        outcome.Tile.Should().BeNull();
        outcome.SupportFailure!.Code.Should().Be("COG_WARPED_RENDER_UNSUPPORTED");
    }

    // protects=nodata does not darken 16-bit imagery; fails_when=a masked code widens the display stretch or is drawn;
    // no_claim=the stretch of neighbouring tiles.
    [UnitTest]
    public void Encode_MaskedNoDataCode_IsTransparentAndOutsideTheStretch()
    {
        var block = new RasterBlock
        {
            Width = 3,
            Height = 1,
            Bands = [[65535, 1000, 2000]],
            Mask = [0, 255, 255],
            NoData = 65535,
            SourceSampleType = RasterSampleType.Unsigned16,
            BandNames = ["b1"],
        };
        var source = new CogMetadata(
            Width: 3,
            Height: 1,
            BandCount: 1,
            PixelType: "uint16",
            Srid: 32633,
            Compression: "NONE",
            TileWidth: 3,
            TileHeight: 1,
            OverviewLevels: [],
            Extent: default)
        {
            BitsPerSample = 16,
            PhotometricInterpretation = 1,
        };

        var png = CogWarpedTileEncoder.Encode(block, source, (CogTileOutputFormat.Png, default))!.Value.Data;

        using var bitmap = SKBitmap.Decode(png);
        bitmap.GetPixel(0, 0).Alpha.Should().Be(0);
        (bitmap.GetPixel(1, 0).Red, bitmap.GetPixel(2, 0).Red).Should().Be(((byte)0, (byte)255));
    }

    private async Task<CogTileResolver> CreateResolverAsync(params string[] files)
    {
        var readers = new Dictionary<string, CountingRangeReader>();
        var registrations = new List<CogRegistration>();
        foreach (var file in files)
        {
            var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(file);
            readers[file] = reader;
            registrations.Add(registration with { Id = file.Length });
        }

        _store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([.. registrations]);
        var ranges = new RoutingRangeReader(readers);
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        return new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [ranges],
            MetadataReader = _metadataReader,
            CogStore = _store,
            Cache = _metadata,
            Logger = NullLogger<CogTileResolver>.Instance,
            TileMatrixSets = registry,
            WarpedReader = new CogWarpedTileReader(
                [ranges],
                registry,
                new CogControlGridTransformer(new Utm33TransformService(), _grids.Entries),
                Options.Create(new RasterDynamicTilingOptions { MaxSourceTilesPerOutputTile = 8 })),
        });
    }

    private static CogLayerTileRequest TileOverSource(int level)
    {
        const double limit = 20_037_508.342789244;
        const double half = ReprojectedCogFixtures.SourceSize * ReprojectedCogFixtures.PixelSize / 2;
        var (x, y) = Utm33TransformService.Transform(
            (ReprojectedCogFixtures.OriginEasting + half, ReprojectedCogFixtures.OriginNorthing - half), (32633, 3857));
        var span = 2 * limit / (1 << level);
        return new CogLayerTileRequest
        {
            LayerId = 1,
            Level = level,
            Row = (int)((limit - y) / span),
            Col = (int)((x + limit) / span),
            Format = RasterFormat.PNG,
        };
    }

    private sealed class RoutingRangeReader(IReadOnlyDictionary<string, CountingRangeReader> objects) : ICloudRangeReader
    {
        public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
            => objects[key].ReadRangeAsync(bucket, key, offset, length, cancellationToken);

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, string etag, CancellationToken cancellationToken = default)
            => objects[key].ReadRangeAsync(bucket, key, offset, length, etag, cancellationToken);

        public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
            => objects[key].ReadRangeStreamAsync(bucket, key, offset, length, cancellationToken);

        public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => objects[key].GetObjectSizeAsync(bucket, key, cancellationToken);

        public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => objects[key].GetObjectMetadataAsync(bucket, key, cancellationToken);
    }
}
