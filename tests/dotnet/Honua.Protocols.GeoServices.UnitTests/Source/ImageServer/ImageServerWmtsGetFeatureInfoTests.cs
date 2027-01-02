// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Features.Tiles;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerWmtsGetFeatureInfoTests
{
    private static readonly RasterExtent CogExtent = new()
    {
        XMin = -20037508.342789244,
        YMin = -20037508.342789244,
        XMax = 20037508.342789244,
        YMax = 20037508.342789244,
        Srid = 3857,
    };

    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly ICogStore _cogStore = Substitute.For<ICogStore>();
    private readonly ICogTileResolver _tileResolver = Substitute.For<ICogTileResolver>();
    private readonly ICoordinateTransformService _transformService = Substitute.For<ICoordinateTransformService>();
    private readonly ImageServerWmtsHandler _handler;

    public ImageServerWmtsGetFeatureInfoTests()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var tileHandler = new ImageServerTileHandler(
            graphProvider,
            _rasterStore,
            NullLogger<ImageServerTileHandler>.Instance,
            _tileResolver);
        _handler = new ImageServerWmtsHandler(
            tileHandler,
            graphProvider,
            _rasterStore,
            Substitute.For<ITileMatrixSetRegistry>(),
            Options.Create(new ImageServerTileMatrixSetOptions()));

        _transformService.TransformPointAsync(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns((0d, 0d));
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task HandleAsync_GetFeatureInfo_PassesTimeParameterToRasterStore()
    {
        RasterSelectionQuery? captured = null;
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<RasterSelectionQuery>();
                return [ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) with { Id = 10 }];
            });
        _rasterStore.IdentifyAsync(1, 10, Arg.Any<double>(), Arg.Any<double>(), 3857, Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(new PixelValueResult { X = 0, Y = 0, HasData = true, BandValues = new Dictionary<int, object?> { [1] = 42.0 }, Srid = 3857 });

        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement("raster.temporal-mosaic").Returns(new LicenseEntitlementDecision(
            "raster.temporal-mosaic", true, default, default, RequiredEdition: null, UpgradeMessage: string.Empty));
        var context = CreateContext(
            "?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER=1&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json&TIME=2024-06-15T00:00:00Z",
            services => services.AddSingleton(licensing));

        var result = await _handler.HandleAsync(context, 1, "1", cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        captured.Should().NotBeNull();
        captured!.Value.Timestamp.Should().Be(new DateTimeOffset(2024, 6, 15, 0, 0, 0, TimeSpan.Zero));
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task HandleAsync_GetFeatureInfo_InvalidTimeParameter_ReturnsBadRequest()
    {
        var context = CreateContext("?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER=1&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json&TIME=not-a-timestamp");

        var result = await _handler.HandleAsync(context, 1, "1", cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task HandleAsync_GetFeatureInfo_CogOnlyLayer_ReturnsCogPixelValue()
    {
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RasterInfo>());
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns([CreateCogRegistration()]);

        var samples = new byte[256 * 256 * 3];
        var pixelIndex = (128 * 256) + 128;
        samples[pixelIndex * 3] = 11;
        samples[(pixelIndex * 3) + 1] = 22;
        samples[(pixelIndex * 3) + 2] = 33;
        _tileResolver.GetTileAsync(Arg.Any<CogRegistration>(), 0, 0, 0, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = samples, ContentType = "application/octet-stream", Width = 256, Height = 256 });

        var context = CreateContext("?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER=1&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json");

        var result = await _handler.HandleAsync(context, 1, "1", cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        var properties = json.RootElement.GetProperty("features")[0].GetProperty("properties");
        properties.GetProperty("band1").GetDouble().Should().Be(11);
        properties.GetProperty("band2").GetDouble().Should().Be(22);
        properties.GetProperty("band3").GetDouble().Should().Be(33);
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task HandleAsync_GetFeatureInfo_CogOnlyLayerWithoutEntitlement_ReturnsPaymentRequired()
    {
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RasterInfo>());
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns([CreateCogRegistration()]);

        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement(ImageServerCogRasters.Entitlement).Returns(new LicenseEntitlementDecision(
            ImageServerCogRasters.Entitlement, false, default, default, RequiredEdition: null, UpgradeMessage: "not active"));

        var context = CreateContext(
            "?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER=1&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json",
            services => services.AddSingleton(licensing));

        var result = await _handler.HandleAsync(context, 1, "1", cancellationToken: CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(context, result, StatusCodes.Status402PaymentRequired);
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task HandleAsync_GetFeatureInfo_CogOnlyLayerWithLockRaster_ReturnsLockedCogPixel()
    {
        var first = CreateCogRegistration(id: 7, objectKey: "first.tif");
        var second = CreateCogRegistration(id: 8, objectKey: "second.tif");
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RasterInfo>());
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns([first, second]);

        _tileResolver.GetTileAsync(first, 0, 0, 0, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns(CreateSinglePixelRawTile(11, 22, 33));
        _tileResolver.GetTileAsync(second, 0, 0, 0, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns(CreateSinglePixelRawTile(44, 55, 66));

        var mosaicRule = Uri.EscapeDataString("""{"mosaicMethod":"esriMosaicLockRaster","lockRasterIds":[8]}""");
        var context = CreateContext(
            $"?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER=1&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json&mosaicRule={mosaicRule}");

        var result = await _handler.HandleAsync(context, 1, "1", cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        var properties = json.RootElement.GetProperty("features")[0].GetProperty("properties");
        properties.GetProperty("band1").GetDouble().Should().Be(44);
        properties.GetProperty("band2").GetDouble().Should().Be(55);
        properties.GetProperty("band3").GetDouble().Should().Be(66);
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task HandleAsync_GetFeatureInfo_CogOnlyLayerWithUnknownLockRaster_ReturnsNoFeatures()
    {
        var first = CreateCogRegistration(id: 7, objectKey: "first.tif");
        var second = CreateCogRegistration(id: 8, objectKey: "second.tif");
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RasterInfo>());
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>())
            .Returns([first, second]);

        _tileResolver.GetTileAsync(Arg.Any<CogRegistration>(), 0, 0, 0, RasterFormat.Raw, Arg.Any<CancellationToken>())
            .Returns(CreateSinglePixelRawTile(11, 22, 33));

        var mosaicRule = Uri.EscapeDataString("""{"mosaicMethod":"esriMosaicLockRaster","lockRasterIds":[999]}""");
        var context = CreateContext(
            $"?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER=1&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json&mosaicRule={mosaicRule}");

        var result = await _handler.HandleAsync(context, 1, "1", cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        json.RootElement.GetProperty("features").GetArrayLength().Should().Be(0);
    }

    private DefaultHttpContext CreateContext(string queryString, Action<IServiceCollection>? configure = null)
    {
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/WMTS", services =>
        {
            services.AddSingleton(_rasterStore);
            services.AddSingleton(_cogStore);
            services.AddSingleton(_tileResolver);
            services.AddSingleton(_transformService);
            configure?.Invoke(services);
        });
        context.Request.QueryString = new QueryString(queryString);
        return context;
    }

    private static RasterResult CreateSinglePixelRawTile(byte r, byte g, byte b)
    {
        var samples = new byte[256 * 256 * 3];
        var pixelIndex = (128 * 256) + 128;
        samples[pixelIndex * 3] = r;
        samples[(pixelIndex * 3) + 1] = g;
        samples[(pixelIndex * 3) + 2] = b;
        return new RasterResult { Data = samples, ContentType = "application/octet-stream", Width = 256, Height = 256 };
    }

    private static CogRegistration CreateCogRegistration(long id = 7, string objectKey = "world.tif") => new()
    {
        Id = id,
        LayerId = 1,
        Name = $"world cog {id}",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "bucket",
        ObjectKey = objectKey,
        Metadata = new CogMetadata(256, 256, 3, "uint8", 3857, "DEFLATE", 256, 256, [new(0, 256, 256, 0, [], [])], CogExtent, NoData: "0"),
        CreatedAt = DateTimeOffset.UnixEpoch,
    };
}
