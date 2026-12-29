// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit.Infrastructure;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using System.Security.Claims;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public class ImageServerExportHandlerTests
{
    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly IZarrRasterSliceReader _zarrRasterSliceReader = Substitute.For<IZarrRasterSliceReader>();
    private readonly ITemporaryFileService _temporaryFileService = Substitute.For<ITemporaryFileService>();
    private readonly ImageServerExportHandler _handler;

    public ImageServerExportHandlerTests()
    {
        _handler = new ImageServerExportHandler(
            _graphProvider,
            new ImageServerExportBackend(_rasterStore, _zarrRasterSliceReader),
            _temporaryFileService,
            NullLogger<ImageServerExportHandler>.Instance);
    }

    // The request annotations are the published OpenAPI contract for exportImage, so
    // they must admit every raw pixel-block format and compression the handler serves.
    [UnitTheory]
    [InlineData("bsq", null)]
    [InlineData("bip", "None")]
    [InlineData("BIP", null)]
    [InlineData("lerc", "LERC")]
    [InlineData("LERC", "lerc")]
    [Operation(Operations.Export)]
    public void ExportImageRequest_RawPixelBlockFormatsAndLercCompression_PassContractValidation(
        string format,
        string? compression)
    {
        var request = new ExportImageRequest { Format = format, Compression = compression };
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();

        var valid = System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            request,
            new System.ComponentModel.DataAnnotations.ValidationContext(request),
            results,
            validateAllProperties: true);

        results.Select(static result => result.ErrorMessage).Should().BeEmpty();
        valid.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_LayerNotFound_ReturnsNotFound()
    {

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 99, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_NoRasters_ReturnsNotFound()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_FramedBboxSelectingNoRasters_ReturnsEmptyImage()
    {
        // A tiling client asks for a grid of adjacent extents, so the tiles beyond the layer's
        // footprint select no raster. GSR answers those with an empty image; returning an error
        // body instead fails the tile in the client (QGIS's arcgismapserver provider paints
        // nothing and logs a failure for every off-footprint tile).
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportEmptyExtentAsync(1, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(1);
                return CreateTestRasterResult();
            });

        var context = CreateImageServerContext();
        var request = CreateRequest(bbox: "-123,37,-122.9,37.1", size: 256, responseFormat: "image");
        var result = await _handler.ExportImageAsync(context, 1, request);

        ReadFileBytes(result).Should().Equal(CreateTestRasterResult().Data);
        await _rasterStore.Received(1).QueryRastersAsync(
            1, Arg.Is<RasterSelectionQuery>(query => query.OmitBandNoData), Arg.Any<CancellationToken>());
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.CoverClipExtent.Should().BeTrue();
        capturedQuery.Value.ClipRegion.Should().NotBeNull();
        capturedQuery.Value.OutputWidth.Should().Be(256);
        capturedQuery.Value.OutputHeight.Should().Be(256);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_FramedBboxOnLayerWithoutRasters_ReturnsNotFound()
    {
        // A layer holding no raster at all has no band layout to copy, so there is no empty image
        // to describe and the request still reports not-found rather than inventing a shape.
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());
        _rasterStore.ExportEmptyExtentAsync(1, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = Array.Empty<byte>(),
                ContentType = "image/png",
                Width = 0,
                Height = 0
            });

        var context = CreateImageServerContext();
        var request = CreateRequest(bbox: "-123,37,-122.9,37.1", size: 256, responseFormat: "image");
        var result = await _handler.ExportImageAsync(context, 1, request);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_NoRastersWithoutFramedBbox_DoesNotRenderEmptyImage()
    {
        // Without a bbox and an output size there is no canvas to draw, so the not-found answer
        // is unchanged and no empty-extent render is attempted.
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(Array.Empty<RasterInfo>());

        var context = CreateImageServerContext();
        var request = CreateRequest(responseFormat: "image");
        var result = await _handler.ExportImageAsync(context, 1, request);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
        await _rasterStore.DidNotReceiveWithAnyArgs()
            .ExportEmptyExtentAsync(default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_InvalidBbox_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(bbox: "invalid-bbox");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_InvalidSize_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(rawSize: "512");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_DesktopLercQuality_ReturnsLercBytes()
    {
        // The desktop client's draw sends compressionQuality 10000 with LERC. That is a maxZError scale, not a
        // JPEG quality, and must not 400 while a PNG of the same bbox succeeds.
        var raster = CreateTestRasterInfo() with { PixelType = "8BUI", BandCount = 1, Width = 2, Height = 2 };
        _rasterStore.QueryRastersAsync(default, default, default).ReturnsForAnyArgs([raster]);
        _rasterStore.ExportImageAsync(1, raster.Id, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = [180, 180, 180, 180],
                ContentType = "application/octet-stream",
                Width = 2,
                Height = 2,
                BandCount = 1,
                PixelType = "8BUI",
            });

        var context = CreateImageServerContext();
        var request = CreateRequest(
            rawSize: "2,2",
            format: "lerc",
            compression: "LERC",
            compressionQuality: 10000,
            pixelType: "U8",
            responseFormat: "image");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<FileStreamHttpResult>("encoded exports are copied to the response in chunks");
        System.Text.Encoding.ASCII.GetString(ReadFileBytes(result)[..6]).Should().Be("Lerc2 ");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_JpegQualityAbove100_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(format: "jpg", compression: "JPEG", compressionQuality: 101);
        var result = await _handler.ExportImageAsync(context, 1, request);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_UnsupportedOutputFormat_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(format: "bmp");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_ValidRequest_ReturnsOk()
    {
        SetupSuccessfulExport();

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithBbox_ReturnsOk()
    {
        SetupSuccessfulExport();

        var context = CreateImageServerContext();
        var request = CreateRequest(bbox: "-180,-90,180,90");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithSize_UsesProvidedSize()
    {
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        var request = CreateRequest(rawSize: "512,256");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutputWidth.Should().Be(512);
        capturedQuery.Value.OutputHeight.Should().Be(256);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithSize_ResponseEchoesRequestedDimensions()
    {
        // The exportImage size contract: a size=W,H request produces an exactly WxH image and the
        // JSON response reports width=W, height=H. The store resizes to the requested dimensions as
        // its final step (after any reprojection), so the produced RasterResult carries W,H and the
        // handler echoes them here.
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                var query = capturedQuery.Value;
                return CreateTestRasterResult() with
                {
                    Width = query.OutputWidth ?? 0,
                    Height = query.OutputHeight ?? 0,
                };
            });
        SetupTemporaryStorage();
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        // Distinct, non-square dimensions like the certification probe (size=200,150) so an ignored
        // size or an axis swap is caught.
        var request = CreateRequest(rawSize: "200,150", imageSr: "4326", bboxSr: "4326", bbox: "-180,-90,180,90");
        var result = await _handler.ExportImageAsync(context, 1, request);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>().Which;
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutputWidth.Should().Be(200);
        capturedQuery.Value.OutputHeight.Should().Be(150);
        jsonResult.Value!.Width.Should().Be(200);
        jsonResult.Value.Height.Should().Be(150);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithBareStretchRenderingRule_AppliesDefaultMinMaxStretch()
    {
        // The GSR SDK certification harness sends renderingRule={"rasterFunction":"Stretch"} with no
        // StretchType. It must render (default MinMax stretch) rather than be rejected as malformed.
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });
        SetupTemporaryStorage();
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        var request = CreateRequest(renderingRule: "{\"rasterFunction\":\"Stretch\"}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.Stretch.Should().NotBeNull();
        capturedQuery.Value.Stretch!.Value.StretchType.Should().Be(RasterStretchType.MinMax);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithNullTimeToken_ExportsWithoutTemporalFilter()
    {
        // GSR clients send time=null to mean "no temporal filter". The handler must treat the literal
        // token as the absence of a time constraint (no timestamp on the raster selection) and export,
        // rather than reject it as an invalid instant with HTTP 400.
        RasterSelectionQuery? capturedSelection = null;
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedSelection = callInfo.ArgAt<RasterSelectionQuery>(1);
                return new[] { CreateTestRasterInfo() };
            });
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterResult());
        SetupTemporaryStorage();
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        var request = new ExportImageRequest
        {
            Bbox = "-180,-90,180,90",
            BboxSr = "4326",
            ImageSr = "4326",
            Size = "128,128",
            Format = "png",
            Time = "null",
            F = "json",
        };
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedSelection.Should().NotBeNull();
        capturedSelection!.Value.Timestamp.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithoutSize_UsesGeoServicesDefaultDimensions()
    {
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -10, YMin = -10, XMax = 10, YMax = 30, Srid = 4326 });

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutputWidth.Should().Be(400);
        capturedQuery.Value.OutputHeight.Should().Be(400);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithExtractBandRenderingRule_ThreadsShiftedBands()
    {
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        // ExtractBand 0-based [2,1,0] -> canonical 1-based [3,2,1]; it supersedes bandIds.
        var request = CreateRequest(
            renderingRule: "{\"rasterFunction\":\"ExtractBand\",\"rasterFunctionArguments\":{\"BandIds\":[2,1,0]}}",
            bandIds: "0");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.Bands.Should().Equal(3, 2, 1);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithBandArithmeticNdviRenderingRule_ThreadsBandArithmeticOntoQuery()
    {
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        var request = CreateRequest(
            renderingRule: "{\"rasterFunction\":\"BandArithmetic\",\"rasterFunctionArguments\":{\"Method\":1,\"BandIndexes\":\"4 3\"}}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.BandArithmetic.Should().NotBeNull();
        capturedQuery.Value.BandArithmetic!.Value.VisibleBand.Should().Be(3);
        capturedQuery.Value.BandArithmetic.Value.InfraredBand.Should().Be(4);
        capturedQuery.Value.BandArithmetic.Value.Method.Should().Be(RasterBandArithmeticMethod.Ndvi);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithBandArithmeticUnsupportedMethod_ReturnsNotImplemented()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(
            renderingRule: "{\"rasterFunction\":\"BandArithmetic\",\"rasterFunctionArguments\":{\"Method\":3,\"BandIndexes\":\"2 1\"}}");
        var result = await _handler.ExportImageAsync(context, 1, request);
        // Not-implemented operations surface body error.code 501 (pass-through), not the 500 collapse.
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithBandArithmeticWrongBandCount_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(
            renderingRule: "{\"rasterFunction\":\"BandArithmetic\",\"rasterFunctionArguments\":{\"Method\":1,\"BandIndexes\":\"1 2 3\"}}");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithBandArithmeticAndBandIds_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        // BandArithmetic selects its own source bands; combining with bandIds is ambiguous.
        var request = CreateRequest(
            renderingRule: "{\"rasterFunction\":\"BandArithmetic\",\"rasterFunctionArguments\":{\"Method\":1,\"BandIndexes\":\"2 1\"}}",
            bandIds: "0,1");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithExtractBandByName_ReturnsNotImplemented()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(
            renderingRule: "{\"rasterFunction\":\"ExtractBand\",\"rasterFunctionArguments\":{\"BandNames\":[\"Red\"]}}");
        var result = await _handler.ExportImageAsync(context, 1, request);
        // Not-implemented operations surface body error.code 501 (pass-through), not the 500 collapse.
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithIdentityRenderingRule_ExportsNoOp()
    {
        // An Identity-only renderingRule is a documented no-op that the raster function
        // planner explicitly supports, so export proceeds with no stretch/colormap/clip/bands.
        SetupSuccessfulExport();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });

        var context = CreateImageServerContext();
        var request = CreateRequest(renderingRule: "{\"rasterFunction\":\"Identity\"}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        await _rasterStore.Received()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.Stretch.Should().BeNull();
        capturedQuery.Value.Colormap.Should().BeNull();
        capturedQuery.Value.RenderingClip.Should().BeNull();
        capturedQuery.Value.Bands.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithMosaicRule_ExportsMosaic()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(
            [
                CreateTestRasterInfo(),
                CreateTestRasterInfo() with { Id = 101, Name = "second-raster" }
            ]);

        long[]? capturedRasterIds = null;
        RasterMergeStrategy? capturedMergeStrategy = null;
        SetupMosaicCapture(
            callInfo =>
            {
                capturedRasterIds = callInfo.ArgAt<long[]>(1);
                capturedMergeStrategy = callInfo.ArgAt<RasterMergeStrategy>(2);
            });
        SetupTemporaryStorage();

        var context = CreateImageServerContext();
        var request = CreateRequest(mosaicRule: "{\"mergeStrategy\":\"max\"}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedRasterIds.Should().NotBeNull();
        capturedRasterIds!.Should().Equal(100L, 101L);
        capturedMergeStrategy.Should().NotBeNull();
        capturedMergeStrategy!.Value.Should().Be(RasterMergeStrategy.Max);
        await _rasterStore.Received(1)
            .ExportMosaicAsync(
                1,
                Arg.Any<long[]>(),
                RasterMergeStrategy.Max,
                Arg.Any<RasterQuery>(),
                Arg.Any<RasterMosaicOrdering>(),
                Arg.Any<RasterMosaicAttributeSort?>(),
                Arg.Any<CancellationToken>());
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithByDateMosaicMethod_MapsToNewestOrdering()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(
            [
                CreateTestRasterInfo(),
                CreateTestRasterInfo() with { Id = 101, Name = "second-raster" }
            ]);

        RasterMosaicOrdering? capturedOrdering = null;
        SetupMosaicCapture(callInfo => capturedOrdering = callInfo.ArgAt<RasterMosaicOrdering>(4));
        SetupTemporaryStorage();

        var context = CreateImageServerContext();
        // esriMosaicAttribute over an acquisition date field, descending (default).
        var request = CreateRequest(
            mosaicRule: "{\"mosaicMethod\":\"esriMosaicAttribute\",\"sortField\":\"AcquisitionDate\"}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedOrdering.Should().Be(RasterMosaicOrdering.AcquisitionNewest);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithByDateAscendingMosaicMethod_MapsToOldestOrdering()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(
            [
                CreateTestRasterInfo(),
                CreateTestRasterInfo() with { Id = 101, Name = "second-raster" }
            ]);

        RasterMergeStrategy? capturedMergeStrategy = null;
        RasterMosaicOrdering? capturedOrdering = null;
        SetupMosaicCapture(callInfo =>
        {
            capturedMergeStrategy = callInfo.ArgAt<RasterMergeStrategy>(2);
            capturedOrdering = callInfo.ArgAt<RasterMosaicOrdering>(4);
        });
        SetupTemporaryStorage();

        var context = CreateImageServerContext();
        var request = CreateRequest(
            mosaicRule: "{\"mosaicMethod\":\"esriMosaicAttribute\",\"sortField\":\"AcquisitionDate\",\"ascending\":true}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedMergeStrategy.Should().Be(RasterMergeStrategy.Newest);
        capturedOrdering.Should().Be(RasterMosaicOrdering.AcquisitionOldest);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithNorthwestMosaicMethod_MapsToNorthwestOrdering()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(
            [
                CreateTestRasterInfo(),
                CreateTestRasterInfo() with { Id = 101, Name = "second-raster" }
            ]);

        RasterMosaicOrdering? capturedOrdering = null;
        SetupMosaicCapture(callInfo => capturedOrdering = callInfo.ArgAt<RasterMosaicOrdering>(4));
        SetupTemporaryStorage();

        var context = CreateImageServerContext();
        var request = CreateRequest(mosaicRule: "{\"mosaicMethod\":\"esriMosaicNorthwest\"}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedOrdering.Should().Be(RasterMosaicOrdering.Northwest);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithLockRasterMosaicMethod_RestrictsCompositeToLockedIds()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(
            [
                CreateTestRasterInfo(),
                CreateTestRasterInfo() with { Id = 101, Name = "second-raster" },
                CreateTestRasterInfo() with { Id = 102, Name = "third-raster" }
            ]);

        long[]? capturedRasterIds = null;
        RasterMosaicOrdering? capturedOrdering = null;
        SetupMosaicCapture(callInfo =>
        {
            capturedRasterIds = callInfo.ArgAt<long[]>(1);
            capturedOrdering = callInfo.ArgAt<RasterMosaicOrdering>(4);
        });
        SetupTemporaryStorage();

        var context = CreateImageServerContext();
        // Lock to ids 100 and 102; id 101 must be dropped from the composite.
        var request = CreateRequest(mosaicRule: "{\"mosaicMethod\":\"esriMosaicLockRaster\",\"lockRasterIds\":[100,102]}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedRasterIds.Should().NotBeNull();
        capturedRasterIds!.Should().Equal(100L, 102L);
        capturedOrdering.Should().Be(RasterMosaicOrdering.LockOrder);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithLockRasterMosaicMethodAndNoMatchingIds_ReturnsNotFound()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(
            [
                CreateTestRasterInfo(),
                CreateTestRasterInfo() with { Id = 101, Name = "second-raster" }
            ]);

        var context = CreateImageServerContext();
        // None of the selected rasters (100, 101) match the locked id 999.
        var request = CreateRequest(mosaicRule: "{\"mosaicMethod\":\"esriMosaicLockRaster\",\"lockRasterIds\":[999]}");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status404NotFound);
        await _rasterStore.DidNotReceive()
            .ExportMosaicAsync(
                1,
                Arg.Any<long[]>(),
                Arg.Any<RasterMergeStrategy>(),
                Arg.Any<RasterQuery>(),
                Arg.Any<RasterMosaicOrdering>(),
                Arg.Any<RasterMosaicAttributeSort?>(),
                Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithMosaicRuleAndSingleRaster_AllowsExport()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo() with { Width = 100, Height = 20000 }]);
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterResult());
        SetupTemporaryStorage();
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        // A single raster matching the locked id short-circuits to the single-raster export path.
        var request = CreateRequest(mosaicRule: "{\"mosaicMethod\":\"esriMosaicLockRaster\",\"lockRasterIds\":[100]}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithSeamlineMosaicMethodAndMultipleRasters_CompositesWithSeamlineOrdering()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(
            [
                CreateTestRasterInfo(),
                CreateTestRasterInfo() with { Id = 101, Name = "second-raster" }
            ]);

        RasterMosaicOrdering capturedOrdering = RasterMosaicOrdering.AcquisitionNewest;
        SetupMosaicCapture(callInfo => capturedOrdering = callInfo.ArgAt<RasterMosaicOrdering>(4));
        SetupTemporaryStorage();

        var context = CreateImageServerContext();
        var request = CreateRequest(mosaicRule: "{\"mosaicMethod\":\"esriMosaicSeamline\"}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        // esriMosaicSeamline is now implemented: it composites via the seamline ordering
        // so each raster is clipped to its persisted cutline before the union.
        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedOrdering.Should().Be(RasterMosaicOrdering.Seamline);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithExplicitPixelType_ReturnsNotImplemented()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(pixelType: "U8");
        var result = await _handler.ExportImageAsync(context, 1, request);
        // Not-implemented operations surface body error.code 501 (pass-through), not the 500 collapse.
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithUnknownPixelType_AllowsExport()
    {
        SetupSuccessfulExport();

        var context = CreateImageServerContext();
        var request = CreateRequest(pixelType: "UNKNOWN");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithImageFormat_ReturnsInlineBytesWithoutTemporaryStorage()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterResult());

        var context = CreateImageServerContext();
        var request = CreateRequest(responseFormat: "image");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.ContentType.Should().Be("image/png");
        context.Response.Body.Position = 0;
        using var reader = new BinaryReader(context.Response.Body);
        reader.ReadBytes((int)context.Response.Body.Length).Should().Equal(CreateTestRasterResult().Data);

        await _temporaryFileService.DidNotReceive()
            .StoreTemporaryFileAsync(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<ClaimsPrincipal?>(),
                Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithMultidimensionalDefinition_UsesCanonicalSliceReader()
    {
        var expected = CreateTestRasterResult() with
        {
            Width = 4,
            Height = 3,
            Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
        };
        _zarrRasterSliceReader.ReadAsync(
                1,
                Arg.Any<ZarrRasterSliceReadRequest>(),
                Arg.Any<ICoordinateTransformService?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ZarrRasterSliceReadResult(
                ZarrRasterSliceReadStatus.Success,
                expected,
                "temperature",
                1,
                null));
        var context = CreateImageServerContext();
        var request = new ExportImageRequest
        {
            Bbox = "-180,-90,180,90",
            BboxSr = "4326",
            ImageSr = "4326",
            Size = "4,3",
            Format = "png",
            MultidimensionalDefinition =
                "[{\"variableName\":\"temperature\",\"dimensionName\":\"elevation\",\"values\":[333.3333]}]",
            F = "image",
        };

        var result = await _handler.ExportImageAsync(context, 1, request);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.ContentType.Should().Be("image/png");
        context.Response.Body.Position = 0;
        using var reader = new BinaryReader(context.Response.Body);
        reader.ReadBytes((int)context.Response.Body.Length).Should().Equal(expected.Data);
        await _zarrRasterSliceReader.Received(1).ReadAsync(
            1,
            Arg.Is<ZarrRasterSliceReadRequest>(slice =>
                slice.OutputWidth == 4 &&
                slice.OutputHeight == 3 &&
                slice.InputSrid == 4326 &&
                slice.OutputSrid == 4326 &&
                slice.Selections.Count == 1),
            Arg.Any<ICoordinateTransformService?>(),
            Arg.Any<CancellationToken>());
        await _rasterStore.DidNotReceiveWithAnyArgs().QueryRastersAsync(default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_MultidimReprojected_ThreadsOutputSridToSliceReader()
    {
        // ExportImage of a Zarr slice now supports reprojection between bboxSR and imageSR.
        SetupMultidimSliceReader(CreateMultidimRasterResult(), CreateMultidimRgba());

        var context = CreateImageServerContext();
        var request = CreateMultidimRequest(bboxSr: "4326", imageSr: "3857");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        await _zarrRasterSliceReader.Received(1).ReadAsync(
            1,
            Arg.Is<ZarrRasterSliceReadRequest>(slice => slice.InputSrid == 4326 && slice.OutputSrid == 3857),
            Arg.Any<ICoordinateTransformService?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_MultidimJpeg_ReturnsInlineJpeg()
    {
        // JPEG output is now supported for multidimensional Zarr slices.
        SetupMultidimSliceReader(CreateMultidimRasterResult(), CreateMultidimRgba());

        var context = CreateImageServerContext();
        var request = CreateMultidimRequest(format: "jpeg", responseFormat: "image");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.ContentType.Should().Be("image/jpeg");
        context.Response.Body.Length.Should().BeGreaterThan(0);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_MultidimTiff_ReturnsInlineTiff()
    {
        // TIFF output is now supported for multidimensional Zarr slices.
        SetupMultidimSliceReader(CreateMultidimRasterResult(), CreateMultidimRgba());

        var context = CreateImageServerContext();
        var request = CreateMultidimRequest(format: "tiff", responseFormat: "image");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.ContentType.Should().Be("image/tiff");
        // Baseline TIFF little-endian magic: "II" 0x2A00.
        context.Response.Body.Position = 0;
        using var reader = new BinaryReader(context.Response.Body);
        var header = reader.ReadBytes(4);
        header[0].Should().Be((byte)'I');
        header[1].Should().Be((byte)'I');
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_MultidimBilinearInterpolation_ThreadsResamplingToSliceReader()
    {
        // Bilinear/cubic interpolation is now supported for multidimensional Zarr slices.
        SetupMultidimSliceReader(CreateMultidimRasterResult(), CreateMultidimRgba());

        var context = CreateImageServerContext();
        var request = CreateMultidimRequest(interpolation: "RSP_BilinearInterpolation");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        await _zarrRasterSliceReader.Received(1).ReadAsync(
            1,
            Arg.Is<ZarrRasterSliceReadRequest>(slice => slice.Resampling == ResamplingAlgorithm.Bilinear),
            Arg.Any<ICoordinateTransformService?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_MultidimColormapRenderingRule_ThreadsColormapToSliceReader()
    {
        // Stretch + Colormap rendering rules are now supported for Zarr slices.
        SetupMultidimSliceReader(CreateMultidimRasterResult(), CreateMultidimRgba());

        var context = CreateImageServerContext();
        var request = CreateMultidimRequest(
            renderingRule: """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[0,0,0,0],[255,255,255,255]]}}""");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        await _zarrRasterSliceReader.Received(1).ReadAsync(
            1,
            Arg.Is<ZarrRasterSliceReadRequest>(slice => slice.Colormap != null),
            Arg.Any<ICoordinateTransformService?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_MultidimStretchRenderingRule_ThreadsStretchToSliceReader()
    {
        // Stretch rendering rules are now supported for Zarr slices.
        SetupMultidimSliceReader(CreateMultidimRasterResult(), CreateMultidimRgba());

        var context = CreateImageServerContext();
        var request = CreateMultidimRequest(
            renderingRule: """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}""");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        await _zarrRasterSliceReader.Received(1).ReadAsync(
            1,
            Arg.Is<ZarrRasterSliceReadRequest>(slice => slice.Stretch != null),
            Arg.Any<ICoordinateTransformService?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_MultidimBandArithmeticRenderingRule_ReturnsNotImplemented()
    {
        // Band-oriented raster functions do not apply to a single-variable Zarr slice.
        SetupMultidimSliceReader(CreateMultidimRasterResult(), CreateMultidimRgba());

        var context = CreateImageServerContext();
        var request = CreateMultidimRequest(
            renderingRule: "{\"rasterFunction\":\"BandArithmetic\",\"rasterFunctionArguments\":{\"Method\":1,\"BandIndexes\":\"4 3\"}}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        await _zarrRasterSliceReader.DidNotReceiveWithAnyArgs()
            .ReadAsync(default, default!, default, default);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithJpegFormat_ReturnsOk()
    {
        SetupSuccessfulExport();

        var context = CreateImageServerContext();
        var request = CreateRequest(format: "jpeg");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithJpgPngFormat_MapsToPngAndReturnsOk()
    {
        // The GSR API for Python ImageryLayer.export_image() defaults to and sends the
        // GSR "jpgpng" format token (and the PNG bit-depth variants). The handler must
        // accept these aliases instead of rejecting them with HTTP 400.
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        var request = CreateRequest(format: "jpgpng");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutputFormat.Should().Be(RasterFormat.PNG);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithTiffCompression_MapsCompressionIntoRasterQuery()
    {
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult() with { ContentType = "image/tiff" };
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.tiff");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        var request = CreateRequest(format: "tiff", compression: "LZ77", compressionQuality: 80);
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutputFormat.Should().Be(RasterFormat.TIFF);
        capturedQuery.Value.TiffCompression.Should().Be(TiffCompression.Deflate);
        capturedQuery.Value.Quality.Should().Be(80);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_ForwardsCallerPrincipalToTemporaryStorage()
    {
        SetupSuccessfulExport();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "image-export-user")
        ], "test"));

        var context = CreateImageServerContext();
        context.User = principal;

        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        await _temporaryFileService.Received(1).StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Is<ClaimsPrincipal?>(candidate => ReferenceEquals(candidate, principal)),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithInterpolation_ReturnsOk()
    {
        SetupSuccessfulExport();

        var context = CreateImageServerContext();
        var request = CreateRequest(interpolation: "RSP_NearestNeighbor");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
    }

    [UnitTheory]
    [Operation(Operations.Export)]
    [InlineData("RSP_Majority")]
    [InlineData("bogus")]
    public async Task ExportImageAsync_UnsupportedInterpolation_ReturnsNotImplemented(string interpolation)
    {
        SetupSuccessfulExport();

        var context = CreateImageServerContext();
        var request = CreateRequest(interpolation: interpolation);
        var result = await _handler.ExportImageAsync(context, 1, request);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
    }

    [UnitTheory]
    [Operation(Operations.Export)]
    [InlineData("rsp_nearestneighbor", ResamplingAlgorithm.NearestNeighbor)]
    [InlineData("rsp_cubicconvolution", ResamplingAlgorithm.Bicubic)]
    public async Task ExportImageAsync_CaseInsensitiveInterpolation_MapsToExpectedAlgorithm(
        string interpolation,
        ResamplingAlgorithm expected)
    {
        SetupSuccessfulExport();
        RasterQuery? captured = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<RasterQuery>();
                return CreateTestRasterResult();
            });

        var context = CreateImageServerContext();
        var request = CreateRequest(interpolation: interpolation);
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        captured.Should().NotBeNull();
        captured!.Value.ResamplingAlgorithm.Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithImageSr_ReturnsOk()
    {
        SetupSuccessfulExport();

        var context = CreateImageServerContext();
        var request = CreateRequest(imageSr: "3857");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithBboxSr_PassesClipRegionSridToRasterStore()
    {
        SetupSuccessfulExport();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });

        var context = CreateImageServerContext();
        var request = CreateRequest(
            bbox: "-20037508,-20037508,20037508,20037508",
            bboxSr: "3857");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        var clipRegion = capturedQuery!.Value.ClipRegion;
        clipRegion.HasValue.Should().BeTrue();
        if (!clipRegion.HasValue)
        {
            throw new InvalidOperationException("Clip region should be set when bbox is provided.");
        }

        clipRegion.Value.Srid.Should().Be(3857);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithGsrJsonBboxSr_PassesParsedSridToRasterStore()
    {
        // GSR API for Python sends spatial references as GSR JSON ({"wkid":N}).
        SetupSuccessfulExport();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });

        var context = CreateImageServerContext();
        var request = CreateRequest(
            bbox: "-20037508,-20037508,20037508,20037508",
            bboxSr: "{\"wkid\":3857}",
            imageSr: "{\"latestWkid\":4326}");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutputSrid.Should().Be(4326);
        var clipRegion = capturedQuery.Value.ClipRegion;
        clipRegion.HasValue.Should().BeTrue();
        if (!clipRegion.HasValue)
        {
            throw new InvalidOperationException("Clip region should be set when bbox is provided.");
        }

        clipRegion.Value.Srid.Should().Be(3857);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_NullExtent_FallsBackToSelectedRasterExtent()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterResult());
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<System.Security.Claims.ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns((RasterExtent?)null);

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>().Which;
        var extent = jsonResult.Value!.Extent;
        extent.Should().NotBeNull();
        extent!.XMin.Should().Be(-180);
        extent.YMin.Should().Be(-90);
        extent.XMax.Should().Be(180);
        extent.YMax.Should().Be(90);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_ResponseContainsHrefAndDimensions()
    {
        SetupSuccessfulExport();

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>().Which;
        jsonResult.Value!.Href.Should().Be("http://localhost/temp/test.png");
        jsonResult.Value.Width.Should().Be(256);
        jsonResult.Value.Height.Should().Be(256);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_UsesExportedExtentWhenAvailable()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterResult() with
            {
                Srid = 3857,
                Extent = new RasterExtent
                {
                    XMin = -1000,
                    YMin = -500,
                    XMax = 1000,
                    YMax = 500,
                    Srid = 3857
                }
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<System.Security.Claims.ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);

        var jsonResult = result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>().Which;
        var extent = jsonResult.Value!.Extent;
        extent.Should().NotBeNull();
        extent!.XMin.Should().Be(-1000);
        extent.YMin.Should().Be(-500);
        extent.XMax.Should().Be(1000);
        extent.YMax.Should().Be(500);
        extent.SpatialReference.Wkid.Should().Be(3857);

        await _rasterStore.DidNotReceive()
            .GetExtentAsync(1, 100, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_RasterStoreThrows_ReturnsServerError()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Export failed"));

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status500InternalServerError);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_RasterProviderUnavailable_ReturnsServiceUnavailable()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TestDbException("Raster export provider failed"));

        var context = CreateImageServerContext();
        var request = CreateRequest(responseFormat: "image");
        var result = await _handler.ExportImageAsync(context, 1, request);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_TransientRasterSelectionFailure_ReturnsServiceUnavailable()
    {
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TestDbException("Private selection error"));
        var context = CreateImageServerContext();

        var result = await _handler.ExportImageAsync(context, 1, CreateRequest(responseFormat: "image"));

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_TransientExtentLookupFailure_ReturnsServiceUnavailable()
    {
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns([CreateTestRasterInfo() with { Extent = null }]);
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterResult());
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .ThrowsAsync(new TestDbException("Private extent error"));
        SetupTemporaryStorage();
        var context = CreateImageServerContext();

        var result = await _handler.ExportImageAsync(context, 1, CreateRequest(responseFormat: "json"));

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_NonTransientDatabaseError_RemainsServerError()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TestDbException("Private SQL details", transient: false));

        var context = CreateImageServerContext();
        var result = await _handler.ExportImageAsync(context, 1, CreateRequest(responseFormat: "image"));

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status500InternalServerError);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_UnavailableExportFormat_ReturnsNotImplementedWithoutProviderDetails()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new NotSupportedException("Private provider configuration details"));

        var context = CreateImageServerContext();
        var result = await _handler.ExportImageAsync(context, 1, CreateRequest(responseFormat: "image"));

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        (await reader.ReadToEndAsync()).Should().NotContain("Private provider configuration details");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_TemporaryStorageLimitExceeded_ReturnsServiceUnavailable()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterResult());
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<System.Security.Claims.ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .ThrowsAsync(new TemporaryStorageLimitExceededException("Storage is full", retryAfterSeconds: 42));

        var context = CreateImageServerContext();
        var request = CreateRequest();
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Retry-After"].ToString().Should().Be("42");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithBandIds_MapsZeroBasedIndicesToOneBasedBands()
    {
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        // GSR sends 0-based indices; the store uses 1-based bands.
        var request = CreateRequest(bandIds: "2,0,1");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.Bands.Should().Equal(3, 1, 2);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithInvalidBandIds_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(bandIds: "1,foo");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithValidNoData_ReturnsNotImplementedInsteadOfIgnoringIt()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(noData: "0,0,0", noDataInterpretation: "esriNoDataMatchAll");
        var result = await _handler.ExportImageAsync(context, 1, request);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status501NotImplemented);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithInvalidNoData_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(noData: "not-a-number");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithInvalidNoDataInterpretation_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(noDataInterpretation: "esriNoDataBogus");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithPng24Format_MapsToPngAndReturnsOk()
    {
        SetupLayerAndRasters();
        RasterQuery? capturedQuery = null;
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<RasterQuery>(2);
                return CreateTestRasterResult();
            });
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });

        var context = CreateImageServerContext();
        var request = CreateRequest(format: "png24");
        var result = await _handler.ExportImageAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<ExportImageResponse>>();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutputFormat.Should().Be(RasterFormat.PNG);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithGifFormat_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(format: "gif");
        var result = await _handler.ExportImageAsync(context, 1, request);
        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
        await _rasterStore.DidNotReceive()
            .ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());
    }

    private static DefaultHttpContext CreateImageServerContext()
    {
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/exportImage",
            services => services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>());
        context.User = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
        return context;
    }

    private void SetupLayerAndRasters()
    {
        _rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs([CreateTestRasterInfo()]);
    }

    private void SetupMosaicCapture(Action<NSubstitute.Core.CallInfo> capture)
    {
        _rasterStore.ExportMosaicAsync(
                1,
                Arg.Any<long[]>(),
                Arg.Any<RasterMergeStrategy>(),
                Arg.Any<RasterQuery>(),
                Arg.Any<RasterMosaicOrdering>(),
                Arg.Any<RasterMosaicAttributeSort?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capture(callInfo);
                return CreateTestRasterResult();
            });
    }

    private void SetupTemporaryStorage()
    {
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
    }

    private void SetupSuccessfulExport()
    {
        SetupLayerAndRasters();
        _rasterStore.ExportImageAsync(1, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(CreateTestRasterResult());
        _temporaryFileService.StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<System.Security.Claims.ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>())
            .Returns("/temp/test.png");
        _rasterStore.GetExtentAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 });
    }

    private void SetupMultidimSliceReader(RasterResult raster, byte[]? rgba)
    {
        _zarrRasterSliceReader.ReadAsync(
                1,
                Arg.Any<ZarrRasterSliceReadRequest>(),
                Arg.Any<ICoordinateTransformService?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ZarrRasterSliceReadResult(
                ZarrRasterSliceReadStatus.Success,
                raster,
                "temperature",
                1,
                null,
                rgba));
        SetupTemporaryStorage();
    }

    private static RasterResult CreateMultidimRasterResult() => new()
    {
        Data = new byte[] { 0x89, 0x50, 0x4E, 0x47 },
        ContentType = "image/png",
        Width = 4,
        Height = 3,
        Srid = 4326,
        Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
    };

    // A 4x3 RGBA buffer (48 bytes) matching CreateMultidimRasterResult so JPEG/TIFF re-encode.
    private static byte[] CreateMultidimRgba()
    {
        var rgba = new byte[4 * 3 * 4];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 10;
            rgba[i + 1] = 120;
            rgba[i + 2] = 240;
            rgba[i + 3] = 255;
        }

        return rgba;
    }

    private static ExportImageRequest CreateMultidimRequest(
        string format = "png",
        string? bboxSr = "4326",
        string? imageSr = "4326",
        string? interpolation = null,
        string? renderingRule = null,
        string responseFormat = "json") => new()
        {
            Bbox = "-180,-90,180,90",
            BboxSr = bboxSr,
            ImageSr = imageSr,
            Size = "4,3",
            Format = format,
            Interpolation = interpolation,
            RenderingRule = renderingRule,
            MultidimensionalDefinition =
                "[{\"variableName\":\"temperature\",\"dimensionName\":\"elevation\",\"values\":[333.3333]}]",
            F = responseFormat,
        };

    private static ExportImageRequest CreateRequest(
        string? bbox = null,
        int? size = null,
        string? rawSize = null,
        string? format = null,
        string? compression = null,
        int? compressionQuality = null,
        string? interpolation = null,
        string? imageSr = null,
        string? bboxSr = null,
        string? responseFormat = null,
        string? pixelType = null,
        string? renderingRule = null,
        string? mosaicRule = null,
        string? bandIds = null,
        string? noData = null,
        string? noDataInterpretation = null) => new()
        {
            Bbox = bbox,
            Size = rawSize ?? (size.HasValue
                ? $"{size.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)},{size.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                : null),
            Format = format ?? "png",
            Compression = compression,
            CompressionQuality = compressionQuality ?? 75,
            Interpolation = interpolation,
            ImageSr = imageSr,
            BboxSr = bboxSr,
            F = responseFormat ?? "json",
            PixelType = pixelType,
            RenderingRule = renderingRule,
            MosaicRule = mosaicRule,
            BandIds = bandIds,
            NoData = noData,
            NoDataInterpretation = noDataInterpretation ?? "esriNoDataMatchAny",
        };

    private static RasterInfo CreateTestRasterInfo() => ImageServerTestFixtures.CreateWorldRgbRasterInfo();

    private static RasterResult CreateTestRasterResult() => new()
    {
        Data = new byte[] { 0x89, 0x50, 0x4E, 0x47 },
        ContentType = "image/png",
        Width = 256,
        Height = 256,
        Srid = 4326
    };

    private sealed class TestDbException(string message, bool transient = true) : DbException(message)
    {
        public override bool IsTransient => transient;
    }

    private static byte[] ReadFileBytes(IResult result)
    {
        if (result is FileContentHttpResult content)
        {
            return content.FileContents.ToArray();
        }

        var file = result.Should().BeOfType<FileStreamHttpResult>().Subject;
        using var copy = new MemoryStream();
        file.FileStream.CopyTo(copy);
        return copy.ToArray();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WithInvalidPixelType_ReturnsBadRequest()
    {
        SetupLayerAndRasters();

        var context = CreateImageServerContext();
        var request = CreateRequest(pixelType: "INVALID_PIXEL_TYPE");
        var result = await _handler.ExportImageAsync(context, 1, request);

        await AssertGeoServicesErrorAsync(context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTheory]
    [InlineData("12", 12)]
    [InlineData("10,10", 10)]
    [InlineData("10.4,9.6", 10)]
    [InlineData("{\"x\":15,\"y\":25}", 20)]
    [InlineData("{\"x\":18.4}", 18)]
    public void CreateIdentifyRequest_WithScalarTupleOrJsonPixelSize_ParsesExpectedPixelSize(string rawPixelSize, int expected)
    {
        var values = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["geometry"] = "10,20",
            ["pixelSize"] = rawPixelSize
        };

        var request = Honua.Protocols.GeoServices.ImageServer.ImageServerEndpoints.CreateIdentifyRequest(values);
        request.PixelSize.Should().Be(expected);
    }
}
