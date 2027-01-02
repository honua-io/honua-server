// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Text.Json;
using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Admin.TileOperations;

[Protocol(TestProtocols.OgcApiTiles)]
public sealed class MvtTileCacheTests
{
    private static readonly byte[] SampleMvt = [10, 4, 1, 2, 3, 4];

    [UnitTest]
    public void BuildObjectKey_DefaultParts_MatchesSeededKeyExactly()
    {
        var scope = CloudTileCache.FormatScopeKey(null, null);
        var seededKey = TileOperationExecutionCore.BuildSeededMvtObjectKey(
            null,
            new TileOperationExecutionCore.SeededMvtTileKeyParts
            {
                MatrixSetId = "WebMercatorQuad",
                MetadataEtag = "etag-1",
                Generation = 7,
                ScopeKey = scope,
                StorageLayerId = 41,
                Z = 2,
                X = 1,
                Y = 3
            });

        var servedKey = MvtTileCache.BuildObjectKey(
            null,
            new MvtTileCacheKeyParts
            {
                ServiceKey = MvtTileCacheAddress.ServiceKey,
                MatrixSetId = "WebMercatorQuad",
                MetadataEtag = "etag-1",
                Generation = 7,
                ScopeKey = scope,
                LayerKey = MvtTileCacheAddress.LayerKey(41, resourceId: null, storageBindingId: null),
                StorageLayerId = 41,
                Z = 2,
                X = 1,
                Y = 3,
                Style = "default"
            });

        servedKey.Should().Be(seededKey);
    }

    [UnitTest]
    public void BuildObjectKey_DifferentStyleRlsOrMask_ProducesDistinctKeys()
    {
        var baseParts = new MvtTileCacheKeyParts
        {
            ServiceKey = "OgcApiTiles",
            MatrixSetId = "WebMercatorQuad",
            MetadataEtag = "etag-1",
            Generation = 1,
            ScopeKey = CloudTileCache.FormatScopeKey(null, null),
            LayerKey = "parcels",
            StorageLayerId = 41,
            Z = 1,
            X = 0,
            Y = 0
        };

        var defaultKey = MvtTileCache.BuildObjectKey(null, baseParts);
        var styledKey = MvtTileCache.BuildObjectKey(null, baseParts with { Style = "night" });
        var rlsKey = MvtTileCache.BuildObjectKey(null, baseParts with { RlsFingerprint = "rls-abc" });
        var maskedKey = MvtTileCache.BuildObjectKey(null, baseParts with { FieldMaskFingerprint = "mask-xyz" });

        new[] { defaultKey, styledKey, rlsKey, maskedKey }.Should().OnlyHaveUniqueItems();
    }

    [UnitTest]
    public async Task BuildObjectKey_RegisteredRlsSourceWithNoPolicy_MatchesSeededKey()
    {
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        rls.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns((SqlFragment?)null);

        var (storage, _) = CreateFakeStorage();
        using var services = CreateServices(storage, rls);
        var plan = await MvtTileCache.TryPlanAsync(
            new DefaultHttpContext { RequestServices = services },
            new MvtTileCachePlanRequest
            {
                StorageLayerId = 41,
                ResourceId = "res-1",
                X = 1,
                Y = 3,
                Z = 2,
                Query = null,
                ServiceId = MvtTileCacheAddress.ServiceKey,
                LayerId = MvtTileCacheAddress.LayerKey(41, resourceId: null, storageBindingId: null),
                TileMatrixSetId = "WebMercatorQuad"
            },
            CancellationToken.None);
        plan.Should().NotBeNull();

        var seededKey = TileOperationExecutionCore.BuildSeededMvtObjectKey(null, CreateSeededParts(plan!.KeyParts, null));
        plan.ObjectKey.Should().Be(seededKey);
    }

    [UnitTest]
    public async Task TryPlanAsync_ChangeTrackerFails_LogsWarningThroughTheHostLogger()
    {
        var (storage, _) = CreateFakeStorage();
        var logger = Substitute.For<ILogger>();
        var collection = CreateServiceCollection(storage);
        AddFailingChangeTracker(collection, logger);
        using var services = collection.BuildServiceProvider();

        var plan = await MvtTileCache.TryPlanAsync(
            new DefaultHttpContext { RequestServices = services },
            new MvtTileCachePlanRequest { StorageLayerId = 41, ResourceId = "res-1", X = 1, Y = 3, Z = 2, Query = null },
            CancellationToken.None);

        plan.Should().NotBeNull();
        plan!.KeyParts.Generation.Should().Be(0);
        CountGenerationReadWarnings(logger).Should().Be(1);
    }

    // Observations are process-wide, so each outage gets a schema no other test reads.
    internal static void AddFailingChangeTracker(IServiceCollection services, ILogger logger)
    {
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("change tracker unreachable"));
        var schema = Substitute.For<ISchemaContext>();
        schema.CurrentSchema.Returns($"outage_{Guid.NewGuid():N}");
        services.AddSingleton(loggerFactory);
        services.AddSingleton(tracker);
        services.AddSingleton(schema);
    }

    internal static int CountGenerationReadWarnings(ILogger logger)
        => logger.ReceivedCalls().Count(static call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log)
            && call.GetArguments() is [LogLevel.Warning, EventId { Id: 1151 }, ..]);

    [UnitTest]
    public async Task ExecuteAsync_RlsParameterWithoutExactTextForm_DrawsFreshAndNeverStores()
    {
        var rls = Substitute.For<IRowLevelSecurityFilterSource>();
        rls.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new SqlFragment("tenant = @p0", [new object()]));
        var provider = Substitute.For<ITileProvider>();
        provider.GetMvtTileAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(), Arg.Any<TileLimits>(),
                Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>())
            .Returns(SampleMvt);

        var (storage, objects) = CreateFakeStorage();
        using var services = CreateServices(storage, rls);

        await ExecuteTileAsync(services, provider, style: null);
        await ExecuteTileAsync(services, provider, style: null);

        await provider.Received(2).GetMvtTileAsync(
            41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
        objects.Should().BeEmpty();
    }

    [UnitTest]
    public void BuildObjectKey_DifferentRenderOptions_ProducesDistinctKeys()
    {
        var baseParts = new MvtTileCacheKeyParts
        {
            ServiceKey = MvtTileCacheAddress.ServiceKey,
            MatrixSetId = "WebMercatorQuad",
            MetadataEtag = "etag-1",
            Generation = 7,
            ScopeKey = CloudTileCache.FormatScopeKey(null, null),
            LayerKey = MvtTileCacheAddress.LayerKey(41, resourceId: null, storageBindingId: null),
            StorageLayerId = 41,
            Z = 2,
            X = 1,
            Y = 3
        };

        var defaultKey = MvtTileCache.BuildObjectKey(null, baseParts);
        var extentKey = MvtTileCache.BuildObjectKey(null, baseParts with { RenderOptionsFingerprint = MvtTileCache.BuildRenderOptionsFingerprint(new TileOptions { TileExtent = 2048 }) });
        var bufferKey = MvtTileCache.BuildObjectKey(null, baseParts with { RenderOptionsFingerprint = MvtTileCache.BuildRenderOptionsFingerprint(new TileOptions { TileBuffer = 128 }) });
        var simplifyKey = MvtTileCache.BuildObjectKey(null, baseParts with { RenderOptionsFingerprint = MvtTileCache.BuildRenderOptionsFingerprint(new TileOptions { SimplifyZoom = 12 }) });

        new[] { defaultKey, extentKey, bufferKey, simplifyKey }.Should().OnlyHaveUniqueItems();
        TileOperationExecutionCore.BuildSeededMvtObjectKey(null, CreateSeededParts(baseParts, new TileOptions { TileExtent = 2048 }))
            .Should().Be(extentKey);
    }

    private static TileOperationExecutionCore.SeededMvtTileKeyParts CreateSeededParts(
        MvtTileCacheKeyParts parts, TileOptions? tileOptions) => new()
        {
            MatrixSetId = parts.MatrixSetId,
            MetadataEtag = parts.MetadataEtag,
            Generation = parts.Generation,
            ScopeKey = parts.ScopeKey,
            StorageLayerId = parts.StorageLayerId,
            Z = parts.Z,
            X = parts.X,
            Y = parts.Y,
            TileOptions = tileOptions
        };

    [UnitTest]
    public void IsCacheableQuery_AdHocFilters_ReturnsFalse()
    {
        MvtTileCache.IsCacheableQuery(null).Should().BeTrue();
        MvtTileCache.IsCacheableQuery(new FeatureQuery()).Should().BeTrue();
        MvtTileCache.IsCacheableQuery(new FeatureQuery { Where = "status = 'open'" }).Should().BeFalse();
        MvtTileCache.IsCacheableQuery(new FeatureQuery { SqlFilter = new SqlFragment("1=1", []) }).Should().BeFalse();
        MvtTileCache.IsCacheableQuery(new FeatureQuery { EnforcedMaskedFields = ["secret"] }).Should().BeFalse();
    }

    [UnitTest]
    public async Task ExecuteAsync_SecondRequestHitsCacheAndStyleVariantMisses()
    {
        var provider = Substitute.For<ITileProvider>();
        provider.GetMvtTileAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(), Arg.Any<TileLimits>(),
                Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>())
            .Returns(SampleMvt);

        var (storage, objects) = CreateFakeStorage();
        using var services = CreateServices(storage);

        await ExecuteTileAsync(services, provider, style: null);
        await ExecuteTileAsync(services, provider, style: null);
        await provider.Received(1).GetMvtTileAsync(
            41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
        objects.Should().ContainSingle();

        await ExecuteTileAsync(services, provider, style: "night");
        await provider.Received(2).GetMvtTileAsync(
            41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
        objects.Should().HaveCount(2);
    }

    [UnitTest]
    public async Task ExecuteAsync_SourceBackedLayer_RendersEveryRequestAndStoresNothing()
    {
        var provider = Substitute.For<ITileProvider>();
        provider.GetMvtTileAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(), Arg.Any<TileLimits>(),
                Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>())
            .Returns(SampleMvt);
        var (storage, objects) = CreateFakeStorage();
        using var services = CreateServices(storage, bindingOptions: SourceBackedBinding);

        await ExecuteTileAsync(services, provider, style: null);
        await ExecuteTileAsync(services, provider, style: null);

        objects.Should().BeEmpty();
        await provider.Received(2).GetMvtTileAsync(
            41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ExecuteAsync_ScopedPublicationFilter_BypassesSharedMvtCache()
    {
        var provider = Substitute.For<ITileProvider>();
        provider.GetMvtTileAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(), Arg.Any<TileLimits>(),
                Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>())
            .Returns(SampleMvt);

        var (storage, objects) = CreateFakeStorage();
        using var services = CreateServices(storage);
        var filteredLayer = new MetadataV2Layer
        {
            ResourceId = "res-1",
            PermanentFilter = new MetadataV2PermanentFilter
            {
                Expression = "status = 'open'",
                Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
            }
        };

        using (LayerDefinitionFilterScope.Push(filteredLayer))
        {
            await ExecuteTileAsync(services, provider, style: null);
            await ExecuteTileAsync(services, provider, style: null);
        }

        objects.Should().BeEmpty();
        await provider.Received(2).GetMvtTileAsync(
            41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
    }

    private static async Task ExecuteTileAsync(ServiceProvider services, ITileProvider provider, string? style)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        if (style is not null)
        {
            context.Request.QueryString = new QueryString($"?style={style}");
        }

        var snapshot = await services.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(CancellationToken.None);
        var resource = snapshot.Index.ResourcesByStorageLayerId[41];
        var query = await VectorTileQuery.ForLayerAsync(context, new TileLayerSource(resource, null), new FeatureQuery());

        var result = await VectorTileExecution.ExecuteAsync(
            context,
            provider,
            storageLayerId: 41,
            tileCol: 0,
            tileRow: 0,
            zoomLevel: 0,
            query,
            new TileOptions(),
            new TileLimits(),
            CancellationToken.None,
            serviceId: "OgcApiTiles",
            layerId: "parcels",
            tileMatrixSetId: "WebMercatorQuad");
        result.Should().NotBeNull();
    }

    private static readonly Dictionary<string, JsonElement> SourceBackedBinding =
        new() { [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement(true) };

    private static ServiceProvider CreateServices(
        ICloudFileStorage storage,
        IRowLevelSecurityFilterSource? rlsSource = null,
        IReadOnlyDictionary<string, JsonElement>? bindingOptions = null)
    {
        var services = CreateServiceCollection(storage, bindingOptions);
        if (rlsSource is not null)
        {
            services.AddSingleton(rlsSource);
        }
        return services.BuildServiceProvider();
    }

    private static ServiceCollection CreateServiceCollection(
        ICloudFileStorage storage,
        IReadOnlyDictionary<string, JsonElement>? bindingOptions = null)
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "parcels", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-1", "res-1", "parcels", storageLayerId: 41, options: bindingOptions)
            .AddService("svc-1", "parcels", protocols: [ServiceProtocols.OgcApiTiles])
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: 0)
            .BuildProvider();

        var services = new ServiceCollection();
        services.AddSingleton(storage);
        services.AddSingleton(Options.Create(new CloudStorageOptions { Enabled = true }));
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        return services;
    }

    internal static (ICloudFileStorage Storage, ConcurrentDictionary<string, (byte[] Data, string ContentType)> Objects) CreateFakeStorage()
    {
        var objects = new ConcurrentDictionary<string, (byte[] Data, string ContentType)>(StringComparer.Ordinal);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.ArgAt<string>(0);
                return Task.FromResult(objects.TryGetValue(key, out var entry)
                    ? ToCloudFile(key, entry.Data.LongLength, entry.ContentType)
                    : null);
            });
        storage.DownloadBytesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(objects.TryGetValue(call.ArgAt<string>(0), out var entry) ? entry.Data : null));
        storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var req = call.ArgAt<FileUploadRequest>(0);
                using var ms = new MemoryStream();
                await req.Content.CopyToAsync(ms);
                var key = req.ObjectKeyOverride ?? req.FileName;
                var data = ms.ToArray();
                objects[key] = (data, req.ContentType);
                return UploadResult.CreateSuccess(ToCloudFile(key, data.LongLength, req.ContentType));
            });
        return (storage, objects);
    }

    private static CloudFile ToCloudFile(string key, long size, string contentType) => new()
    {
        FileId = key,
        FileName = Path.GetFileName(key),
        StoragePath = key,
        ContentType = contentType,
        SizeBytes = size,
        ETag = "etag-1",
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        UploadedAt = DateTimeOffset.UtcNow,
        Provider = CloudStorageProvider.Local
    };
}
