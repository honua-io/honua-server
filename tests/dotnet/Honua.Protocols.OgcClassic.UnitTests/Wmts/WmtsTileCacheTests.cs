// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Classic.Wmts;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Protocols.OgcClassic.UnitTests.Wmts;

[Protocol(TestProtocols.Wmts10)]
public sealed class WmtsTileCacheTests
{
    private static readonly CloudStorageOptions EnabledOptions = new() { Enabled = true };

    [UnitTest]
    public void BuildObjectKey_StyleMatrixSetAndPolicyVariants_ProduceDistinctKeys()
    {
        var baseKey = CreateRequest();
        var defaultKey = WmtsTileCache.BuildObjectKey(baseKey);

        WmtsTileCache.BuildObjectKey(baseKey with { Style = "alt" }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with { TileMatrixSet = "WorldCRS84Quad" }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with { Format = "image/jpeg" }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with { RlsFingerprint = "rls-b" }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with { FieldMaskFingerprint = "mask-b" }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with { StyleFingerprint = "s:different" }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with { Generation = 2 }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with { ScopeKey = "t:1:a|s:0:" }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with { TileCol = 3 }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime,
                Start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            }
        }).Should().NotBe(defaultKey);
        WmtsTileCache.BuildObjectKey(baseKey with
        {
            VerticalSelection = new VerticalSelection(10, 20, "10/20")
        }).Should().NotBe(defaultKey);
    }

    [UnitTest]
    public void BuildObjectKey_SavedStyleContentChanges_ProducesDistinctKeys()
    {
        const string red = """{"type":"fill","paint":{"fill-color":"#ff0000"}}""";
        const string blue = """{"type":"fill","paint":{"fill-color":"#0000ff"}}""";
        var request = CreateRequest();
        string KeyFor(string json) => WmtsTileCache.BuildObjectKey(request with
        {
            StyleFingerprint = WmtsTileCache.EncodeSavedStyle(RasterMapRenderingPipeline.BuildRasterStylePlanFromJson(json))
        });

        var redKey = KeyFor(red);
        redKey.Should().NotBe(WmtsTileCache.BuildObjectKey(request));
        KeyFor(blue).Should().NotBe(redKey);
        KeyFor(red).Should().Be(redKey);
    }

    [UnitTest]
    public void BuildObjectKey_CustomGridGeometryChanges_ProduceDistinctKeys()
    {
        var grid = new GridGeometry
        {
            Id = "custom-grid",
            Srid = 3857,
            IsGeographic = false,
            TopLeftX = -1000,
            TopLeftY = 1000,
            TileWidth = 256,
            TileHeight = 256,
            Levels = [new GridLevel(0, 1000, 1.0, 2, 2)]
        };
        var baseKey = WmtsTileCache.BuildObjectKey(CreateRequest() with { TileMatrixSet = "custom-grid", CustomGridGeometry = grid });

        WmtsTileCache.BuildObjectKey(CreateRequest() with { TileMatrixSet = "custom-grid", CustomGridGeometry = grid with { TopLeftX = -2000 } }).Should().NotBe(baseKey);
        WmtsTileCache.BuildObjectKey(CreateRequest() with { TileMatrixSet = "custom-grid", CustomGridGeometry = grid with { TileWidth = 512 } }).Should().NotBe(baseKey);
        WmtsTileCache.BuildObjectKey(CreateRequest() with { TileMatrixSet = "custom-grid", CustomGridGeometry = grid with { Srid = 4326, IsGeographic = true } }).Should().NotBe(baseKey);
        WmtsTileCache.BuildObjectKey(CreateRequest() with { TileMatrixSet = "custom-grid", CustomGridGeometry = grid with { Levels = [new GridLevel(0, 1000, 2.0, 2, 2)] } }).Should().NotBe(baseKey);
    }

    [UnitTest]
    public void BuildObjectKey_CaseDifferencesInNormalizedTokens_Match()
    {
        var first = WmtsTileCache.BuildObjectKey(CreateRequest());
        var second = WmtsTileCache.BuildObjectKey(CreateRequest() with
        {
            Style = "DEFAULT",
            Format = "IMAGE/PNG",
            TileMatrixSet = "webmercatorquad"
        });

        second.Should().Be(first);
    }

    [UnitTest]
    public async Task TryWriteAndRead_RoundTripsTileBytesWithMetadata()
    {
        var request = CreateRequest();
        var key = WmtsTileCache.BuildObjectKey(request);
        var expected = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        FileUploadRequest? uploaded = null;
        var storage = CreateStorage(key, expected, req => uploaded = req);

        var cachePlan = new WmtsTileCachePlan
        {
            Storage = storage,
            KeyRequest = request,
            ObjectKey = key,
            EnforcedMaskedFields = []
        };
        await WmtsTileCache.TryWriteAsync(cachePlan, expected, CancellationToken.None);
        var hit = await WmtsTileCache.TryReadAsync(
            new WmtsTileCacheReadRequest { Storage = storage, StorageOptions = EnabledOptions, ObjectKey = key },
            CancellationToken.None);

        uploaded.Should().NotBeNull();
        uploaded!.ObjectKeyOverride.Should().Be(key);
        uploaded.ContentType.Should().Be("image/png");
        uploaded.Metadata.Should().Contain("protocol", "WMTS");
        uploaded.Metadata.Should().Contain("style", "default");
        uploaded.Metadata.Should().Contain("tileMatrixSetId", "WebMercatorQuad");
        hit.Should().NotBeNull();
        hit!.Value.Data.Should().Equal(expected);
        hit.Value.ContentType.Should().Be("image/png");
    }

    [UnitTest]
    public async Task TryReadAsync_DisabledStorage_ReturnsNullWithoutCallingProvider()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var disabled = new CloudStorageOptions { Enabled = false };

        var hit = await WmtsTileCache.TryReadAsync(
            new WmtsTileCacheReadRequest { Storage = storage, StorageOptions = disabled, ObjectKey = "wmts/tiles/k.png" },
            CancellationToken.None);

        hit.Should().BeNull();
        await storage.DidNotReceiveWithAnyArgs().GetMetadataAsync(default!, default);
    }

    [UnitTest]
    public async Task CloudTileCache_RlsAndFieldMaskFingerprints_VaryByPolicy()
    {
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        rls.ResolveAsync(Arg.Any<Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new Honua.Core.Queries.Filters.SqlFragment("tenant = @p0", ["a"]));
        var target = new TileCacheLayerPolicyTarget(1, new Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object());

        var firstRls = await CloudTileCache.BuildRlsFingerprintAsync(rls, [target], CancellationToken.None);
        rls.ResolveAsync(Arg.Any<Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new Honua.Core.Queries.Filters.SqlFragment("tenant = @p0", ["b"]));
        var secondRls = await CloudTileCache.BuildRlsFingerprintAsync(rls, [target], CancellationToken.None);

        firstRls.Should().NotBeNull();
        firstRls.Should().NotBe(secondRls);

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret"));
        var maskSnapshot = await CloudTileCache.ResolveFieldMaskSnapshotAsync(masks, [target], CancellationToken.None);

        maskSnapshot.MaskedFields[0].Should().Equal("secret");
        maskSnapshot.Fingerprint.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    public async Task CloudTileCache_RlsFingerprint_DistinguishesByteArraysAndReturnsNullForUnknownParameterTypes()
    {
        var target = new TileCacheLayerPolicyTarget(1, new Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object());
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        const string sql = "ST_Intersects(geometry, ST_GeomFromWKB(@p0, @p1))";

        rls.ResolveAsync(Arg.Any<Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new Honua.Core.Queries.Filters.SqlFragment(sql, [new byte[] { 1 }, 4326]));
        var areaA = await CloudTileCache.BuildRlsFingerprintAsync(rls, [target], CancellationToken.None);

        rls.ResolveAsync(Arg.Any<Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new Honua.Core.Queries.Filters.SqlFragment(sql, [new byte[] { 2 }, 4326]));
        var areaB = await CloudTileCache.BuildRlsFingerprintAsync(rls, [target], CancellationToken.None);

        rls.ResolveAsync(Arg.Any<Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new Honua.Core.Queries.Filters.SqlFragment(sql, ["01", 4326]));
        var hexString = await CloudTileCache.BuildRlsFingerprintAsync(rls, [target], CancellationToken.None);

        new[] { areaA, areaB, hexString }.Distinct(StringComparer.Ordinal).Should().HaveCount(3);

        rls.ResolveAsync(Arg.Any<Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new Honua.Core.Queries.Filters.SqlFragment("x = @p0", [new object()]));
        var unknown = await CloudTileCache.BuildRlsFingerprintAsync(rls, [target], CancellationToken.None);
        unknown.Should().BeNull();
    }

    [UnitTest]
    public async Task BuildPlanAsync_RlsParameterWithoutExactTextForm_SkipsCache()
    {
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        rls.ResolveAsync(Arg.Any<Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new Honua.Core.Queries.Filters.SqlFragment("tenant = @p0", [new object()]));
        var storage = Substitute.For<ICloudFileStorage>();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, storage);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, Microsoft.Extensions.Options.Options.Create(EnabledOptions));
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, rls);
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var input = CreatePlanInput();

        var plan = await WmtsTileCache.BuildPlanAsync(
            new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = provider },
            input,
            CancellationToken.None);

        plan.Should().BeNull();
        await storage.DidNotReceiveWithAnyArgs().GetMetadataAsync(default!, default);
    }

    // Observations are process-wide, so the outage gets a schema no other test reads.
    [UnitTest]
    public async Task BuildPlanAsync_ChangeTrackerFails_LogsWarningThroughTheHostLogger()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("change tracker unreachable"));
        var schema = Substitute.For<ISchemaContext>();
        schema.CurrentSchema.Returns($"outage_{Guid.NewGuid():N}");
        await using var provider = new ServiceCollection()
            .AddSingleton(Substitute.For<ICloudFileStorage>())
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(EnabledOptions))
            .AddSingleton(loggerFactory)
            .AddSingleton(tracker)
            .AddSingleton(schema)
            .BuildServiceProvider();

        var plan = await WmtsTileCache.BuildPlanAsync(
            new DefaultHttpContext { RequestServices = provider }, CreatePlanInput(), CancellationToken.None);

        plan.Should().NotBeNull();
        plan!.KeyRequest.Generation.Should().Be(0);
        logger.ReceivedCalls().Should().ContainSingle(static call => IsGenerationReadWarning(call.GetArguments()));
    }

    private static bool IsGenerationReadWarning(object?[] arguments)
        => arguments is [LogLevel.Warning, EventId { Id: 1151 }, ..];

    private static WmtsTileCachePlanInput CreatePlanInput()
    {
        var resource = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object
        {
            Metadata = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2ObjectMetadata { Id = "res-1", Name = "Parcels" },
            Type = Honua.Core.Features.Metadata.Domain.V2.MetadataV2ObjectType.FeatureDataset
        };
        return new WmtsTileCachePlanInput
        {
            Service = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2Service { Metadata = new() { Id = "svc-1", Name = "parcels" } },
            ServiceId = "parcels",
            Publication = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2Layer { Metadata = new() { Id = "pub-1", Name = "parcels" } },
            Resource = resource,
            StorageLayerId = 7,
            Snapshot = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2GraphSnapshot(
                new Honua.Core.Features.Metadata.Domain.V2.MetadataV2Graph { Revision = 1, Environment = "test" },
                "etag-1",
                DateTimeOffset.UnixEpoch),
            ServiceSrid = 3857,
            MaxFeatures = 1000,
            Style = "default",
            Format = "image/png",
            TileMatrixSet = "WebMercatorQuad",
            TileMatrix = 4,
            TileCol = 2,
            TileRow = 5
        };
    }

    private static ICloudFileStorage CreateStorage(string key, byte[] payload, Action<FileUploadRequest> onUpload)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        CloudFile? stored = null;
        storage.GetMetadataAsync(key, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(stored));
        storage.DownloadBytesAsync(key, Arg.Any<CancellationToken>()).Returns(payload);
        storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var req = call.Arg<FileUploadRequest>();
                onUpload(req);
                stored = new CloudFile
                {
                    FileId = key,
                    FileName = req.FileName,
                    StoragePath = key,
                    ContentType = req.ContentType,
                    SizeBytes = req.SizeBytes ?? 0,
                    ETag = "etag-1",
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                    UploadedAt = DateTimeOffset.UtcNow,
                    Provider = CloudStorageProvider.Local
                };
                return Task.FromResult(UploadResult.CreateSuccess(stored));
            });
        return storage;
    }

    private static WmtsTileCacheKeyRequest CreateRequest() => new()
    {
        StorageOptions = EnabledOptions,
        Generation = 1,
        SnapshotEtag = "snap-1",
        ServiceId = "parcels",
        ServiceMetadataId = "svc-1",
        PublicationId = "pub-1",
        ResourceId = "res-1",
        StorageLayerId = 7,
        ServiceSrid = 3857,
        MaxFeatures = 1000,
        Style = "default",
        StylePlan = RasterMapRenderingPipeline.BuildRasterStylePlanFromJson(null),
        Format = "image/png",
        TileMatrixSet = "WebMercatorQuad",
        TileMatrix = 4,
        TileCol = 2,
        TileRow = 5,
        RlsFingerprint = "rls-a",
        FieldMaskFingerprint = "mask-a",
        ScopeKey = CloudTileCache.FormatScopeKey(null, null)
    };
}
