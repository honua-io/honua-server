// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Caching;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerCogTileRefusalTests
{
    private readonly ICogTileResolver _resolver = Substitute.For<ICogTileResolver>();
    private readonly ImageServerTileHandler _handler;
    private readonly GridGeometry _worldCrs84Quad;

    public ImageServerCogTileRefusalTests()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.QueryRastersAsync(default, default, default).ReturnsForAnyArgs(Array.Empty<RasterInfo>());
        _handler = new ImageServerTileHandler(
            ImageServerTestFixtures.BuildGraphWithLayer(1), rasterStore, NullLogger<ImageServerTileHandler>.Instance, _resolver);
        new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()))
            .TryGetGeometry(TileMatrixSetRegistry.WorldCrs84QuadId, 0, out var grid).Should().BeTrue();
        _worldCrs84Quad = grid!;
    }

    // protects=clients can tell a refused COG tile from a missing one; fails_when=a refusal becomes a 404, a 200 envelope
    // or loses its code; no_claim=which COGs are refused.
    [UnitTheory]
    [Operation(Operations.ErrorHandling)]
    [InlineData(CogTileFailureReason.BudgetExceeded, 400, "raster_budget_exceeded")]
    [InlineData(CogTileFailureReason.CrsTransformUnavailable, 400, "crs_transform_unavailable")]
    [InlineData(CogTileFailureReason.UnsupportedCodec, 415, "unsupported_codec")]
    [InlineData(CogTileFailureReason.UnsupportedSampleType, 415, "unsupported_sample_type")]
    public async Task GetTile_RefusedCogTile_CarriesStatusAndCodeInBothTileRoutes(CogTileFailureReason reason, int status, string code)
    {
        _resolver.GetTileForLayerAsync(Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(null, false) { Failure = new CogTileFailure(reason, "Explains the remedy.") });

        foreach (var (actualStatus, body) in new[] { await GetWebMercatorTileAsync(), await GetGridTileAsync() })
        {
            actualStatus.Should().Be(status);
            using var envelope = JsonDocument.Parse(body);
            envelope.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(status);
            body.Should().Contain(code).And.Contain("Explains the remedy.");
        }
    }

    // protects=grid tiles ask for the COG tile of their own matrix set; fails_when=the grid route skips COGs or asks for
    // Web Mercator indices; no_claim=pixels of the returned tile.
    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetGridImageTileAsync_CogOnlyLayer_RequestsTheTileOfThatMatrixSet()
    {
        _resolver.GetTileForLayerAsync(
                new CogLayerTileRequest
                {
                    LayerId = 1,
                    TileMatrixSetId = TileMatrixSetRegistry.WorldCrs84QuadId,
                    Level = 0,
                    Row = 0,
                    Col = 1,
                    Format = RasterFormat.PNG,
                },
                Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(new RasterResult { Data = [1, 2, 3], ContentType = "image/png", Width = 256, Height = 256 }, false));

        var result = await _handler.GetGridImageTileAsync(CreateContext(), 1, _worldCrs84Quad, level: 0, row: 0, col: 1, "png");

        result.Should().BeOfType<FileContentHttpResult>().Which.FileContents.ToArray().Should().Equal(1, 2, 3);
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public async Task GetTile_StorageOutage_Returns503InBothTileRoutes()
    {
        _resolver.GetTileForLayerAsync(Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(null, false) { ReadFailed = true });

        var webContext = CreateContext();
        var (webStatus, webBody) = await ExecuteAsync(webContext, await _handler.GetImageTileAsync(webContext, 1, level: 0, row: 0, col: 0, "png"));
        AssertServiceUnavailable(webContext, webStatus, webBody);

        var gridContext = CreateContext();
        var (gridStatus, gridBody) = await ExecuteAsync(gridContext, await _handler.GetGridImageTileAsync(gridContext, 1, _worldCrs84Quad, level: 0, row: 0, col: 0, "png"));
        AssertServiceUnavailable(gridContext, gridStatus, gridBody);
    }

    [UnitTest]
    [Operation(Operations.GetTile)]
    public async Task GetTile_ReadFailedButLaterCogAnswered_ReturnsTile()
    {
        _resolver.GetTileForLayerAsync(Arg.Any<CogLayerTileRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CogTileLookup(
                new RasterResult { Data = [4, 5, 6], ContentType = "image/png", Width = 256, Height = 256 },
                false)
            {
                ReadFailed = true,
            });

        var result = await _handler.GetImageTileAsync(CreateContext(), 1, level: 0, row: 0, col: 0, "png");

        result.Should().BeOfType<FileContentHttpResult>().Which.FileContents.ToArray().Should().Equal(4, 5, 6);
    }

    private static void AssertServiceUnavailable(HttpContext context, int status, string body)
    {
        status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        using var envelope = JsonDocument.Parse(body);
        envelope.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status503ServiceUnavailable);
        body.Should().Contain("could not be read");
        BypassOutputCacheOnErrorEnvelopePolicy.TryGetErrorEnvelopeCode(context, out var cachedCode).Should().BeTrue();
        cachedCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    private async Task<(int Status, string Body)> GetWebMercatorTileAsync()
    {
        var context = CreateContext();
        return await ExecuteAsync(context, await _handler.GetImageTileAsync(context, 1, level: 0, row: 0, col: 0, "png"));
    }

    private async Task<(int Status, string Body)> GetGridTileAsync()
    {
        var context = CreateContext();
        return await ExecuteAsync(context, await _handler.GetGridImageTileAsync(context, 1, _worldCrs84Quad, level: 0, row: 0, col: 0, "png"));
    }

    private static DefaultHttpContext CreateContext() => ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/tile/0/0/0");

    private static async Task<(int Status, string Body)> ExecuteAsync(HttpContext context, IResult result)
    {
        using var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }
}
