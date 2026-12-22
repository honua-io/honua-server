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
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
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
            ServiceKey = "svc",
            MatrixSetId = "WebMercatorQuad",
            MetadataEtag = "etag-1",
            Generation = 1,
            ScopeKey = CloudTileCache.FormatScopeKey(null, null),
            LayerId = 0,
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

    private static Task<TileOperationProgress> ExecuteOperationAsync(ServiceProvider services, string operation)
    {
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
            ServiceId = null,
            LayerId = 41,
            MinZoom = 0,
            MaxZoom = 0,
            MaxTiles = 1,
            TileMatrixSetId = "WebMercatorQuad"
        };
        return core.ExecuteAsync(
            TileOperationProgress.CreateInitial($"{operation}-job", operation, null, 41, "WebMercatorQuad"),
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
