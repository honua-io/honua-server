// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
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
    private readonly TileMatrixSetDefinitionOptions _matrixSets = new();
    private ICogMetadataReader _metadataReader = new CogMetadataExtractor();
    private ICogFootprintTransformer? _footprints;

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

    // protects=a tile always has the size its matrix set declares; fails_when=a set with other tile sizes is answered with
    // 256-pixel images; no_claim=which sizes other layers support.
    [UnitTheory]
    [InlineData(1024, 1024, CogTileFailureReason.UnsupportedTileSize)]
    [InlineData(512, 256, CogTileFailureReason.UnsupportedTileSize)]
    [InlineData(512, 512, null)]
    public async Task GetTileForLayerAsync_MatrixSetTileSize_IsServedAsDeclaredOrRefused(int width, int height, CogTileFailureReason? expected)
    {
        const double cellSize = 5;
        _matrixSets.Custom.Add(new CustomTileMatrixSet
        {
            Id = "LargeTiles",
            Crs = "http://www.opengis.net/def/crs/EPSG/0/32633",
            Srid = 32633,
            TopLeftCorner = [ReprojectedCogFixtures.OriginEasting, ReprojectedCogFixtures.OriginNorthing],
            TileWidth = width,
            TileHeight = height,
            Levels = [new TileMatrixLevel { Id = 0, CellSize = cellSize, ScaleDenominator = cellSize / 0.00028, MatrixWidth = 4, MatrixHeight = 4 }],
        });
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);

        var lookup = await resolver.GetTileForLayerAsync(
            new CogLayerTileRequest { LayerId = 1, TileMatrixSetId = "LargeTiles", Level = 0, Row = 0, Col = 0, Format = RasterFormat.PNG });

        lookup.Failure?.Reason.Should().Be(expected);
        (lookup.Result?.Width, lookup.Result?.Height).Should().Be(expected is null ? (width, height) : (null, null));
    }

    // protects=hidden pixels are never shown as data; fails_when=a file whose mask is tiled differently from its image is
    // accepted and drawn without the mask; no_claim=masks stored in separate files.
    [UnitTest]
    public async Task EvaluateSource_MaskTiledDifferentlyFromItsImage_IsRefused()
    {
        var file = await File.ReadAllBytesAsync(ReprojectedCogFixtures.PathOf(ReprojectedCogFixtures.MaskedSmallOverviewTiles));
        HalveMaskTileWidth(file);

        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(new CountingRangeReader(file), "bucket", "key");

        CogSupportMatrix.EvaluateSource(metadata).Code.Should().Be("COG_UNSUPPORTED_MASK");
        CogSupportMatrix.EvaluateForWarpedServe(metadata, CogTileOutputFormat.Png).Code.Should().Be("COG_UNSUPPORTED_MASK");
    }

    // protects=a damaged file is told apart from missing imagery; fails_when=tiles behind the damage look empty, so an
    // export completes with gaps; no_claim=what the tile routes answer.
    [UnitTest]
    public async Task GetTileForLayerAsync_TileIndexPointsPastTheEndOfTheFile_ReportsTheFailure()
    {
        var (registration, _) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);
        var levels = registration.Metadata!.OverviewLevels;
        _metadataReader = Substitute.For<ICogMetadataReader>();
        _metadataReader.ReadMetadataAsync(null!, null!, null!, default).ReturnsForAnyArgs(registration.Metadata with
        {
            OverviewLevels = [.. levels.Select(level => level with { TileOffsets = [.. level.TileOffsets.Select(static offset => offset + 1_000_000_000)] })],
        });
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);

        var tile = TileOverSource(12);
        var lookup = await resolver.GetTileForLayerAsync(tile);
        var single = async () => await resolver.GetTileAsync(
            (await _store.ListByLayerAsync(1))[0], tile.Level, tile.Row, tile.Col, RasterFormat.PNG);

        lookup.Result.Should().BeNull();
        lookup.ReadFailed.Should().BeTrue();
        lookup.Invoking(static found => found.GetResultOrThrow()).Should().Throw<CogTileRefusedException>();
        (await single.Should().ThrowAsync<CogTileRefusedException>()).Which.Lookup.ReadFailed.Should().BeTrue();
    }

    // protects=a file that cannot be drawn matters only where it lies; fails_when=its refusal answers tiles that no file
    // covers; no_claim=tiles just outside the file, within the padding of its projected outline.
    [UnitTest]
    public async Task GetTileForLayerAsync_UnsupportedFileElsewhere_ReportsAMissingTile()
    {
        var (registration, _) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);
        _metadataReader = Substitute.For<ICogMetadataReader>();
        _metadataReader.ReadMetadataAsync(null!, null!, null!, default)
            .ReturnsForAnyArgs(registration.Metadata! with { PixelType = "int64", BitsPerSample = 64 });
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);
        var covered = TileOverSource(12);

        var onFile = await resolver.GetTileForLayerAsync(covered);
        var elsewhere = await resolver.GetTileForLayerAsync(covered with { Col = covered.Col + 40 });

        onFile.Failure!.Reason.Should().Be(CogTileFailureReason.UnsupportedSampleType);
        elsewhere.Should().Be(new CogTileLookup(null, false));
    }

    // protects=a file without georeferencing is explained wherever it is requested; fails_when=its pixel grid is taken for
    // map coordinates and the tile is reported as missing; no_claim=files refused at registration.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_FileWithoutGeoreferencing_ReportsWhyInsteadOfAMissingTile()
    {
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.ControlPointsOnly);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = (await _store.ListByLayerAsync(1))[0],
            Tile = new TileIndex(12, 2200, 1400),
            OutputFormat = CogTileOutputFormat.Png,
        });

        outcome.SupportFailure!.Code.Should().Be("COG_NOT_GEOREFERENCED");
    }

    // protects=an unsupported file is still refused when its place on the map is unknown; fails_when=a failed transform is
    // read as lying elsewhere; no_claim=which projections the database can transform.
    [UnitTest]
    public async Task GetTileForLayerAsync_UnsupportedFileWithUnknownFootprint_KeepsTheRefusal()
    {
        var (registration, _) = await ReprojectedCogFixtures.OpenAsync(ReprojectedCogFixtures.RgbUint16);
        _metadataReader = Substitute.For<ICogMetadataReader>();
        _metadataReader.ReadMetadataAsync(null!, null!, null!, default)
            .ReturnsForAnyArgs(registration.Metadata! with { PixelType = "int64", BitsPerSample = 64 });
        _footprints = Substitute.For<ICogFootprintTransformer>();
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);
        var covered = TileOverSource(12);

        var lookup = await resolver.GetTileForLayerAsync(covered with { Col = covered.Col + 40 });

        lookup.Failure!.Reason.Should().Be(CogTileFailureReason.UnsupportedSampleType);
    }

    // protects=ground outside a file stays transparent when its tiles are drawn into a map; fails_when=a reprojected tile
    // of a JPEG layer arrives as an opaque image; no_claim=tiles requested directly as JPEG.
    [UnitTest]
    public async Task GetTileAsync_JpegTileReachingOutsideTheFile_KeepsTheOutsideTransparent()
    {
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);
        var tile = TileOverSource(8);

        var drawn = await resolver.GetTileAsync(
            (await _store.ListByLayerAsync(1))[0], tile.Level, tile.Row, tile.Col, RasterFormat.JPEG);
        var direct = await resolver.GetTileForLayerAsync(tile with { Format = RasterFormat.JPEG });

        using var bitmap = SKBitmap.Decode(drawn!.Value.Data);
        bitmap.Pixels.Should().Contain(static pixel => pixel.Alpha == 0).And.Contain(static pixel => pixel.Alpha == 255);
        direct.Result!.Value.ContentType.Should().Be("image/jpeg");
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

    // protects=a reprojected tile is drawn as the render parameters ask; fails_when=bands, rescaling, nearest sampling or the
    // transparent surroundings differ from the independent renderer's samples; no_claim=colours of an expression.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_RenderParametersOnReprojectedTile_DrawTheReferenceSamples()
    {
        var reference = ReprojectedCogFixtures.ReadManifest().ReferenceTiles
            .Single(static tile => tile is { TileMatrixSet: "WebMercatorQuad", Level: 12, Resampling: "nearest" });
        var (samples, mask) = ReprojectedCogFixtures.ReadReference(reference);
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = (await _store.ListByLayerAsync(1))[0],
            Tile = new TileIndex(reference.Level, reference.Col, reference.Row),
            OutputFormat = CogTileOutputFormat.Png,
            RenderSpec = new RasterRenderSpec { IsDefault = false, Bands = [3, 1, 1], Rescale = [new RasterRescaleRange(0, 65535)] },
        });

        using var bitmap = SKBitmap.Decode(outcome.Tile!.Value.Data);
        var matching = Enumerable.Range(0, mask.Length).Count(i =>
        {
            var pixel = bitmap.GetPixel(i % bitmap.Width, i / bitmap.Width);
            return mask[i] == 0
                ? pixel.Alpha == 0
                : (pixel.Red, pixel.Green, pixel.Blue, pixel.Alpha) == (Scale(samples[(i * 3) + 2]), Scale(samples[i * 3]), Scale(samples[i * 3]), 255);
        });
        matching.Should().BeGreaterThanOrEqualTo(mask.Length * 99 / 100);

        static byte Scale(ushort value) => (byte)Math.Round(value / 257.0);
    }

    // protects=requests that cannot be drawn are explained with a parameter error; fails_when=they look like a missing tile or
    // an unreadable file; no_claim=parameters refused before the file is known.
    [UnitTheory]
    [InlineData(CogTileOutputFormat.Png, "rescale_required")]
    [InlineData(CogTileOutputFormat.Tiff, "unsupported_parameter")]
    public async Task ResolveStandaloneTileAsync_RenderParametersThatDoNotFitTheFile_ReturnTheParameterError(CogTileOutputFormat format, string code)
    {
        var resolver = await CreateResolverAsync(ReprojectedCogFixtures.RgbUint16);
        var tile = TileOverSource(12);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = (await _store.ListByLayerAsync(1))[0],
            Tile = new TileIndex(tile.Level, tile.Col, tile.Row),
            OutputFormat = format,
            RenderSpec = new RasterRenderSpec { IsDefault = false, Bands = [1], ColormapName = "viridis" },
        });

        outcome.Tile.Should().BeNull();
        outcome.RenderError!.Code.Should().Be(code);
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
        var registry = new TileMatrixSetRegistry(Options.Create(_matrixSets));
        var transformer = new CogControlGridTransformer(new Utm33TransformService(), _grids.Entries);
        return new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [ranges],
            MetadataReader = _metadataReader,
            CogStore = _store,
            Cache = _metadata,
            Logger = NullLogger<CogTileResolver>.Instance,
            TileMatrixSets = registry,
            Footprints = _footprints ?? transformer,
            WarpedReader = new CogWarpedTileReader(
                [ranges],
                registry,
                transformer,
                Options.Create(new RasterDynamicTilingOptions { MaxSourceTilesPerOutputTile = 8 })),
        });
    }

    // Rewrites the tile width (tag 322) of the first directory that is marked as a mask (tag 254, bit 4).
    private static void HalveMaskTileWidth(byte[] tiff)
    {
        for (var directory = BinaryPrimitives.ReadInt32LittleEndian(tiff.AsSpan(4)); directory != 0;)
        {
            var count = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(directory));
            var entries = Enumerable.Range(0, count).ToDictionary(
                index => (int)BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(directory + 2 + (index * 12))),
                index => directory + 2 + (index * 12) + 8);
            if (entries.TryGetValue(254, out var kind) && (tiff[kind] & 4) != 0)
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entries[322]));
                BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(entries[322]), (ushort)(width / 2));
                return;
            }

            directory = BinaryPrimitives.ReadInt32LittleEndian(tiff.AsSpan(directory + 2 + (count * 12)));
        }

        throw new InvalidDataException("The fixture has no mask directory.");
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
