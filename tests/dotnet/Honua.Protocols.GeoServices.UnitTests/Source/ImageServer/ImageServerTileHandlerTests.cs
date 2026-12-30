// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Validation;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public class ImageServerTileHandlerTests
{
    private static readonly long[] LockedRaster20 = [20L];

    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly ImageServerTileHandler _handler;

    public ImageServerTileHandlerTests()
    {
        _handler = new ImageServerTileHandler(
            _graphProvider,
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_PublicationBecameTenantScoped_RejectsBeforeRasterAccess()
    {
        var snapshot = await _graphProvider.GetCurrentAsync();
        _graphProvider.SetGraph(snapshot.Graph with
        {
            StorageBindings = [new MetadataV2StorageBinding
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "tenant-raster-binding" },
                ResourceId = "resource-1", StorageLayerId = 1,
                StorageType = MetadataV2StorageType.RelationalTable, Locator = "rasters"
            }],
            Publications = snapshot.Graph.Publications.Select(p => p with
            {
                Metadata = p.Metadata with { Tenant = "tenant-b" },
                StorageBindingId = "tenant-raster-binding"
            }).ToArray()
        });
        var context = CreateImageServerContext(services => services.AddValidationServices());
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "png",
            publicationId: "publication-1", cacheLayerId: 1);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
        await _rasterStore.DidNotReceive().QueryRastersAsync(
            Arg.Any<int>(), Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_LayerNotFound_ReturnsNotFound()
    {

        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 99, 0, 0, 0, "png");
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_PublicationBindingChanged_ReturnsNotFoundBeforeRasterAccess()
    {
        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(
            context,
            2,
            0,
            0,
            0,
            "png",
            publicationId: "publication-1",
            cacheLayerId: 1);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
        await _rasterStore.DidNotReceive()
            .QueryRastersAsync(Arg.Any<int>(), Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_PublicationIdentityChanged_ReauthorizesBeforeRasterAccess()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "replacement-resource",
                "replacement",
                MetadataV2ObjectType.RasterDataset,
                accessPolicy: new AccessPolicy { AllowedRoles = ["imagery-admin"] })
            .AddStorageBinding(
                "replacement-binding",
                "replacement-resource",
                "replacement.rasters",
                storageLayerId: 1)
            .AddService("replacement-service", "replacement", protocols: [ServiceProtocols.ImageServer])
            .AddPublication(
                "publication-1",
                "replacement-service",
                "replacement-resource",
                layerIndex: 1,
                storageBindingId: "replacement-binding",
                publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();
        var handler = new ImageServerTileHandler(
            graphProvider,
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance);
        var context = CreateImageServerContext(services => services.AddValidationServices());
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));

        var result = await handler.GetImageTileAsync(
            context,
            1,
            0,
            0,
            0,
            "png",
            publicationId: "publication-1",
            cacheLayerId: 1);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status403Forbidden);
        await _rasterStore.DidNotReceive()
            .QueryRastersAsync(Arg.Any<int>(), Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task ResolveFirstAccessibleLayerAsync_ZarrOnlyPublication_DoesNotRequirePostGisRaster()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("resource-imagery", "imagery", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding(
                "binding-imagery",
                "resource-imagery",
                "imagery.rasters",
                storageLayerId: 42)
            .AddService(
                "service-imagery",
                "imagery",
                protocols: [ServiceProtocols.ImageServer])
            .AddPublication(
                "publication-imagery",
                "service-imagery",
                "resource-imagery",
                storageBindingId: "binding-imagery",
                serviceLocalId: "primary",
                publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();
        // Drive the resolver through the production ResourceValidator rather than a
        // substitute. The resolver reaches IResourceValidator via the protocol-scoped
        // ValidateServiceV2Async(serviceId, protocol, ct) overload; a substitute stubbed against
        // the sibling ValidateServiceV2Async(serviceId, ct) overload leaves the real call
        // unconfigured, and NSubstitute then returns a null ResourceValidationResult, which the
        // shared helper dereferences. Using the real validator over the same test graph keeps the
        // test honest about the production resolution path and cannot rot when an overload is added.
        var resourceValidator = new ResourceValidator(graphProvider);
        var resolver = new MetadataV2ImageServerLayerResolver(resourceValidator, graphProvider, _rasterStore);
        var context = CreateImageServerContext(services => services.AddValidationServices());
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));

        var resolution = await resolver.ResolveFirstAccessibleLayerAsync(
            "imagery",
            context,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Query,
            CancellationToken.None);

        resolution.ErrorResult.Should().BeNull();
        resolution.LayerId.Should().Be(42);
        resolution.PublicationId.Should().Be("publication-imagery");
        resolution.PublicationLayerIndex.Should().BeNull();
        await _rasterStore.DidNotReceive().GetPrimaryRasterInfoAsync(
            Arg.Any<int>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetMetadata)]
    public async Task ValidatePublicationAsync_StorageBindingChanged_ReturnsNotFound()
    {
        var resolver = CreateBoundImageryResolver(accessPolicy: null);
        var context = CreateImageServerContext(services => services.AddValidationServices());

        var resolution = await resolver.ValidatePublicationAsync(
            "service-imagery",
            "publication-imagery",
            expectedStorageLayerId: 41,
            expectedPublicationLayerIndex: null,
            context,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Metadata,
            CancellationToken.None);

        resolution.ErrorResult.Should().NotBeNull();
        await AssertGeoServicesErrorAsync(
            context,
            resolution.ErrorResult!,
            StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.GetMetadata)]
    public async Task ValidatePublicationAsync_AccessPolicyChanged_ReturnsForbidden()
    {
        var resolver = CreateBoundImageryResolver(new AccessPolicy { AllowedRoles = ["imagery-admin"] });
        var context = CreateImageServerContext(services => services.AddValidationServices());
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));

        var resolution = await resolver.ValidatePublicationAsync(
            "service-imagery",
            "publication-imagery",
            expectedStorageLayerId: 42,
            expectedPublicationLayerIndex: null,
            context,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Metadata,
            CancellationToken.None);

        resolution.ErrorResult.Should().NotBeNull();
        await AssertGeoServicesErrorAsync(
            context,
            resolution.ErrorResult!,
            StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_NegativeLevel_ReturnsBadRequest()
    {

        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, -1, 0, 0, "png");
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_LevelExceedsMax_ReturnsBadRequest()
    {

        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, 29, 0, 0, "png");
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_RowExceedsBound_ReturnsBadRequest()
    {

        // At level 2, max row is 3 (2^2 - 1)
        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, 2, 4, 0, "png");
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_ColExceedsBound_ReturnsBadRequest()
    {

        // At level 1, max col is 1 (2^1 - 1)
        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, 1, 0, 2, "png");
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_UnsupportedFormat_ReturnsBadRequest()
    {

        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "bmp");
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceive()
            .QueryRastersAsync(Arg.Any<int>(), Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_NoRasters_ReturnsNotFound()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());

        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "png");
        await AssertMissingTileAsync(context, result);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_TileNotFound_ReturnsNotFound()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);
        _rasterStore.GetImageTileAsync(1, 100, 0, 0, 0, RasterFormat.PNG, Arg.Any<CancellationToken>())
            .Returns((RasterResult?)null);

        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "png");
        await AssertMissingTileAsync(context, result);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_InvalidMosaicRule_ReturnsBadRequest()
    {
        var context = CreateImageServerContext();
        var method = ImageServerMosaicRule.ToMosaicMethodWireValue("LockRaster");
        var rule = JsonSerializer.Serialize(new { mosaicMethod = method });
        context.Request.QueryString = new QueryString($"?mosaicRule={Uri.EscapeDataString(rule)}");

        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "png");

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceive()
            .QueryRastersAsync(Arg.Any<int>(), Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_LockRasterMosaicRule_RestrictsRastersAndDropsTimeFilter()
    {
        var first = CreateTestRasterInfo() with { Id = 10 };
        var second = CreateTestRasterInfo() with { Id = 20 };
        RasterSelectionQuery capturedQuery = default;
        _rasterStore.QueryRastersAsync(
                1,
                Arg.Do<RasterSelectionQuery>(q => capturedQuery = q),
                Arg.Any<CancellationToken>())
            .Returns([first, second]);
        _rasterStore.GetImageTileAsync(1, 20, 0, 0, 0, RasterFormat.PNG, Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = [0x89], ContentType = "image/png", Width = 256, Height = 256, Srid = 3857 });

        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement("raster.temporal-mosaic").Returns(new LicenseEntitlementDecision(
            "raster.temporal-mosaic", true, default, default, RequiredEdition: null, UpgradeMessage: string.Empty));
        var context = CreateImageServerContext(services => services.AddSingleton(licensing));
        var method = ImageServerMosaicRule.ToMosaicMethodWireValue("LockRaster");
        var rule = JsonSerializer.Serialize(new { mosaicMethod = method, lockRasterIds = LockedRaster20 });
        context.Request.QueryString = new QueryString($"?time=1700000000000&mosaicRule={Uri.EscapeDataString(rule)}");

        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "png");

        result.Should().BeOfType<FileContentHttpResult>();
        capturedQuery.Timestamp.Should().BeNull();
        capturedQuery.TimeStart.Should().BeNull();
        await _rasterStore.Received(1).GetImageTileAsync(1, 20, 0, 0, 0, RasterFormat.PNG, Arg.Any<CancellationToken>());
        await _rasterStore.DidNotReceive().GetMosaicImageTileAsync(
            Arg.Any<int>(), Arg.Any<long[]>(), Arg.Any<RasterMergeStrategy>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<RasterFormat>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_NorthwestMosaicRule_ForwardsOrderingToStore()
    {
        var first = CreateTestRasterInfo() with { Id = 10 };
        var second = CreateTestRasterInfo() with { Id = 20 };
        _rasterStore.QueryRastersAsync(default, default, default).ReturnsForAnyArgs([first, second]);
        RasterMosaicTileRequest capturedRequest = default;
        _rasterStore.GetMosaicImageTileAsync(
                Arg.Do<RasterMosaicTileRequest>(r => capturedRequest = r),
                Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = [0x89], ContentType = "image/png", Width = 256, Height = 256, Srid = 3857 });

        var context = CreateImageServerContext();
        var method = ImageServerMosaicRule.ToMosaicMethodWireValue("NorthWest");
        var rule = JsonSerializer.Serialize(new { mosaicMethod = method });
        context.Request.QueryString = new QueryString($"?mosaicRule={Uri.EscapeDataString(rule)}");

        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "png");

        result.Should().BeOfType<FileContentHttpResult>();
        capturedRequest.Ordering.Should().Be(RasterMosaicOrdering.Northwest);
        capturedRequest.RasterIds.Should().Equal(10, 20);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_ValidTile_ReturnsFileResult()
    {
        var tileData = new byte[] { 0x89, 0x50, 0x4E, 0x47 }; // PNG header
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);
        _rasterStore.GetImageTileAsync(1, 100, 0, 0, 0, RasterFormat.PNG, Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = tileData,
                ContentType = "image/png",
                Width = 256,
                Height = 256,
                Srid = 3857
            });

        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "png");

        result.Should().BeOfType<FileContentHttpResult>();
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public Task GetImageTileAsync_CogFallbackUsesStorageLayerId()
        => AssertCogFallbackUsesStorageLayerIdAsync(CreateCogGraphBuilder().BuildProvider());

    [UnitTest]
    [Operation(Operations.GetTile)]
    public Task GetImageTileAsync_CogFallbackResolvesByStorageLayerIdWhenPublicationIndexIsShared()
    {
        var graphProvider = CreateCogGraphBuilder()
            .AddResource("resource-other", "other-layer", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("binding-other", "resource-other", "other.rasters", storageLayerId: 99)
            .AddService("service-other", "other-service", protocols: [ServiceProtocols.ImageServer])
            .AddPublication("publication-other", "service-other", "resource-other", layerIndex: 7,
                storageBindingId: "binding-other", publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();
        return AssertCogFallbackUsesStorageLayerIdAsync(graphProvider);
    }

    private static TestMetadataV2GraphBuilder CreateCogGraphBuilder()
        => new TestMetadataV2GraphBuilder()
            .AddResource("resource-cog", "cog-layer", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("binding-cog", "resource-cog", "cog.rasters", storageLayerId: 42)
            .AddService("service-cog", "cog-service", protocols: [ServiceProtocols.ImageServer])
            .AddPublication(
                "publication-cog",
                "service-cog",
                "resource-cog",
                null,
                7,
                "binding-cog",
                "cog-layer",
                MetadataV2LayerType.EsriImageLayer);

    private async Task AssertCogFallbackUsesStorageLayerIdAsync(TestMetadataV2GraphProvider graphProvider)
    {
        var cogResolver = Substitute.For<ICogTileResolver>();
        cogResolver.GetTileForLayerAsync(
                new CogLayerTileRequest { LayerId = 42, Level = 0, Row = 0, Col = 0, Format = RasterFormat.PNG }, Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(new RasterResult
            {
                Data = [0x89, 0x50, 0x4E, 0x47],
                ContentType = "image/png",
                Width = 256,
                Height = 256,
                Srid = 3857
            }, false));
        var handler = new ImageServerTileHandler(
            graphProvider,
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance,
            cogResolver);
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());

        var context = CreateImageServerContext(services => services.AddValidationServices());
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var result = await handler.GetImageTileAsync(
            context,
            layerId: 42,
            level: 0,
            row: 0,
            col: 0,
            format: "png",
            publicationId: "publication-cog",
            cacheLayerId: 7);

        await _rasterStore.Received(1).QueryRastersAsync(42, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>());
        result.Should().BeOfType<FileContentHttpResult>();
        await cogResolver.Received(1).GetTileForLayerAsync(
            new CogLayerTileRequest { LayerId = 42, Level = 0, Row = 0, Col = 0, Format = RasterFormat.PNG }, Arg.Any<CancellationToken>());
        await cogResolver.DidNotReceive().GetTileForLayerAsync(
            Arg.Is<CogLayerTileRequest>(tile => tile.LayerId == 7), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_MixedStoredAndCogLayerWithTimeFilterExcludingStoredRasters_DoesNotServeCogTile()
    {
        var cogResolver = CreateCogResolverReturningTile();
        var handler = new ImageServerTileHandler(
            CreateCogGraphBuilder().BuildProvider(),
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance,
            cogResolver);
        _rasterStore.GetPrimaryRasterInfoAsync(42, Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterInfo());
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());

        var context = CreateTemporalCogContext();
        var result = await handler.GetImageTileAsync(
            context,
            layerId: 42,
            level: 0,
            row: 0,
            col: 0,
            format: "png",
            publicationId: "publication-cog",
            cacheLayerId: 7);

        await AssertMissingTileAsync(context, result);
        await cogResolver.DidNotReceive().GetTileForLayerAsync(
            Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_CogOnlyLayerWithTimeFilter_DoesNotServeUndatedCogTile()
    {
        var cogResolver = CreateCogResolverReturningTile();
        var handler = new ImageServerTileHandler(
            CreateCogGraphBuilder().BuildProvider(),
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance,
            cogResolver);
        _rasterStore.GetPrimaryRasterInfoAsync(42, Arg.Any<CancellationToken>())
            .Returns((RasterInfo?)null);
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());

        var context = CreateTemporalCogContext();
        var result = await handler.GetImageTileAsync(
            context,
            layerId: 42,
            level: 0,
            row: 0,
            col: 0,
            format: "png",
            publicationId: "publication-cog",
            cacheLayerId: 7);

        await AssertMissingTileAsync(context, result);
        await cogResolver.DidNotReceive().GetTileForLayerAsync(
            Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetGridImageTileAsync_CogOnlyLayerWithTimeFilter_DoesNotServeUndatedCogTile()
    {
        var cogResolver = CreateCogResolverReturningTile();
        var handler = new ImageServerTileHandler(
            CreateCogGraphBuilder().BuildProvider(),
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance,
            cogResolver);
        _rasterStore.GetPrimaryRasterInfoAsync(42, Arg.Any<CancellationToken>())
            .Returns((RasterInfo?)null);
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());
        new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()))
            .TryGetGeometry(TileMatrixSetRegistry.WorldCrs84QuadId, 0, out var grid).Should().BeTrue();

        var context = CreateTemporalCogContext();
        var result = await handler.GetGridImageTileAsync(
            context,
            layerId: 42,
            grid: grid!,
            level: 0,
            row: 0,
            col: 0,
            format: "png",
            publicationId: "publication-cog",
            cacheLayerId: 7);

        await AssertMissingTileAsync(context, result);
        await cogResolver.DidNotReceive().GetTileForLayerAsync(
            Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>());
    }

    private static ICogTileResolver CreateCogResolverReturningTile()
    {
        var cogResolver = Substitute.For<ICogTileResolver>();
        cogResolver.GetTileForLayerAsync(Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(new RasterResult
            {
                Data = [0x89, 0x50, 0x4E, 0x47],
                ContentType = "image/png",
                Width = 256,
                Height = 256,
                Srid = 3857
            }, false));
        return cogResolver;
    }

    private static DefaultHttpContext CreateTemporalCogContext()
    {
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement("raster.temporal-mosaic").Returns(new LicenseEntitlementDecision(
            "raster.temporal-mosaic", true, default, default, RequiredEdition: null, UpgradeMessage: string.Empty));
        var context = CreateImageServerContext(services =>
        {
            services.AddValidationServices();
            services.AddSingleton(licensing);
        });
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
        context.Request.QueryString = new QueryString("?time=1577836800000");
        return context;
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_CloudCacheHit_ReturnsStoredTileWithoutRendering()
    {
        var cachedTile = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0xCA, 0xFE };
        var storage = Substitute.For<ICloudFileStorage>();
        storage.Provider.Returns(CloudStorageProvider.AwsS3);
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new CloudFile
            {
                FileId = call.ArgAt<string>(0),
                FileName = "0-0-0.png",
                StoragePath = call.ArgAt<string>(0),
                ContentType = "image/png",
                SizeBytes = cachedTile.Length,
                UploadedAt = DateTimeOffset.UtcNow,
                Provider = CloudStorageProvider.AwsS3
            });
        storage.DownloadBytesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(cachedTile);
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);

        var context = CreateImageServerContext(services => services.AddSingleton(storage));
        var result = await _handler.GetImageTileAsync(context, 1, 0, 0, 0, "png");

        var fileResult = result.Should().BeOfType<FileContentHttpResult>().Subject;
        fileResult.FileContents.ToArray().Should().Equal(cachedTile);
        fileResult.ContentType.Should().Be("image/png");
        await storage.Received(1).DownloadBytesAsync(
            Arg.Is<string>(key => key.Contains("imageserver/tiles", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _rasterStore.DidNotReceive().GetImageTileAsync(
            Arg.Any<int>(),
            Arg.Any<long>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<RasterFormat>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetImageTileAsync_CloudCacheMiss_WritesResolvedPublicationAndLayerScope()
    {
        var tileData = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var storage = Substitute.For<ICloudFileStorage>();
        storage.Provider.Returns(CloudStorageProvider.AwsS3);
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((CloudFile?)null);
        storage.UploadIfMatchAsync(
                Arg.Any<FileUploadRequest>(),
                null,
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<FileUploadRequest>(0);
                return UploadResult.CreateSuccess(new CloudFile
                {
                    FileId = request.ObjectKeyOverride!,
                    FileName = request.FileName,
                    StoragePath = request.ObjectKeyOverride!,
                    ContentType = request.ContentType,
                    SizeBytes = request.SizeBytes ?? 0,
                    UploadedAt = DateTimeOffset.UtcNow,
                    ETag = "etag-generated",
                    Provider = CloudStorageProvider.AwsS3,
                    Metadata = request.Metadata
                });
            });
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);
        _rasterStore.GetImageTileAsync(1, 100, 0, 0, 0, RasterFormat.PNG, Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = tileData,
                ContentType = "image/png",
                Width = 256,
                Height = 256,
                Srid = 3857
            });

        var options = Options.Create(new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = new AwsS3Options
            {
                BucketName = "test-bucket",
                Region = "us-east-1",
                KeyPrefix = "geo-cache"
            }
        });
        var context = CreateImageServerContext(services =>
        {
            services.AddSingleton(storage);
            services.AddSingleton<IOptions<CloudStorageOptions>>(options);
            services.AddValidationServices();
        });
        context.User = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("resource-1", "test-layer", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("binding-1", "resource-1", "imagery.rasters", storageLayerId: 1)
            .AddService("service-1", "image-svc-1", protocols: [ServiceProtocols.ImageServer])
            .AddPublication(
                "publication-1",
                "service-1",
                "resource-1",
                layerIndex: 7,
                storageBindingId: "binding-1",
                serviceLocalId: "test-layer",
                publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();
        var handler = new ImageServerTileHandler(
            graphProvider,
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance);

        var result = await handler.GetImageTileAsync(
            context,
            1,
            0,
            0,
            0,
            "png",
            publicationId: "publication-1",
            cacheLayerId: 7);

        var fileResult = result.Should().BeOfType<FileContentHttpResult>().Subject;
        fileResult.FileContents.ToArray().Should().Equal(tileData);
        await storage.Received(1).UploadIfMatchAsync(
            Arg.Is<FileUploadRequest>(request =>
                request.ObjectKeyOverride != null &&
                request.ObjectKeyOverride.StartsWith(
                    $"geo-cache/imageserver/tiles/v2/{TileCachePublicationScope.Create("publication-1")}/7/",
                    StringComparison.Ordinal) &&
                request.ContentType == "image/png" &&
                request.FileName == "0-0-0.png" &&
                request.Metadata["protocol"] == "ImageServer" &&
                request.Metadata["operation"] == "tile"),
            null,
            Arg.Any<CancellationToken>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Trait("Category", "Unit")]
    [Operation(Operations.GetTile)]
    [Theory]
    [InlineData(0, 0, 0)]   // Level 0: 1x1 grid
    [InlineData(1, 0, 0)]   // Level 1: 2x2 grid
    [InlineData(1, 1, 1)]   // Level 1: max row/col
    [InlineData(2, 3, 3)]   // Level 2: 4x4 grid, max
    public async Task GetImageTileAsync_ValidCoordinates_DoesNotReturnBadRequest(int level, int row, int col)
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);
        _rasterStore.GetImageTileAsync(1, 100, level, row, col, RasterFormat.PNG, Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = [0x89],
                ContentType = "image/png",
                Width = 256,
                Height = 256,
                Srid = 3857
            });

        var context = CreateImageServerContext();
        var result = await _handler.GetImageTileAsync(context, 1, level, row, col, "png");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().NotBe(StatusCodes.Status400BadRequest);
    }

    private static async Task AssertMissingTileAsync(HttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        context.Response.Headers.ContainsKey("blank-tile").Should().BeFalse();
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        json.RootElement.GetProperty("error").GetProperty("code").GetInt32()
            .Should().Be(StatusCodes.Status404NotFound);
    }

    private MetadataV2ImageServerLayerResolver CreateBoundImageryResolver(AccessPolicy? accessPolicy)
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("resource-imagery", "imagery", MetadataV2ObjectType.RasterDataset, accessPolicy: accessPolicy)
            .AddStorageBinding(
                "binding-imagery",
                "resource-imagery",
                "imagery.rasters",
                storageLayerId: 42)
            .AddService("service-imagery", "imagery", protocols: [ServiceProtocols.ImageServer])
            .AddPublication(
                "publication-imagery",
                "service-imagery",
                "resource-imagery",
                storageBindingId: "binding-imagery",
                publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();
        return new MetadataV2ImageServerLayerResolver(
            new ResourceValidator(graphProvider),
            graphProvider,
            _rasterStore);
    }

    private static DefaultHttpContext CreateImageServerContext(Action<IServiceCollection>? configureServices = null)
        => ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/tile/0/0/0", configureServices);

    private static RasterInfo CreateTestRasterInfo() => ImageServerTestFixtures.CreateWorldRgbRasterInfo();
}
