// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin.TileOperations;

[Protocol(TestProtocols.Admin)]
public sealed class TileSeedCachePersistenceTests
{
    private static readonly byte[] SampleMvt = [10, 4, 1, 2, 3, 4];

    [UnitTest]
    public async Task Execute_SeedWithCloudStorage_WritesRenderedMvtBytesToCache()
    {
        var provider = CreateTileProvider(SampleMvt);
        var (storage, objects) = CreateFakeStorage();
        using var services = CreateEnabledServices(provider, storage);

        var result = await ExecuteOperationAsync(services, "seed");

        result.Status.Should().Be(OperationStatus.Completed, result.ErrorMessage);
        result.SuccessfulTiles.Should().Be(1);
        objects.Should().ContainSingle();
        var (key, entry) = objects.Single();
        key.Should().EndWith("/0/0/0.mvt");
        entry.Data.Should().Equal(SampleMvt);
        entry.ContentType.Should().Be("application/vnd.mapbox-vector-tile");
        entry.Metadata.Should().Contain("operation", "seed");
        await provider.Received(1).GetMvtTileAsync(
            41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ExecuteAsync_SeedWhileChangeTrackerFails_LogsWarningAndCompletes()
    {
        var (storage, _) = CreateFakeStorage();
        var logger = Substitute.For<ILogger>();
        using var services = BuildServices(
            CreateTileProvider(SampleMvt),
            storage,
            new TileStorageScenario { Configure = collection => MvtTileCacheTests.AddFailingChangeTracker(collection, logger) });

        var result = await ExecuteOperationAsync(services, "seed");

        result.Status.Should().Be(OperationStatus.Completed, result.ErrorMessage);
        MvtTileCacheTests.CountGenerationReadWarnings(logger).Should().Be(1);
    }

    [UnitTest]
    public async Task Execute_WarmAfterSeed_HitsCacheWithoutReRendering()
    {
        var provider = CreateTileProvider(SampleMvt);
        var (storage, _) = CreateFakeStorage();
        using var services = CreateEnabledServices(provider, storage);

        var seedResult = await ExecuteOperationAsync(services, "seed");
        seedResult.Status.Should().Be(OperationStatus.Completed, seedResult.ErrorMessage);
        provider.ClearReceivedCalls();

        var warmResult = await ExecuteOperationAsync(services, "warm");

        warmResult.Status.Should().Be(OperationStatus.Completed);
        warmResult.SuccessfulTiles.Should().Be(1);
        await provider.DidNotReceiveWithAnyArgs().GetMvtTileAsync(
            default, default, default, default, default, default!, default!, default, default);
    }

    // The addresses are the ones the /tiles, VectorTileServer and OGC API Tiles routes pass.
    [UnitTheory]
    [InlineData("FeatureServer", "41", null)]
    [InlineData("seeded-public-name", "0", null)]
    [InlineData("OgcApiTiles", "seeded-layer", "WebMercatorQuad")]
    public async Task ExecuteAsync_TileSeededForAService_IsServedOnEveryTileRoute(
        string routeServiceId, string routeLayerId, string? tileMatrixSetId)
    {
        var provider = CreateTileProvider(SampleMvt);
        var (storage, _) = CreateFakeStorage();
        using var services = CreateEnabledServices(provider, storage);
        var seedResult = await ExecuteOperationAsync(services, "seed", serviceId: "seeded");
        seedResult.Status.Should().Be(OperationStatus.Completed, seedResult.ErrorMessage);
        provider.ClearReceivedCalls();

        var snapshot = await services.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync(CancellationToken.None);
        var result = await RequestTileAsync(
            services, SeededLayer(snapshot),
            new TileRouteAddress(routeServiceId, routeLayerId, tileMatrixSetId));

        result.Should().BeOfType<FileContentHttpResult>().Which.FileContents.ToArray().Should().Equal(SampleMvt);
        await provider.DidNotReceiveWithAnyArgs().GetMvtTileAsync(
            default, default, default, default, default, default!, default!, default, default);
    }

    [UnitTheory]
    [InlineData("resource")]
    [InlineData("storage binding")]
    public async Task ExecuteAsync_AnotherLayerWithTheSeededStorageLayerId_IsRenderedNotServedFromTheSeed(string differingId)
    {
        var provider = CreateTileProvider(SampleMvt);
        var (storage, _) = CreateFakeStorage();
        using var services = CreateEnabledServices(provider, storage);
        (await ExecuteOperationAsync(services, "seed", serviceId: "seeded")).Status.Should().Be(OperationStatus.Completed);
        provider.ClearReceivedCalls();

        var snapshot = await services.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync(CancellationToken.None);
        var seeded = SeededLayer(snapshot);
        var requested = differingId == "resource"
            ? seeded with { Resource = seeded.Resource with { Metadata = seeded.Resource.Metadata with { Id = "other-resource" } } }
            : seeded with { StorageBindingId = "other-connection-binding" };
        await RequestTileAsync(services, requested);

        await provider.ReceivedWithAnyArgs(1).GetMvtTileAsync(
            default, default, default, default, default, default!, default!, default, default);
    }

    [UnitTest]
    public void LayerKey_IdsContainingTheSeparator_ProduceDistinctKeys()
        => MvtTileCacheAddress.LayerKey(41, "parcels:east", "binding")
            .Should().NotBe(MvtTileCacheAddress.LayerKey(41, "parcels", "east:binding"));

    [UnitTest]
    public async Task For_TwoPublicationsOfOneResourceOverDifferentBindings_KeepsTheirBindings()
    {
        var snapshot = await new TestMetadataV2GraphBuilder()
            .AddConnection("east", "east", provider: DataProviderNames.Postgis)
            .AddConnection("west", "west", provider: DataProviderNames.Postgis)
            .AddResource("resource", "parcels")
            .AddStorageBinding("east-binding", "resource", "public.parcels", connectionId: "east", storageLayerId: 41)
            .AddStorageBinding("west-binding", "resource", "public.parcels", connectionId: "west", storageLayerId: 41)
            .AddService("service", "parcels")
            .AddPublication("east-layer", "service", "resource", layerIndex: 0, storageBindingId: "east-binding")
            .AddPublication("west-layer", "service", "resource", layerIndex: 1, storageBindingId: "west-binding")
            .BuildProvider()
            .GetCurrentAsync(CancellationToken.None);

        snapshot.PublicationsForService("service")
            .Select(publication => TileLayerSource.For(snapshot, publication, snapshot.ResolveResource(publication)!).StorageBindingId)
            .Should().BeEquivalentTo("east-binding", "west-binding");
    }

    private static TileLayerSource SeededLayer(MetadataV2GraphSnapshot snapshot)
    {
        var publication = snapshot.PublicationsForService("service").Single();
        return TileLayerSource.For(snapshot, publication, snapshot.ResolveResource(publication)!);
    }

    private static async Task<IResult> RequestTileAsync(
        ServiceProvider services, TileLayerSource layer, TileRouteAddress route = default)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        var query = await VectorTileQuery.ForLayerAsync(context, layer, VectorTileExecution.CreateQuery(4326));
        return await VectorTileExecution.ExecuteAsync(
            context, services.GetRequiredService<ITileProvider>(), storageLayerId: 41, tileCol: 0, tileRow: 0, zoomLevel: 0, query,
            new TileOptions(), new TileLimits(), CancellationToken.None,
            serviceId: route.ServiceId, layerId: route.LayerId, tileMatrixSetId: route.TileMatrixSetId);
    }

    private readonly record struct TileRouteAddress(string? ServiceId, string? LayerId, string? TileMatrixSetId);

    [UnitTest]
    public async Task Execute_SeedWithDisabledStorage_CompletesWithoutWriting()
    {
        var provider = CreateTileProvider(SampleMvt);
        var (storage, objects) = CreateFakeStorage();
        using var services = CreateDisabledServices(provider, storage);

        var result = await ExecuteOperationAsync(services, "seed");

        result.Status.Should().Be(OperationStatus.Completed, result.ErrorMessage);
        result.SuccessfulTiles.Should().Be(1);
        objects.Should().BeEmpty();
        result.Warnings.Should().ContainSingle(warning =>
            warning.Contains("not configured or enabled", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTheory]
    [InlineData("seed")]
    [InlineData("warm")]
    public async Task Execute_SeedOrWarmWhenStorageUploadFails_MarksTileAsFailed(string operation)
    {
        var provider = CreateTileProvider(SampleMvt);
        var (storage, objects) = CreateFakeStorage();
        storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<UploadResult>>(_ => throw new IOException("simulated object store failure"));
        using var services = CreateEnabledServices(provider, storage);

        var result = await ExecuteOperationAsync(services, operation);

        result.Status.Should().Be(OperationStatus.Failed);
        result.FailedTiles.Should().Be(1);
        result.SuccessfulTiles.Should().Be(0);
        objects.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("seed")]
    [InlineData("warm")]
    public async Task Execute_SourceBackedLayer_CompletesWithoutWritingAndSaysSo(string operation)
    {
        var provider = CreateTileProvider(SampleMvt);
        var (storage, objects) = CreateFakeStorage();
        using var services = BuildServices(provider, storage, new TileStorageScenario { ConnectionId = "connection" });

        var result = await ExecuteOperationAsync(services, operation);

        result.Status.Should().Be(OperationStatus.Completed, result.ErrorMessage);
        objects.Should().BeEmpty();
        result.Warnings.Should().ContainSingle(warning => warning.Contains("source table", StringComparison.Ordinal));
    }

    [UnitTest]
    public void BuildSeededMvtObjectKey_DifferentGenerationOrScope_ProducesDistinctKeys()
    {
        var parts = new TileOperationExecutionCore.SeededMvtTileKeyParts
        {
            MatrixSetId = "WebMercatorQuad",
            MetadataEtag = "etag-1",
            Generation = 1,
            ScopeKey = CloudTileCache.FormatScopeKey(null, null),
            StorageLayerId = 41,
            Z = 2,
            X = 1,
            Y = 3
        };
        var options = new CloudStorageOptions { Enabled = true };
        var baseline = TileOperationExecutionCore.BuildSeededMvtObjectKey(options, parts);

        TileOperationExecutionCore.BuildSeededMvtObjectKey(options, parts with { Generation = 2 }).Should().NotBe(baseline);
        TileOperationExecutionCore.BuildSeededMvtObjectKey(options, parts with { ScopeKey = "t:0:|s:3:alt" }).Should().NotBe(baseline);
        TileOperationExecutionCore.BuildSeededMvtObjectKey(options, parts with { MatrixSetId = "WorldCRS84Quad" }).Should().NotBe(baseline);
    }

    private static ITileProvider CreateTileProvider(byte[] payload)
    {
        var provider = Substitute.For<ITileProvider>();
        provider.GetMvtTileAsync(41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
                Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>())
            .Returns(payload);
        return provider;
    }

    // Within a service the layer is addressed by its index, otherwise by its storage layer id.
    private static Task<TileOperationProgress> ExecuteOperationAsync(
        ServiceProvider services, string operation, string? serviceId = null)
        => ExecuteOperationAsync(services, operation, (serviceId, serviceId is null ? 41 : 0));

    internal static Task<TileOperationProgress> ExecuteOperationAsync(
        IServiceProvider services, string operation, (string? ServiceId, int LayerId) target)
    {
        var (serviceId, layerId) = target;
        var core = new TileOperationExecutionCore(
            Substitute.For<IUniversalProgressStore>(),
            new OutputCacheInvalidationService(null, null, null,
                services.GetRequiredService<IServiceScopeFactory>(), null,
                NullLogger<OutputCacheInvalidationService>.Instance),
            Options.Create(new TileOptions()),
            Options.Create(new LimitsOptions()),
            NullLogger.Instance,
            100);
        var request = new TileOperationStartRequest
        {
            Operation = operation,
            ServiceId = serviceId,
            LayerId = layerId,
            MinZoom = 0,
            MaxZoom = 0,
            MaxTiles = 1,
            TileMatrixSetId = "WebMercatorQuad"
        };
        return core.ExecuteAsync(
            TileOperationProgress.CreateInitial($"{operation}-job", operation, serviceId, layerId, "WebMercatorQuad"),
            request,
            services,
            CancellationToken.None);
    }

    private static ServiceProvider CreateEnabledServices(ITileProvider provider, ICloudFileStorage storage)
        => BuildServices(provider, storage, new TileStorageScenario());

    private static ServiceProvider CreateDisabledServices(ITileProvider provider, ICloudFileStorage storage)
        => BuildServices(provider, storage, new TileStorageScenario { CacheEnabled = false });

    private sealed record TileStorageScenario
    {
        public bool CacheEnabled { get; init; } = true;

        // Set for a layer read from a customer's table through a data connection.
        public string? ConnectionId { get; init; }

        public Action<IServiceCollection>? Configure { get; init; }
    }

    private static ServiceProvider BuildServices(
        ITileProvider provider,
        ICloudFileStorage storage,
        TileStorageScenario scenario)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddConnection("connection", "seeded", provider: DataProviderNames.Postgis)
            .AddResource("resource", "seeded-layer")
            .AddStorageBinding("binding", "resource", "public.seeded", connectionId: scenario.ConnectionId, storageLayerId: 41)
            .AddService("service", "seeded")
            .AddPublication("publication", "service", "resource", layerIndex: 0, storageBindingId: "binding")
            .BuildProvider();
        var dataProvider = Substitute.For<IFeatureDataProvider, IBindableTileProvider>();
        dataProvider.ProviderName.Returns(DataProviderNames.Postgis);
        dataProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        ((IBindableTileProvider)dataProvider).CreateTileProviderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(provider);
        var connections = Substitute.For<ISecureConnectionRegistry>();
        connections.GetConnectionAsync("connection", Arg.Any<CancellationToken>()).Returns(new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Name = "seeded",
            Host = "provider.example.test",
            Port = 5432,
            DatabaseName = "spatial",
            Username = "honua",
            Provider = DataProviderNames.Postgis,
            SecretRef = "env:HONUA_TEST_PROVIDER",
            SecretType = "environment",
            CreatedBy = "test"
        });
        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(graph);
        services.AddSingleton(provider);
        services.AddSingleton(new FeatureProviderQueryRouter(connections, new FeatureDataProviderRegistry([dataProvider])));
        services.AddSingleton(storage);
        services.AddSingleton(Options.Create(new CloudStorageOptions { Enabled = scenario.CacheEnabled }));
        scenario.Configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed record StoredTile(byte[] Data, string ContentType, ImmutableDictionary<string, string> Metadata);

    private static (ICloudFileStorage Storage, Dictionary<string, StoredTile> Objects) CreateFakeStorage()
    {
        var objects = new Dictionary<string, StoredTile>(StringComparer.Ordinal);
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.Arg<string>();
                return Task.FromResult(objects.TryGetValue(key, out var entry)
                    ? ToCloudFile(key, entry.Data.LongLength, entry.ContentType)
                    : null);
            });
        storage.DownloadBytesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(objects.TryGetValue(call.Arg<string>(), out var entry) ? entry.Data : null));
        storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var req = call.Arg<FileUploadRequest>();
                using var buffer = new MemoryStream();
                await req.Content.CopyToAsync(buffer);
                var key = req.ObjectKeyOverride ?? req.FileName;
                var data = buffer.ToArray();
                objects[key] = new StoredTile(data, req.ContentType, req.Metadata);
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
