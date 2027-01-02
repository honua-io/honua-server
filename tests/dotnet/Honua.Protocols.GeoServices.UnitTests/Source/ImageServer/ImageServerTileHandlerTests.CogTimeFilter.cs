// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

public partial class ImageServerTileHandlerTests
{
    [UnitTest]
    [Operation(Operations.GetTile)]
    public Task GetImageTileAsync_MixedStoredAndCogLayerWithTimeFilterExcludingStoredRasters_DoesNotServeCogTile()
        => AssertTemporalCogTileNotServedAsync(CreateTestRasterInfo());

    [UnitTest]
    [Operation(Operations.GetTile)]
    public Task GetImageTileAsync_CogOnlyLayerWithTimeFilter_DoesNotServeUndatedCogTile()
        => AssertTemporalCogTileNotServedAsync(primaryRaster: null);

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetGridImageTileAsync_CogOnlyLayerWithTimeFilter_DoesNotServeUndatedCogTile()
    {
        var (handler, cogResolver) = CreateTemporalCogHandler(primaryRaster: null);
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

    private async Task AssertTemporalCogTileNotServedAsync(RasterInfo? primaryRaster)
    {
        var (handler, cogResolver) = CreateTemporalCogHandler(primaryRaster);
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

    private (ImageServerTileHandler Handler, ICogTileResolver CogResolver) CreateTemporalCogHandler(RasterInfo? primaryRaster)
    {
        var cogResolver = CreateCogResolverReturningTile();
        var handler = new ImageServerTileHandler(
            CreateCogGraphBuilder().BuildProvider(),
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance,
            cogResolver);
        _rasterStore.GetPrimaryRasterInfoAsync(42, Arg.Any<CancellationToken>()).Returns(primaryRaster);
        _rasterStore.QueryRastersAsync(default, default, default).ReturnsForAnyArgs(Array.Empty<RasterInfo>());
        return (handler, cogResolver);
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
}
