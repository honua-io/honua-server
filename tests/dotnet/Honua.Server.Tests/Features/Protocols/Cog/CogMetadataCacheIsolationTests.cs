// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.ImageServer)]
public sealed class CogMetadataCacheIsolationTests
{
    [UnitTest]
    [Operation(Operations.GetTile)]
    public void MetadataCacheKey_PartitionsByTenantSchemaProviderBucketAndObjectKey()
    {
        var baseReg = CreateRegistration(id: 1, bucket: "bucket-a", objectKey: "tile.tif");
        var baseKey = CogTileResolver.MetadataCacheKey(baseReg, "tenant-a", "schema_a");

        CogTileResolver.MetadataCacheKey(baseReg, "tenant-b", "schema_a").Should().NotBe(baseKey);
        CogTileResolver.MetadataCacheKey(baseReg, "tenant-a", "schema_b").Should().NotBe(baseKey);
        CogTileResolver.MetadataCacheKey(baseReg with { Provider = CloudStorageProvider.AzureBlob }, "tenant-a", "schema_a").Should().NotBe(baseKey);
        CogTileResolver.MetadataCacheKey(baseReg with { Bucket = "bucket-b" }, "tenant-a", "schema_a").Should().NotBe(baseKey);
        CogTileResolver.MetadataCacheKey(baseReg with { ObjectKey = "other.tif" }, "tenant-a", "schema_a").Should().NotBe(baseKey);
        CogTileResolver.MetadataCacheKey(baseReg, tenantId: null, schemaName: "schema_a")
            .Should().NotBe(CogTileResolver.MetadataCacheKey(baseReg, tenantId: "<none>", schemaName: "schema_a"));
        CogTileResolver.MetadataCacheKey(baseReg with { Bucket = "a|k=1:b", ObjectKey = "c" }, "t", "s")
            .Should().NotBe(CogTileResolver.MetadataCacheKey(baseReg with { Bucket = "a", ObjectKey = "1:b|c" }, "t", "s"));
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileForLayerAsync_SameRegistrationIdAcrossSchemas_DoesNotSkipOtherSchemaTile()
    {
        var tileA = EncodeStandaloneJpeg(red: 20);
        var tileB = EncodeStandaloneJpeg(red: 220);
        var state = new MutableCloudState { Tile = tileA, ETag = "etag-a", Metadata = CreateWestMeta(tileA.Length), Schema = "schema_a" };
        var (rangeReader, metadataReader) = CreateMutableMocks("bucket-shared", "shared.tif", state);
        var cogStoreA = CreateStore([CreateRegistration(1, "bucket-shared", "shared.tif") with { Metadata = state.Metadata }]);
        var cogStoreB = CreateStore([CreateRegistration(1, "bucket-shared", "shared.tif") with { Metadata = CreateEastMeta(tileB.Length) }]);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolverA = CreateResolver(new ResolverSetup { RangeReader = rangeReader, MetadataReader = metadataReader, CogStore = cogStoreA, Cache = cache, TenantId = "tenant-a", SchemaAccessor = () => state.Schema });
        var resolverB = CreateResolver(new ResolverSetup { RangeReader = rangeReader, MetadataReader = metadataReader, CogStore = cogStoreB, Cache = cache, TenantId = "tenant-a", SchemaAccessor = () => state.Schema });

        var northWest = await resolverA.GetTileForLayerAsync(CreateLayerRequest(col: 0));
        northWest.Result!.Value.Data.Should().Equal(tileA);

        state.Schema = "schema_b";
        state.ETag = "etag-b";
        state.Metadata = CreateEastMeta(tileB.Length);
        state.Tile = tileB;
        var northEast = await resolverB.GetTileForLayerAsync(CreateLayerRequest(col: 1));
        northEast.Result!.Value.Data.Should().Equal(tileB);
        await metadataReader.Received(2).ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket-shared", "shared.tif", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileForLayerAsync_SameRegistrationIdAcrossTenants_DoesNotReuseCachedExtent()
    {
        var tile = EncodeStandaloneJpeg();
        var state = new MutableCloudState { Tile = tile, ETag = "etag-1", Metadata = CreateWestMeta(tile.Length), Schema = "honua" };
        var (rangeReader, metadataReader) = CreateMutableMocks("bucket", "cog.tif", state);
        var cogStore = CreateStore([CreateRegistration(1, "bucket", "cog.tif")]);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolverA = CreateResolver(new ResolverSetup { RangeReader = rangeReader, MetadataReader = metadataReader, CogStore = cogStore, Cache = cache, TenantId = "tenant-a", SchemaAccessor = () => "honua" });
        var resolverB = CreateResolver(new ResolverSetup { RangeReader = rangeReader, MetadataReader = metadataReader, CogStore = cogStore, Cache = cache, TenantId = "tenant-b", SchemaAccessor = () => "honua" });

        (await resolverA.GetTileForLayerAsync(CreateLayerRequest(col: 0))).Result.Should().NotBeNull();
        state.Metadata = CreateEastMeta(tile.Length);
        (await resolverB.GetTileForLayerAsync(CreateLayerRequest(col: 1))).Result.Should().NotBeNull();
        await metadataReader.Received(2).ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task ResolveStandaloneTileAsync_SameIdDifferentObjectKey_LoadsDistinctMetadata()
    {
        var tile = EncodeStandaloneJpeg();
        var (rangeReader, metadataReader) = CreateDualObjectMocks(tile, CreateWestMeta(tile.Length), CreateEastMeta(tile.Length));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = CreateResolver(new ResolverSetup { RangeReader = rangeReader, MetadataReader = metadataReader, CogStore = Substitute.For<ICogStore>(), Cache = cache, TenantId = "tenant-a", SchemaAccessor = () => "honua" });

        var first = await resolver.ResolveStandaloneTileAsync(CreateStandaloneRequest(CreateRegistration(7, "bucket", "west.tif"), col: 0));
        var second = await resolver.ResolveStandaloneTileAsync(CreateStandaloneRequest(CreateRegistration(7, "bucket", "east.tif"), col: 1));

        first.Tile.Should().NotBeNull();
        second.Tile.Should().NotBeNull();
        await metadataReader.Received(1).ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "west.tif", Arg.Any<CancellationToken>());
        await metadataReader.Received(1).ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "east.tif", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task ResolveStandaloneTileAsync_MemoryHitOutsideExtentWithChangedETag_EvictsAndRescans()
    {
        var tile = EncodeStandaloneJpeg();
        var state = new MutableCloudState { Tile = tile, ETag = "etag-1", Metadata = CreateWestMeta(tile.Length), Schema = "honua" };
        var (rangeReader, metadataReader) = CreateMutableMocks("bucket", "cog.tif", state);
        var reg = CreateRegistration(5, "bucket", "cog.tif");

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = CreateResolver(new ResolverSetup { RangeReader = rangeReader, MetadataReader = metadataReader, CogStore = Substitute.For<ICogStore>(), Cache = cache, TenantId = "tenant-a", SchemaAccessor = () => "honua" });

        (await resolver.ResolveStandaloneTileAsync(CreateStandaloneRequest(reg, col: 0))).Tile.Should().NotBeNull();
        state.ETag = "etag-2";
        state.Metadata = CreateEastMeta(tile.Length);
        var expanded = await resolver.ResolveStandaloneTileAsync(CreateStandaloneRequest(reg, col: 1));

        expanded.Tile.Should().NotBeNull();
        expanded.ObjectETag.Should().Be("etag-2");
        await metadataReader.Received(2).ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTileForLayerAsync_StaleMemoryCacheWithChangedRegistrationETag_DoesNotSkipTile()
    {
        var tile = EncodeStandaloneJpeg();
        var state = new MutableCloudState { Tile = tile, ETag = "etag-1", Metadata = CreateWestMeta(tile.Length), Schema = "honua" };
        var (rangeReader, metadataReader) = CreateMutableMocks("bucket", "cog.tif", state);
        var initialReg = CreateRegistration(9, "bucket", "cog.tif") with { ObjectETag = "etag-1", ObjectSizeBytes = 1L << 20 };
        var active = new[] { initialReg };
        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(_ => active);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = CreateResolver(new ResolverSetup { RangeReader = rangeReader, MetadataReader = metadataReader, CogStore = cogStore, Cache = cache, TenantId = "tenant-a", SchemaAccessor = () => "honua" });

        (await resolver.GetTileForLayerAsync(CreateLayerRequest(col: 0))).Result.Should().NotBeNull();
        var eastMeta = CreateEastMeta(tile.Length);
        state.ETag = "etag-2";
        state.Metadata = eastMeta;
        active = [initialReg with { ObjectETag = "etag-2", Metadata = eastMeta }];

        (await resolver.GetTileForLayerAsync(CreateLayerRequest(col: 1))).Result.Should().NotBeNull();
        await metadataReader.Received(2).ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "cog.tif", Arg.Any<CancellationToken>());
    }

    private sealed class ResolverSetup
    {
        public required ICloudRangeReader RangeReader { get; init; }

        public required ICogMetadataReader MetadataReader { get; init; }

        public required ICogStore CogStore { get; init; }

        public required IMemoryCache Cache { get; init; }

        public string? TenantId { get; init; }

        public required Func<string?> SchemaAccessor { get; init; }
    }

    private sealed class MutableCloudState
    {
        public required byte[] Tile { get; set; }

        public required string ETag { get; set; }

        public required CogMetadata Metadata { get; set; }

        public required string Schema { get; set; }
    }

    private static CogTileResolver CreateResolver(ResolverSetup setup)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(setup.TenantId);
        var schemaContext = Substitute.For<ISchemaContext>();
        schemaContext.CurrentSchema.Returns(_ => setup.SchemaAccessor());
        return new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [setup.RangeReader],
            MetadataReader = setup.MetadataReader,
            CogStore = setup.CogStore,
            Cache = setup.Cache,
            Logger = NullLogger<CogTileResolver>.Instance,
            TenantContext = tenantContext,
            SchemaContext = schemaContext,
        });
    }

    private static (ICloudRangeReader RangeReader, ICogMetadataReader MetadataReader) CreateMutableMocks(
        string bucket,
        string objectKey,
        MutableCloudState state)
    {
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.GetObjectMetadataAsync(bucket, objectKey, Arg.Any<CancellationToken>())
            .Returns(_ => new CloudObjectMetadata { SizeBytes = 1L << 20, ETag = state.ETag });
        rangeReader.ReadRangeAsync(bucket, objectKey, 16, Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => state.Tile);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), bucket, objectKey, Arg.Any<CancellationToken>())
            .Returns(_ => state.Metadata);
        return (rangeReader, metadataReader);
    }

    private static (ICloudRangeReader RangeReader, ICogMetadataReader MetadataReader) CreateDualObjectMocks(
        byte[] tile,
        CogMetadata westMeta,
        CogMetadata eastMeta)
    {
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.AwsS3);
        rangeReader.GetObjectMetadataAsync("bucket", "west.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 1L << 20, ETag = "etag-w" });
        rangeReader.GetObjectMetadataAsync("bucket", "east.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 1L << 20, ETag = "etag-e" });
        rangeReader.ReadRangeAsync("bucket", Arg.Any<string>(), 16, tile.Length, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(tile);
        var metadataReader = Substitute.For<ICogMetadataReader>();
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "west.tif", Arg.Any<CancellationToken>())
            .Returns(westMeta);
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "bucket", "east.tif", Arg.Any<CancellationToken>())
            .Returns(eastMeta);
        return (rangeReader, metadataReader);
    }

    private static ICogStore CreateStore(CogRegistration[] registrations)
    {
        var store = Substitute.For<ICogStore>();
        store.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns(registrations);
        return store;
    }

    private static CogLayerTileRequest CreateLayerRequest(int col) => new()
    {
        LayerId = 1,
        Level = 1,
        Row = 0,
        Col = col,
        Format = RasterFormat.JPEG,
    };

    private static CogStandaloneTileRequest CreateStandaloneRequest(CogRegistration registration, int col) => new()
    {
        Registration = registration,
        Tile = new TileIndex(1, col, 0),
        OutputFormat = CogTileOutputFormat.Jpeg,
        TenantId = "tenant-a",
    };

    private static CogRegistration CreateRegistration(long id, string bucket, string objectKey) => new()
    {
        Id = id,
        LayerId = 1,
        Name = "test-cog",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = bucket,
        ObjectKey = objectKey,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static CogMetadata CreateWestMeta(int tileLength)
        => CreateQuadrantMeta(tileLength, -SpatialConstants.WebMercatorExtent, 0);

    private static CogMetadata CreateEastMeta(int tileLength)
        => CreateQuadrantMeta(tileLength, 0, SpatialConstants.WebMercatorExtent);

    private static CogMetadata CreateQuadrantMeta(int tileLength, double xMin, double xMax) => new(
        Width: 256,
        Height: 256,
        BandCount: 3,
        PixelType: "uint8",
        Srid: 3857,
        Compression: "JPEG",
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
        Extent: new RasterExtent
        {
            XMin = xMin,
            YMin = 0,
            XMax = xMax,
            YMax = SpatialConstants.WebMercatorExtent,
            Srid = 3857,
        },
        PhotometricInterpretation: 6);

    private static byte[] EncodeStandaloneJpeg(byte red = 40)
    {
        using var bitmap = new SKBitmap(256, 256);
        bitmap.Erase(new SKColor(red, 120, 200));
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }
}
