// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.ImageServer)]
public class CogTileResolverTests
{
    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_JpegTileRequestedAsJpeg_ReturnsTile()
    {
        // A standalone TIFF-JPEG tile (JPEGTABLESMODE=0) carries its own tables and passes through unchanged.
        var tileData = EncodeStandaloneJpeg();
        var rangeReader = CreateRangeReader(tileData);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(
                Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(CreateJpegMetadata(tileData.Length));
        var cogStore = Substitute.For<ICogStore>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            cogStore,
            cache,
            NullLogger<CogTileResolver>.Instance);

        var result = await resolver.GetTileAsync(
            CreateRegistration(CreateJpegMetadata(tileData.Length)),
            level: 0,
            row: 0,
            col: 0,
            RasterFormat.JPEG);

        result.Should().NotBeNull();
        result!.Value.ContentType.Should().Be("image/jpeg");
        result!.Value.Data.Should().Equal(tileData);
        await rangeReader.Received(1).ReadRangeAsync(
            "bucket", "cog.tif", 16, tileData.Length, "etag-1", Arg.Any<CancellationToken>());
        await metadataReader.Received(1).ReadMetadataAsync(
            Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_JpegTileRequestedAsPng_ThrowsUnsupportedSampleType()
    {
        var tileData = EncodeStandaloneJpeg();
        var rangeReader = CreateRangeReader(tileData);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(
                Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(CreateJpegMetadata(tileData.Length));
        var cogStore = Substitute.For<ICogStore>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            cogStore,
            cache,
            NullLogger<CogTileResolver>.Instance);

        var read = async () => await resolver.GetTileAsync(
            CreateRegistration(CreateJpegMetadata(tileData.Length)),
            level: 0,
            row: 0,
            col: 0,
            RasterFormat.PNG);

        var refused = (await read.Should().ThrowAsync<CogTileRefusedException>()).Which;
        refused.Lookup.Failure.Should().NotBeNull();
        refused.Lookup.Failure!.Reason.Should().Be(CogTileFailureReason.UnsupportedSampleType);
        await metadataReader.Received(1).ReadMetadataAsync(
            Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_WebMercatorCogWithUnsupportedSamples_ThrowsUnsupportedSampleType()
    {
        var metadata = CreateMetadata("DEFLATE", tileLength: 16) with
        {
            BandCount = 1,
            PixelType = "float32",
            PhotometricInterpretation = 1,
        };
        var rangeReader = CreateRangeReader([0x00]);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(
                Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(metadata);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            Substitute.For<ICogStore>(),
            cache,
            NullLogger<CogTileResolver>.Instance);

        var read = async () => await resolver.GetTileAsync(
            CreateRegistration(metadata),
            level: 0,
            row: 0,
            col: 0,
            RasterFormat.PNG);

        var refused = (await read.Should().ThrowAsync<CogTileRefusedException>()).Which;
        refused.Lookup.Failure.Should().NotBeNull();
        refused.Lookup.Failure!.Reason.Should().Be(CogTileFailureReason.UnsupportedSampleType);
        await rangeReader.DidNotReceiveWithAnyArgs().ReadRangeAsync(default!, default!, default, default, default!, default);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.GetTile)]
    [InlineData("jpeg_ycbcr_rgb_uint8", 3)]
    [InlineData("jpeg_gray_uint8", 1)]
    [InlineData("jpeg_rgb_uint8", 3)]
    public async Task GetTileAsync_GdalJpegWithSharedTables_ServesStreamDecodingToGdalPixels(string fixture, int bands)
    {
        var source = await File.ReadAllBytesAsync(Path.Join(GdalJpegOracle.FixtureDirectory, fixture + ".tif"));
        var expected = await File.ReadAllBytesAsync(Path.Join(GdalJpegOracle.FixtureDirectory, fixture + ".bin"));
        var rangeReader = CreateObjectRangeReader(source);
        var metadataReader = new CogMetadataExtractor();
        var level = (await metadataReader.ReadMetadataAsync(rangeReader, "bucket", "cog.tif")).OverviewLevels[0];
        var rawTile = source.AsSpan((int)level.TileOffsets[0], level.TileByteCounts[0]).ToArray();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            Substitute.For<ICogStore>(),
            cache,
            NullLogger<CogTileResolver>.Instance);

        var result = await resolver.GetTileAsync(
            CreateRegistration(CreateMetadata("JPEG", rawTile.Length)),
            level: 8,
            row: 0,
            col: 0,
            RasterFormat.JPEG);

        // GDAL's abbreviated tile has no quantization tables and cannot decode.
        SKBitmap.Decode(rawTile).Should().BeNull();
        result.Should().NotBeNull();
        result!.Value.ContentType.Should().Be("image/jpeg");
        GdalJpegOracle.AssertMatchesGdalDecode(result!.Value.Data, expected, bands);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_AbbreviatedJpegTileWithoutTables_ReportsAnUnreadableTile()
    {
        var source = await File.ReadAllBytesAsync(Path.Join(GdalJpegOracle.FixtureDirectory, "jpeg_gray_uint8.tif"));
        var rangeReader = CreateObjectRangeReader(source);
        var parsed = await new CogMetadataExtractor().ReadMetadataAsync(rangeReader, "bucket", "cog.tif");
        // The same GDAL tile with its IFD's JPEGTables withheld must not leave as image/jpeg.
        var withoutTables = parsed with
        {
            OverviewLevels = [parsed.OverviewLevels[0] with { JpegTables = null }]
        };
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(
                Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(withoutTables);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            Substitute.For<ICogStore>(),
            cache,
            NullLogger<CogTileResolver>.Instance);

        var read = async () => await resolver.GetTileAsync(
            CreateRegistration(withoutTables), level: 8, row: 0, col: 0, RasterFormat.JPEG);

        (await read.Should().ThrowAsync<CogTileRefusedException>()).Which.Lookup.ReadFailed.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileForLayerAsync_MissingObject_DoesNotMarkReadFailed()
    {
        var lookup = await ResolveLayerTileWhenMetadataThrowsAsync(new FileNotFoundException("missing"));

        lookup.Result.Should().BeNull();
        lookup.ReadFailed.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileForLayerAsync_StorageIoError_MarksReadFailed()
    {
        var lookup = await ResolveLayerTileWhenMetadataThrowsAsync(new IOException("storage offline"));

        lookup.Result.Should().BeNull();
        lookup.ReadFailed.Should().BeTrue();
    }

    private static async Task<CogTileLookup> ResolveLayerTileWhenMetadataThrowsAsync(Exception exception)
    {
        var registration = CreateRegistration(CreateJpegMetadata(16));
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.GetObjectMetadataAsync("bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns<Task<CloudObjectMetadata>>(_ => throw exception);
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(registration.LayerId, Arg.Any<CancellationToken>())
            .Returns([registration]);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            Substitute.For<ICogMetadataReader>(),
            cogStore,
            cache,
            NullLogger<CogTileResolver>.Instance);

        return await resolver.GetTileForLayerAsync(new CogLayerTileRequest
        {
            LayerId = registration.LayerId,
            Level = 0,
            Row = 0,
            Col = 0,
            Format = RasterFormat.PNG,
        });
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_WithMisalignedExtent_ReturnsNull()
    {
        var tileData = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var rangeReader = CreateRangeReader(tileData);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(
                Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(CreateMetadata("JPEG", tileData.Length, CreateMisalignedExtent()));
        var cogStore = Substitute.For<ICogStore>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            cogStore,
            cache,
            NullLogger<CogTileResolver>.Instance);

        var result = await resolver.GetTileAsync(
            CreateRegistration(CreateMetadata("JPEG", tileData.Length, CreateMisalignedExtent())),
            level: 0,
            row: 0,
            col: 0,
            RasterFormat.JPEG);

        result.Should().BeNull();
        await rangeReader.DidNotReceiveWithAnyArgs()
            .ReadRangeAsync(default!, default!, default, default, default!, default);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_OverviewPredictor_DecodesWithThatIfdAndLeavesRepeatedPredictorUnchanged()
    {
        var stored = new byte[256 * 256];
        stored[0] = 10;
        stored[1] = 5;

        var mismatched = await ReadOverviewTileAsync(stored, overviewPredictor: TilePixelLayout.PredictorNone);
        mismatched[0].Should().Be(10);
        mismatched[1].Should().Be(5);

        var repeated = await ReadOverviewTileAsync(stored, overviewPredictor: TilePixelLayout.PredictorHorizontalDifferencing);
        repeated[0].Should().Be(10);
        repeated[1].Should().Be(15);
    }

    private static async Task<byte[]> ReadOverviewTileAsync(byte[] stored, int overviewPredictor)
    {
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.GetObjectMetadataAsync("bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 1L << 30, ETag = "etag-1" });
        rangeReader.ReadRangeAsync("bucket", "cog.tif", 32, stored.Length, "etag-1", Arg.Any<CancellationToken>())
            .Returns(stored);
        var metadata = new CogMetadata(
            Width: 4096,
            Height: 4096,
            BandCount: 1,
            PixelType: "uint8",
            Srid: 3857,
            Compression: "NONE",
            TileWidth: 256,
            TileHeight: 256,
            OverviewLevels:
            [
                new CogOverviewLevel(Level: 0, Width: 4096, Height: 4096, IfdOffset: 8, TileOffsets: [16], TileByteCounts: [stored.Length], Predictor: TilePixelLayout.PredictorHorizontalDifferencing),
                new CogOverviewLevel(Level: 1, Width: 2048, Height: 2048, IfdOffset: 24, TileOffsets: [32], TileByteCounts: [stored.Length], Predictor: overviewPredictor)
            ],
            Extent: CreateWorldExtent(),
            Predictor: TilePixelLayout.PredictorHorizontalDifferencing);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(metadata);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            Substitute.For<ICogStore>(),
            cache,
            NullLogger<CogTileResolver>.Instance);

        var result = await resolver.GetTileAsync(CreateRegistration(metadata), level: 3, row: 0, col: 0, RasterFormat.Raw);

        result.Should().NotBeNull();
        return result!.Value.Data;
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_WithMultipleOverviews_UsesResolutionMatchedOverview()
    {
        var fullResolutionTile = EncodeStandaloneJpeg(red: 10);
        var matchedOverviewTile = EncodeStandaloneJpeg(red: 240);
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.ReadRangeAsync("bucket", "cog.tif", Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => callInfo.ArgAt<long>(2) switch
            {
                16L => fullResolutionTile,
                32L => matchedOverviewTile,
                _ => Array.Empty<byte>()
            });
        rangeReader.GetObjectMetadataAsync("bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 1L << 30, ETag = "etag-1" });
        rangeReader.ReadRangeAsync("bucket", "cog.tif", Arg.Any<long>(), Arg.Any<int>(), "etag-1", Arg.Any<CancellationToken>())
            .Returns(callInfo => callInfo.ArgAt<long>(2) switch
            {
                16L => fullResolutionTile,
                32L => matchedOverviewTile,
                _ => Array.Empty<byte>()
            });

        var metadata = new CogMetadata(
            Width: 4096,
            Height: 4096,
            BandCount: 3,
            PixelType: "uint8",
            Srid: 3857,
            Compression: "JPEG",
            TileWidth: 256,
            TileHeight: 256,
            OverviewLevels:
            [
                new CogOverviewLevel(Level: 0, Width: 4096, Height: 4096, IfdOffset: 8, TileOffsets: [16], TileByteCounts: [fullResolutionTile.Length]),
                new CogOverviewLevel(Level: 1, Width: 2048, Height: 2048, IfdOffset: 24, TileOffsets: [32], TileByteCounts: [matchedOverviewTile.Length])
            ],
            Extent: CreateWorldExtent(),
            PhotometricInterpretation: 6);

        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(
                Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(metadata);
        var cogStore = Substitute.For<ICogStore>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            cogStore,
            cache,
            NullLogger<CogTileResolver>.Instance);

        var result = await resolver.GetTileAsync(
            CreateRegistration(metadata),
            level: 3,
            row: 0,
            col: 0,
            RasterFormat.JPEG);

        result.Should().NotBeNull();
        result!.Value.Data.Should().Equal(matchedOverviewTile);
        await rangeReader.Received(1).ReadRangeAsync("bucket", "cog.tif", 32, matchedOverviewTile.Length, "etag-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_TileByteCountAboveBound_DoesNotReadRemoteRange()
    {
        var rangeReader = CreateRangeReader([0x00]);
        var metadata = CreateMetadata("NONE", 128 * 1024 * 1024 + 1);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(
                Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(metadata);
        var resolver = new CogTileResolver(
            [rangeReader],
            metadataReader,
            Substitute.For<ICogStore>(),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<CogTileResolver>.Instance);

        var read = async () => await resolver.GetTileAsync(CreateRegistration(metadata), 0, 0, 0, RasterFormat.PNG);

        (await read.Should().ThrowAsync<CogTileRefusedException>()).Which.Lookup.ReadFailed.Should().BeTrue();
        await rangeReader.DidNotReceiveWithAnyArgs().ReadRangeAsync(
            default!, default!, default, default, default!, default);
        await rangeReader.DidNotReceiveWithAnyArgs().ReadRangeAsync(
            default!, default!, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_ReplacedObject_RescansOffsetsAndPinsEveryRead()
    {
        var tile = EncodeStandaloneJpeg();
        var currentETag = "etag-1";
        var rangeReader = CreateRevisionAwareReader(tile, () => currentETag);
        var metadata = CreateJpegMetadata(tile.Length);
        var replacement = metadata with { OverviewLevels = [metadata.OverviewLevels[0] with { TileOffsets = [32L] }] };
        var metadataReader = Substitute.For<ICogMetadataReader>();
        var scan = 0;
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await call.ArgAt<ICloudRangeReader>(0).ReadRangeAsync("bucket", "cog.tif", 0, 8);
                return ++scan == 1 ? metadata : replacement;
            });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([rangeReader], metadataReader, Substitute.For<ICogStore>(), cache, NullLogger<CogTileResolver>.Instance);

        (await resolver.GetTileAsync(CreateRegistration(metadata), 0, 0, 0, RasterFormat.JPEG)).Should().NotBeNull();
        currentETag = "etag-2";
        (await resolver.GetTileAsync(CreateRegistration(metadata), 0, 0, 0, RasterFormat.JPEG)).Should().NotBeNull();

        scan.Should().Be(2);
        await rangeReader.Received(1).ReadRangeAsync("bucket", "cog.tif", 0, 8, "etag-1", Arg.Any<CancellationToken>());
        await rangeReader.Received(1).ReadRangeAsync("bucket", "cog.tif", 0, 8, "etag-2", Arg.Any<CancellationToken>());
        await rangeReader.Received(1).ReadRangeAsync("bucket", "cog.tif", 32, tile.Length, "etag-2", Arg.Any<CancellationToken>());
        await rangeReader.DidNotReceiveWithAnyArgs().ReadRangeAsync(default!, default!, default, default, default);
    }

    private static ICloudRangeReader CreateRevisionAwareReader(byte[] tile, Func<string> getCurrentETag)
    {
        var rangeReader = CreateRangeReader(tile);
        rangeReader.GetObjectMetadataAsync("bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(_ => new CloudObjectMetadata { SizeBytes = 1 << 20, ETag = getCurrentETag() });
        rangeReader.ReadRangeAsync("bucket", "cog.tif", Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => string.Equals(call.ArgAt<string>(4), getCurrentETag(), StringComparison.Ordinal)
                ? tile
                : throw new CloudFileRevisionChangedException());
        return rangeReader;
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_TruncatedTile_FailsClosed()
    {
        var tile = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var metadata = CreateMetadata("JPEG", tile.Length);
        var rangeReader = CreateRangeReader(tile);
        rangeReader.ReadRangeAsync("bucket", "cog.tif", 16, tile.Length, "etag-1", Arg.Any<CancellationToken>())
            .Returns(tile[..2]);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(metadata);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([rangeReader], metadataReader, Substitute.For<ICogStore>(),
            cache, NullLogger<CogTileResolver>.Instance);

        var read = async () => await resolver.GetTileAsync(CreateRegistration(metadata), 0, 0, 0, RasterFormat.JPEG);

        (await read.Should().ThrowAsync<CogTileRefusedException>()).Which.Lookup.ReadFailed.Should().BeTrue();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(-1L, 4)]
    [InlineData(1023L, 4)]
    [InlineData(long.MaxValue, 4)]
    [InlineData(16L, int.MaxValue)]
    [InlineData(16L, -1)]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_InvalidTileRange_DoesNotReadPayload(long offset, int count)
    {
        var metadata = CreateMetadata("JPEG", count);
        metadata = metadata with { OverviewLevels = [metadata.OverviewLevels[0] with { TileOffsets = [offset] }] };
        var rangeReader = CreateRangeReader([0]);
        rangeReader.GetObjectMetadataAsync("bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 1024, ETag = "etag-1" });
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(metadata);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([rangeReader], metadataReader, Substitute.For<ICogStore>(),
            cache, NullLogger<CogTileResolver>.Instance);

        var read = async () => await resolver.GetTileAsync(CreateRegistration(metadata), 0, 0, 0, RasterFormat.JPEG);

        (await read.Should().ThrowAsync<CogTileRefusedException>()).Which.Lookup.ReadFailed.Should().BeTrue();

        await rangeReader.DidNotReceiveWithAnyArgs().ReadRangeAsync(default!, default!, default, default, default!, default);
        await rangeReader.DidNotReceiveWithAnyArgs().ReadRangeAsync(default!, default!, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileAsync_UnchangedObject_ReusesPinnedMetadata()
    {
        var tile = EncodeStandaloneJpeg();
        var metadata = CreateJpegMetadata(tile.Length);
        var rangeReader = CreateRangeReader(tile);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(metadata);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([rangeReader], metadataReader, Substitute.For<ICogStore>(),
            cache, NullLogger<CogTileResolver>.Instance);

        for (var request = 0; request < 2; request++)
        {
            var resolved = await resolver.GetTileAsync(CreateRegistration(metadata), 0, 0, 0, RasterFormat.JPEG);
            resolved.Should().NotBeNull();
            resolved!.Value.ContentType.Should().Be("image/jpeg");
            resolved!.Value.Data.Should().Equal(tile);
        }
        await metadataReader.Received(1).ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>());
        await rangeReader.Received(1).GetObjectMetadataAsync("bucket", "cog.tif", Arg.Any<CancellationToken>());
        await rangeReader.Received(2).ReadRangeAsync("bucket", "cog.tif", 16, tile.Length, "etag-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileForLayerAsync_WarmCachedNonIntersectingCog_SkipsWithoutCloudIo()
    {
        var tile = EncodeStandaloneJpeg();
        var westMeta = CreateJpegMetadata(tile.Length) with { Extent = CreateQuadrantExtent(-SpatialConstants.WebMercatorExtent, 0) };
        var eastMeta = CreateJpegMetadata(tile.Length) with { Extent = CreateQuadrantExtent(0, SpatialConstants.WebMercatorExtent) };
        var westCog = CreateRegistration(westMeta) with { Id = 10, ObjectKey = "west.tif" };
        var eastCog = CreateRegistration(eastMeta) with { Id = 11, ObjectKey = "east.tif" };
        var (rangeReader, metadataReader) = CreateMosaicMocks(tile, westMeta, eastMeta);
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([westCog, eastCog]);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([rangeReader], metadataReader, cogStore, cache, NullLogger<CogTileResolver>.Instance);

        // Warm westCog into the live memory cache via a north-west tile, then request north-east (z=1, col=1, row=0).
        (await resolver.GetTileAsync(westCog, level: 1, row: 0, col: 0, RasterFormat.JPEG)).Should().NotBeNull();
        var lookup = await resolver.GetTileForLayerAsync(
            new CogLayerTileRequest { LayerId = 1, Level = 1, Row = 0, Col = 1, Format = RasterFormat.JPEG });

        lookup.Result.Should().NotBeNull();
        await rangeReader.Received(1).GetObjectMetadataAsync("bucket", "west.tif", Arg.Any<CancellationToken>());
        await rangeReader.Received(1).ReadRangeAsync("bucket", "west.tif", 16, tile.Length, "etag-west", Arg.Any<CancellationToken>());
        await rangeReader.Received(1).GetObjectMetadataAsync("bucket", "east.tif", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileForLayerAsync_ColdCacheExpandedExtent_RefreshesAndServesNewTile()
    {
        var tile = EncodeStandaloneJpeg();
        var stalePersistedMeta = CreateJpegMetadata(tile.Length) with { Extent = CreateQuadrantExtent(-SpatialConstants.WebMercatorExtent, 0) };
        var refreshedLiveMeta = CreateJpegMetadata(tile.Length) with { Extent = CreateQuadrantExtent(0, SpatialConstants.WebMercatorExtent) };
        var cog = CreateRegistration(stalePersistedMeta) with { Id = 10, ObjectKey = "west.tif" };
        var (rangeReader, metadataReader) = CreateMosaicMocks(tile, refreshedLiveMeta, refreshedLiveMeta);
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([cog]);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([rangeReader], metadataReader, cogStore, cache, NullLogger<CogTileResolver>.Instance);

        // Persisted extent only covers west, but cold cache must verify live cloud object and serve east tile.
        var lookup = await resolver.GetTileForLayerAsync(
            new CogLayerTileRequest { LayerId = 1, Level = 1, Row = 0, Col = 1, Format = RasterFormat.JPEG });

        lookup.Result.Should().NotBeNull();
        await metadataReader.Received(1).ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "west.tif", Arg.Any<CancellationToken>());
    }

    private static (ICloudRangeReader RangeReader, ICogMetadataReader MetadataReader) CreateMosaicMocks(
        byte[] tile,
        CogMetadata westMeta,
        CogMetadata eastMeta)
    {
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.GetObjectMetadataAsync("bucket", "west.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 1L << 20, ETag = "etag-west" });
        rangeReader.GetObjectMetadataAsync("bucket", "east.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 1L << 20, ETag = "etag-east" });
        rangeReader.ReadRangeAsync("bucket", "west.tif", 16, tile.Length, "etag-west", Arg.Any<CancellationToken>()).Returns(tile);
        rangeReader.ReadRangeAsync("bucket", "east.tif", 16, tile.Length, "etag-east", Arg.Any<CancellationToken>()).Returns(tile);

        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "west.tif", Arg.Any<CancellationToken>()).Returns(westMeta);
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "east.tif", Arg.Any<CancellationToken>()).Returns(eastMeta);
        return (rangeReader, metadataReader);
    }

    private static RasterExtent CreateQuadrantExtent(double xMin, double xMax) => new()
    {
        XMin = xMin,
        YMin = 0,
        XMax = xMax,
        YMax = SpatialConstants.WebMercatorExtent,
        Srid = 3857,
    };

    private static ICloudRangeReader CreateRangeReader(byte[] tileData)
    {
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.GetObjectMetadataAsync("bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 1L << 30, ETag = "etag-1" });
        rangeReader.ReadRangeAsync("bucket", "cog.tif", 16, tileData.Length, Arg.Any<CancellationToken>())
            .Returns(tileData);
        rangeReader.ReadRangeAsync("bucket", "cog.tif", 16, tileData.Length, "etag-1", Arg.Any<CancellationToken>())
            .Returns(tileData);
        return rangeReader;
    }

    private static ICloudRangeReader CreateObjectRangeReader(byte[] source)
    {
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.GetObjectMetadataAsync("bucket", "cog.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = source.Length, ETag = "etag-1" });
        rangeReader.ReadRangeAsync("bucket", "cog.tif", Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Slice(source, call.ArgAt<long>(2), call.ArgAt<int>(3)));
        rangeReader.ReadRangeAsync("bucket", "cog.tif", Arg.Any<long>(), Arg.Any<int>(), "etag-1", Arg.Any<CancellationToken>())
            .Returns(call => Slice(source, call.ArgAt<long>(2), call.ArgAt<int>(3)));
        return rangeReader;

        static byte[] Slice(byte[] data, long offset, int length)
            => data.AsSpan((int)offset, Math.Min(length, data.Length - (int)offset)).ToArray();
    }

    private static byte[] EncodeStandaloneJpeg(byte red = 40)
    {
        using var bitmap = new SKBitmap(256, 256);
        bitmap.Erase(new SKColor(red, 120, 200));
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    // Skia writes a JFIF YCbCr stream, i.e. the photometric a standalone TIFF-JPEG tile declares.
    private static CogMetadata CreateJpegMetadata(int tileLength)
        => CreateMetadata("JPEG", tileLength) with { PhotometricInterpretation = 6 };

    private static CogRegistration CreateRegistration(CogMetadata metadata) => new()
    {
        Id = 42,
        LayerId = 1,
        Name = "test-cog",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "bucket",
        ObjectKey = "cog.tif",
        Metadata = metadata,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static CogMetadata CreateMetadata(string compression, int tileLength, RasterExtent? extent = null) => new(
        Width: 256,
        Height: 256,
        BandCount: 3,
        PixelType: "uint8",
        Srid: 3857,
        Compression: compression,
        TileWidth: 256,
        TileHeight: 256,
        OverviewLevels:
        [
            new CogOverviewLevel(
                Level: 0,
                Width: 256,
                Height: 256,
                IfdOffset: 8,
                TileOffsets: [16],
                TileByteCounts: [tileLength])
        ],
        Extent: extent ?? CreateWorldExtent(),
        PhotometricInterpretation: 2);

    private static RasterExtent CreateWorldExtent() => new()
    {
        XMin = -SpatialConstants.WebMercatorExtent,
        YMin = -SpatialConstants.WebMercatorExtent,
        XMax = SpatialConstants.WebMercatorExtent,
        YMax = SpatialConstants.WebMercatorExtent,
        Srid = 3857
    };

    private static RasterExtent CreateMisalignedExtent() => new()
    {
        XMin = 0,
        YMin = 0,
        XMax = 256,
        YMax = 256,
        Srid = 3857
    };
}
