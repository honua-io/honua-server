// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class TileOperationProviderRoutingTests
{
    [Theory]
    [InlineData("seed", null, 41)]
    [InlineData("seed", "routed", 0)]
    [InlineData("warm", "routed", 0)]
    [InlineData("archive", "routed", 0)]
    [InlineData("publish", "routed", 0)]
    public async Task Execute_SourceBackedLayer_UsesBoundProviderAndStorageId(string operation, string? serviceId, int layerId)
    {
        var fallback = Substitute.For<ITileProvider>();
        var routed = Substitute.For<ITileProvider>();
        routed.GetMvtTileAsync(41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
                Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>())
            .Returns([1, 2, 3]);
        using var services = CreateServices(fallback, routed);
        var core = CreateCore(services);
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

        var result = await core.ExecuteAsync(
            TileOperationProgress.CreateInitial("routed-job", operation, serviceId, layerId, "WebMercatorQuad"),
            request, services, CancellationToken.None);

        await routed.Received(1).GetMvtTileAsync(41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
        fallback.ReceivedCalls().Should().BeEmpty();
        if (operation is "seed" or "warm")
        {
            result.Status.Should().Be(OperationStatus.Completed);
        }
        else
        {
            // Generation succeeded; this fixture deliberately stops at the upload boundary.
            result.ArchiveSizeBytes.Should().BeGreaterThan(0);
            result.ErrorMessage.Should().Contain("Cloud storage is not configured");
        }
    }

    [Fact]
    public async Task Execute_RoutedProviderWithoutTiles_RejectsBeforePrimaryProviderIsCalled()
    {
        var fallback = Substitute.For<ITileProvider>();
        using var services = CreateServices(fallback, routed: null);
        var request = new TileOperationStartRequest
        {
            Operation = "seed",
            ServiceId = "routed",
            LayerId = 0,
            MinZoom = 0,
            MaxZoom = 0,
            TileMatrixSetId = "WebMercatorQuad"
        };

        var result = await CreateCore(services).ExecuteAsync(
            TileOperationProgress.CreateInitial("unsupported-job", "seed", "routed", 0, "WebMercatorQuad"),
            request, services, CancellationToken.None);

        result.Status.Should().Be(OperationStatus.Failed);
        result.ErrorMessage.Should().Contain("does not support vector tile generation");
        fallback.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task TileCacheTargetResolver_WholeServiceSkipsDisabledLayer_WhileNamedLayerIsKeptForRejection()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddConnection("connection", "routed", provider: DataProviderNames.Postgis)
            .AddResource("res-enabled", "enabled")
            .AddStorageBinding("bind-enabled", "res-enabled", "public.enabled", connectionId: "connection", storageLayerId: 41)
            .AddResource("res-disabled", "disabled")
            .AddStorageBinding("bind-disabled", "res-disabled", "public.disabled", connectionId: "connection", storageLayerId: 42)
            .AddService("service", "svc")
            .AddPublication("pub-enabled", "service", "res-enabled", layerIndex: 0, storageBindingId: "bind-enabled")
            .AddPublication("pub-disabled", "service", "res-disabled", layerIndex: 1, storageBindingId: "bind-disabled")
            .BuildProvider();
        var current = await graph.GetCurrentAsync();
        var disabled = current.Graph.Publications.Select(p =>
            p.Metadata.Id == "pub-disabled"
                ? p with { Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired } }
                : p).ToArray();
        var provider = Substitute.For<IMetadataV2GraphProvider>();
        provider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(current.Graph with { Publications = disabled }, "etag", DateTimeOffset.UtcNow));

        var wholeService = await TileCacheTargetResolver.ResolveLayerIdsAsync(
            new TileOperationStartRequest { Operation = "seed", ServiceId = "svc" }, provider, CancellationToken.None);
        var namedDisabled = await TileCacheTargetResolver.ResolveLayerIdsAsync(
            new TileOperationStartRequest { Operation = "seed", ServiceId = "svc", LayerId = 1 }, provider, CancellationToken.None);

        wholeService.Should().Equal(0);
        namedDisabled.Should().Equal(1);
    }

    [Fact]
    public async Task Execute_ServiceWideSeed_ResolvesEachLayerBindingIndependently()
    {
        var fallback = Substitute.For<ITileProvider>();
        var first = Substitute.For<ITileProvider>();
        var second = Substitute.For<ITileProvider>();
        using var services = CreateServices(fallback, first, new TileStorageSetup { SecondLayerProvider = second });
        var request = new TileOperationStartRequest { Operation = "seed", ServiceId = "routed", MinZoom = 0, MaxZoom = 0, TileMatrixSetId = "WebMercatorQuad" };

        var result = await CreateCore(services).ExecuteAsync(
            TileOperationProgress.CreateInitial("service-job", "seed", "routed", null, "WebMercatorQuad"),
            request, services, CancellationToken.None);

        result.Status.Should().Be(OperationStatus.Completed);
        await first.Received(1).GetMvtTileAsync(41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
        await second.Received(1).GetMvtTileAsync(42, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
        fallback.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task Execute_BareLayerIdMatchingAnotherLayersIndex_IsTheStorageLayerId()
    {
        var fallback = Substitute.For<ITileProvider>();
        var first = Substitute.For<ITileProvider>();
        var second = Substitute.For<ITileProvider>();
        using var services = CreateServices(
            fallback, first, new TileStorageSetup { SecondLayerProvider = second, SecondLayerIndexIsStorageId = true });
        var request = new TileOperationStartRequest
        {
            Operation = "seed",
            LayerId = 41,
            MinZoom = 0,
            MaxZoom = 0,
            TileMatrixSetId = "WebMercatorQuad"
        };

        var result = await CreateCore(services).ExecuteAsync(
            TileOperationProgress.CreateInitial("storage-job", "seed", null, 41, "WebMercatorQuad"),
            request, services, CancellationToken.None);

        result.Status.Should().Be(OperationStatus.Completed);
        await first.Received(1).GetMvtTileAsync(41, 0, 0, 0, Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(),
            Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>());
        second.ReceivedCalls().Should().BeEmpty("41 is the other layer's service index, not its storage layer id");
        fallback.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(null, 41, null)]
    [InlineData("routed", 0, "publication")]
    [InlineData("routed", 7, "publication-filtered")]
    public async Task Execute_StoragePublishedAsTwoLayers_BindsOnlyALayerTheRequestNames(
        string? serviceId, int layerId, string? namedLayerId)
    {
        using var services = CreateServices(
            Substitute.For<ITileProvider>(), Substitute.For<ITileProvider>(), new TileStorageSetup { PublishedTwice = true });
        var request = new TileOperationStartRequest
        {
            Operation = "archive",
            ServiceId = serviceId,
            LayerId = layerId,
            MinZoom = 0,
            MaxZoom = 0,
            TileMatrixSetId = "WebMercatorQuad"
        };

        await CreateCore(services).ExecuteAsync(
            TileOperationProgress.CreateInitial("shared-job", "archive", serviceId, layerId, "WebMercatorQuad"),
            request, services, CancellationToken.None);

        var provider = services.GetRequiredService<IBindableTileProvider>();
        provider.Received(1).CreateTileProviderForBinding(
            Arg.Is<FeatureProviderBinding>(binding => (binding.NamedLayer == null ? null : binding.NamedLayer.Metadata.Id) == namedLayerId));
    }

    [UnitTheory]
    [InlineData("purge")]
    [InlineData("invalidate")]
    public async Task Execute_UnscopedInvalidation_EvictsVectorTiles(string operation)
    {
        using var services = CreateServices(Substitute.For<ITileProvider>(), routed: null);
        var outputCache = Substitute.For<IOutputCacheStore>();
        var request = new TileOperationStartRequest { Operation = operation, TileMatrixSetId = "WebMercatorQuad" };

        var result = await CreateCore(services, outputCache).ExecuteAsync(
            TileOperationProgress.CreateInitial("global-job", operation, null, null, "WebMercatorQuad"),
            request, services, CancellationToken.None);

        result.Status.Should().Be(OperationStatus.Completed);
        await outputCache.Received(1).EvictByTagAsync("mvt-tiles", Arg.Any<CancellationToken>());
        await outputCache.Received(1).EvictByTagAsync("tiles", Arg.Any<CancellationToken>());
    }

    private sealed record TileStorageSetup
    {
        public ITileProvider? SecondLayerProvider { get; init; }

        public bool SecondLayerIndexIsStorageId { get; init; }

        public bool PublishedTwice { get; init; }
    }

    private static TileOperationExecutionCore CreateCore(ServiceProvider services, IOutputCacheStore? outputCache = null) => new(
        Substitute.For<IUniversalProgressStore>(),
        new OutputCacheInvalidationService(outputCache, null, null,
            services.GetRequiredService<IServiceScopeFactory>(), null,
            NullLogger<OutputCacheInvalidationService>.Instance),
        Options.Create(new TileOptions()), Options.Create(new LimitsOptions()), NullLogger.Instance, 100);

    private static ServiceProvider CreateServices(
        ITileProvider fallback, ITileProvider? routed, TileStorageSetup? setup = null)
    {
        setup ??= new TileStorageSetup();
        var graphBuilder = new TestMetadataV2GraphBuilder()
            .AddConnection("connection", "routed", provider: DataProviderNames.Postgis)
            .AddResource("resource", "routed-layer")
            .AddStorageBinding("binding", "resource", "public.routed", connectionId: "connection", storageLayerId: 41)
            .AddService("service", "routed")
            .AddPublication("publication", "service", "resource", layerIndex: 0, storageBindingId: "binding");
        if (setup.SecondLayerProvider is not null)
        {
            graphBuilder.AddResource("resource-2", "other-layer")
                .AddStorageBinding("binding-2", "resource-2", "public.other", connectionId: "connection", storageLayerId: 42)
                .AddPublication("publication-2", "service", "resource-2", layerIndex: setup.SecondLayerIndexIsStorageId ? 41 : 1, storageBindingId: "binding-2");
        }

        var services = new ServiceCollection();
        if (setup.PublishedTwice)
        {
            graphBuilder.AddPublication("publication-filtered", "service", "resource", layerIndex: 7, storageBindingId: "binding");
        }

        var graph = graphBuilder.BuildProvider();
        var provider = routed is null
            ? Substitute.For<IFeatureDataProvider>()
            : Substitute.For<IFeatureDataProvider, IBindableTileProvider>();
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        if (routed is not null)
        {
            services.AddSingleton((IBindableTileProvider)provider);
            ((IBindableTileProvider)provider).CreateTileProviderForBinding(Arg.Any<FeatureProviderBinding>())
                .Returns(call => ((FeatureProviderBinding)call[0]).StorageBinding.Metadata.Id == "binding-2" ? setup.SecondLayerProvider! : routed);
        }
        var connections = Substitute.For<ISecureConnectionRegistry>();
        connections.GetConnectionAsync("connection", Arg.Any<CancellationToken>()).Returns(new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Name = "routed",
            Host = "provider.example.test",
            Port = 5432,
            DatabaseName = "spatial",
            Username = "honua",
            Provider = DataProviderNames.Postgis,
            SecretRef = "env:HONUA_TEST_PROVIDER",
            SecretType = "environment",
            CreatedBy = "test"
        });
        services.AddSingleton<IMetadataV2GraphProvider>(graph);
        services.AddSingleton(fallback);
        services.AddSingleton(new FeatureProviderQueryRouter(connections, new FeatureDataProviderRegistry([provider])));
        services.AddSingleton(Options.Create(new CloudStorageOptions()));
        return services.BuildServiceProvider();
    }
}
