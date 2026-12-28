// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Zarr;
using Honua.Server.Features.Protocols.Zarr.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Protocol(TestProtocols.Zarr)]
public sealed class GeoZarrMultiscaleTileTests
{
    private const int LayerIndex = 7;
    private const string StoreRoot = "geozarr/world-pyramid";
    private const double WorldExtent = SpatialConstants.WebMercatorExtent;

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task HandleAsync_CoarseAndFineZooms_SelectsMatchingOverviewLevelAndPrunesChunkReads()
    {
        var (registration, reader) = await BuildWorldPyramidAsync();
        using var provider = BuildServiceProvider(registration, reader);
        using var scope = provider.CreateScope();
        var tileService = scope.ServiceProvider.GetRequiredService<IZarrTileService>();

        // Zoom 0 tile (256x256 over full world) has resolution ~156,543 m/px; level 2 is 78,271 m/px -> selects level 2.
        reader.ResetCounts();
        var coarseContext = CreateHttpContext(scope.ServiceProvider);
        var coarseResult = await tileService.HandleAsync(coarseContext, LayerIndex, "WebMercatorQuad", 0, 0, 0, CancellationToken.None);
        await coarseResult.ExecuteAsync(coarseContext);

        coarseContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        coarseContext.Response.ContentType.Should().Be("image/png");
        reader.KeysRead.Should().NotBeEmpty();
        reader.KeysRead.Should().OnlyContain(key => key.StartsWith(StoreRoot + "/2/c/", StringComparison.Ordinal));

        // Zoom 2 tile (256x256 over 1/4th world) has resolution ~39,135 m/px; level 0 is ~39,135 m/px -> selects level 0.
        reader.ResetCounts();
        var fineContext = CreateHttpContext(scope.ServiceProvider);
        var fineResult = await tileService.HandleAsync(fineContext, LayerIndex, "WebMercatorQuad", 2, 0, 0, CancellationToken.None);
        await fineResult.ExecuteAsync(fineContext);

        fineContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        fineContext.Response.ContentType.Should().Be("image/png");
        reader.KeysRead.Should().NotBeEmpty();
        reader.KeysRead.Should().OnlyContain(key => key.StartsWith(StoreRoot + "/0/c/", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task BuildPlan_TileVsWindow_UsesOverviewForCoarseTileAndNativeLevelForWindow()
    {
        var (registration, _) = await BuildWorldPyramidAsync();
        var resolution = ZarrTilePlanBuilder.SelectStore([registration], explicitStoreId: null);
        var tileRequest = new ZarrPlanRequestDescriptor
        {
            LayerId = "7",
            RequestKind = "tile",
            Tile = new ZarrPlanTileTarget { TileMatrixSetId = "WebMercatorQuad", Z = 0, X = 0, Y = 0 },
        };
        var windowRequest = new ZarrPlanRequestDescriptor
        {
            LayerId = "7",
            RequestKind = "window",
            Window = new ZarrPlanWindowTarget
            {
                Bbox = [-WorldExtent, -WorldExtent, WorldExtent, WorldExtent],
                Crs = "EPSG:3857",
            },
        };

        var coarseTilePlan = ZarrTilePlanBuilder.BuildPlan(BuildWorldPlanInput(resolution, tileRequest, 4L * 1024L * 1024L));
        coarseTilePlan.Decision.Outcome.Should().Be("allow");
        coarseTilePlan.Reads.Should().ContainSingle();
        coarseTilePlan.Reads[0].ArrayName.Should().Be("2");

        var windowPlan = ZarrTilePlanBuilder.BuildPlan(BuildWorldPlanInput(resolution, windowRequest, ZarrTilePlanConstants.MaxDecodedBytes));
        windowPlan.Decision.Outcome.Should().Be("allow");
        windowPlan.Reads.Should().ContainSingle();
        windowPlan.Reads[0].ArrayName.Should().Be("0");
    }

    private static ZarrPlanSliceInput BuildWorldPlanInput(
        ZarrStoreResolution resolution,
        ZarrPlanRequestDescriptor request,
        long maxOutputBytes)
        => new()
        {
            Request = request,
            StoreResolution = resolution,
            Bounds = new ZarrTileBounds(-WorldExtent, -WorldExtent, WorldExtent, WorldExtent),
            RequestedSrid = 3857,
            MaxOutputBytes = maxOutputBytes,
        };

    private static async Task<(ZarrRegistration Registration, CountingZarrRangeReader Reader)> BuildWorldPyramidAsync()
    {
        // Level 0 = 1024x1024 (~39,135 m/px), Level 1 = 512x512 (~78,271 m/px), Level 2 = 256x256 (~156,543 m/px).
        var spec = new GeoZarrFixtureSpec
        {
            Root = StoreRoot,
            BaseRows = 1024,
            BaseCols = 1024,
            ChunkSize = 256,
            Srid = 3857,
            XMin = -WorldExtent,
            YMin = -WorldExtent,
            XMax = WorldExtent,
            YMax = WorldExtent,
            LevelCount = 3,
        };
        var reader = new CountingZarrRangeReader(GeoZarrFixtureBuilder.BuildV3MultiscalePyramid(spec));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", StoreRoot);
        var registration = new ZarrRegistration
        {
            Id = 70,
            LayerId = LayerIndex,
            Name = "GeoZarr World Pyramid",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = StoreRoot,
            Metadata = metadata,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        return (registration, reader);
    }

    private static ServiceProvider BuildServiceProvider(ZarrRegistration registration, ICloudRangeReader reader)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-gz", "GeoZarr Layer", MetadataV2ObjectType.RasterDataset, accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-gz", "res-gz", StoreRoot, storageLayerId: LayerIndex, storageType: MetadataV2StorageType.Zarr)
            .AddService("svc-gz", "geozarr", protocols: ["OGC-API-Coverages"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-gz", "svc-gz", "res-gz", layerIndex: LayerIndex, storageBindingId: "bind-gz", publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();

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

        var store = Substitute.For<IZarrStore>();
        store.ListByLayerAsync(LayerIndex, Arg.Any<CancellationToken>()).Returns([registration]);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMetadataV2GraphProvider>(graph);
        services.AddSingleton(authorizer);
        services.AddSingleton<ITileMatrixSetRegistry>(new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions()));
        services.AddZarrServices();
        services.AddSingleton(store);
        services.AddSingleton(reader);
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateHttpContext(IServiceProvider provider)
    {
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Response.Body = new MemoryStream();
        return context;
    }
}
