// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Zarr;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Protocol(TestProtocols.Zarr)]
public sealed class ZarrTileServiceWave4Tests
{
    private const int TestLayerIndex = 7;

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData(1)]
    [InlineData(11)]
    [InlineData(100_000_000)]
    [InlineData(int.MaxValue)]
    public async Task HandleAsync_ZoomOutsideConfiguredRange_ReturnsBadRequestBeforeRegistryLookup(int zoom)
    {
        var store = Substitute.For<IZarrStore>();
        var registry = Substitute.For<ITileMatrixSetRegistry>();
        var limits = new LimitsOptions
        {
            Tiles = new TileLimits { MinTileZoom = 2, MaxTileZoom = 10 }
        };

        using var provider = BuildServices(store, registry, limits);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IZarrTileService>();
        var context = CreateHttpContext(scope.ServiceProvider);

        var result = await service.HandleAsync(context, TestLayerIndex, TileMatrixSetRegistry.WebMercatorQuadId, zoom, 0, 0, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        registry.DidNotReceive().TryGetGeometry(Arg.Any<string>(), Arg.Any<int>(), out Arg.Any<GridGeometry?>());
        await store.DidNotReceive().ListByLayerAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task HandleAsync_ConfiguredMaxTileZoomAboveSupportedCap_ClampsToMaxSupportedZoomLevel()
    {
        var store = Substitute.For<IZarrStore>();
        var registry = Substitute.For<ITileMatrixSetRegistry>();
        var limits = new LimitsOptions
        {
            Tiles = new TileLimits { MinTileZoom = 0, MaxTileZoom = TileMath.MaxSupportedZoomLevel + 1 }
        };

        using var provider = BuildServices(store, registry, limits);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IZarrTileService>();
        var context = CreateHttpContext(scope.ServiceProvider);

        var result = await service.HandleAsync(
            context,
            TestLayerIndex,
            TileMatrixSetRegistry.WebMercatorQuadId,
            TileMath.MaxSupportedZoomLevel + 1,
            0,
            0,
            CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        registry.DidNotReceive().TryGetGeometry(Arg.Any<string>(), Arg.Any<int>(), out Arg.Any<GridGeometry?>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task HandleAsync_ValidZoom_PassesConfiguredMaxZoomInsteadOfCallerZoomToRegistry()
    {
        var store = CreateStoreWithMetadata(srid: 3857);
        var registry = Substitute.For<ITileMatrixSetRegistry>();
        registry.TryGetGeometry(Arg.Any<string>(), Arg.Any<int>(), out Arg.Any<GridGeometry?>()).Returns(false);
        var limits = new LimitsOptions
        {
            Tiles = new TileLimits { MinTileZoom = 0, MaxTileZoom = 12 }
        };

        using var provider = BuildServices(store, registry, limits);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IZarrTileService>();
        var context = CreateHttpContext(scope.ServiceProvider);

        await service.HandleAsync(context, TestLayerIndex, TileMatrixSetRegistry.WebMercatorQuadId, 3, 0, 0, CancellationToken.None);

        registry.Received(1).TryGetGeometry(TileMatrixSetRegistry.WebMercatorQuadId, 12, out Arg.Any<GridGeometry?>());
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData(TileMatrixSetRegistry.WebMercatorQuadId, 3857, 1, 2, 0)]
    [InlineData(TileMatrixSetRegistry.WebMercatorQuadId, 3857, 1, 0, 2)]
    [InlineData(TileMatrixSetRegistry.WorldCrs84QuadId, 4326, 0, 2, 0)]
    [InlineData(TileMatrixSetRegistry.WorldCrs84QuadId, 4326, 0, 0, 1)]
    public async Task HandleAsync_TileCoordinatesExceedingMatrixBounds_ReturnsBadRequest(
        string tileMatrixSetId,
        int srid,
        int z,
        int x,
        int y)
    {
        var store = CreateStoreWithMetadata(srid);
        var registry = new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions());
        var limits = new LimitsOptions
        {
            Tiles = new TileLimits { MinTileZoom = 0, MaxTileZoom = 10 }
        };

        using var provider = BuildServices(store, registry, limits);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IZarrTileService>();
        var context = CreateHttpContext(scope.ServiceProvider);

        var result = await service.HandleAsync(context, TestLayerIndex, tileMatrixSetId, z, x, y, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static DefaultHttpContext CreateHttpContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static IZarrStore CreateStoreWithMetadata(int srid)
    {
        var store = Substitute.For<IZarrStore>();
        var registration = new ZarrRegistration
        {
            Id = 1,
            LayerId = TestLayerIndex,
            Name = "test-zarr",
            Provider = CloudStorageProvider.Local,
            Bucket = "bucket",
            RootPath = "root",
            CreatedAt = DateTimeOffset.UnixEpoch,
            Metadata = new ZarrStoreMetadata(
                ZarrFormatVersion.V2,
                srid,
                new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = srid },
                [],
                PrimaryVariable: "temperature",
                SpatialXDimension: "x",
                SpatialYDimension: "y",
                TemporalDimension: null)
        };

        store.ListByLayerAsync(TestLayerIndex, Arg.Any<CancellationToken>()).Returns([registration]);
        return store;
    }

    private static ServiceProvider BuildServices(
        IZarrStore store,
        ITileMatrixSetRegistry registry,
        LimitsOptions limits)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-zarr", "zarr-layer", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("binding-zarr", "res-zarr", "test.zarr", storageLayerId: TestLayerIndex, storageType: MetadataV2StorageType.Zarr)
            .AddService("svc-zarr", "zarr-service")
            .AddPublication("pub-zarr", "svc-zarr", "res-zarr", layerIndex: TestLayerIndex, storageBindingId: "binding-zarr")
            .Build();

        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer
            .AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<MetadataV2Layer>(),
                Arg.Any<MetadataV2Object>(),
                Arg.Any<MetadataV2Service?>(),
                Arg.Any<AuthorizationOperation>(),
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IMetadataV2GraphProvider>(_ => new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(authorizer);
        services.AddSingleton(registry);
        services.AddSingleton(Options.Create(limits));
        services.AddZarrServices();
        services.AddSingleton(store);
        return services.BuildServiceProvider();
    }
}
