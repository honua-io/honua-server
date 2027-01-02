// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerFindHandlerTests
{
    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task FindAsync_WebMercator102100And3857_RanksNearestCenterFirst()
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(1, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    CreateItem((1, 500, 0, 3857)),
                    CreateItem((2, 10, 0, 3857)),
                ],
                TotalCount = 2,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        var handler = new ImageServerFindHandler(_graphProvider, reader, NullLogger<ImageServerFindHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["toGeometry"] = """{"x":0,"y":0,"spatialReference":{"wkid":102100}}""",
            ["maxCount"] = "1",
        };

        var result = await handler.FindAsync(CreateContext(), 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerFindResponse>>().Which;
        json.Value!.Images.Should().ContainSingle().Which.Id.Should().Be(2);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task FindAsync_DifferentSrid_TransformsCenterBeforeRanking()
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(1, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    CreateItem((1, -122.0, 38.0, 4326)),
                    CreateItem((2, 10, 0, 3857)),
                ],
                TotalCount = 2,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        var transform = CreatePointBatchTransform(1.0, 0.0);
        var handler = new ImageServerFindHandler(
            _graphProvider, reader, NullLogger<ImageServerFindHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["toGeometry"] = """{"x":0,"y":0,"spatialReference":{"wkid":3857}}""",
            ["maxCount"] = "1",
        };

        var result = await handler.FindAsync(CreateContext(transform), 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerFindResponse>>().Which;
        json.Value!.Images.Should().ContainSingle().Which.Id.Should().Be(1);
        await transform.Received(1).TransformPointsAsync(
            Arg.Is<double[]>(xs => xs.Length == 1 && Math.Abs(xs[0] - 1.0) < 1e-9),
            Arg.Is<double[]>(ys => ys.Length == 1 && Math.Abs(ys[0]) < 1e-9),
            4326,
            3857,
            Arg.Any<CancellationToken>());
    }

    private static ICoordinateTransformService CreatePointBatchTransform(double targetX, double targetY)
    {
        var transform = Substitute.For<ICoordinateTransformService>();
#pragma warning disable CA2012 // NSubstitute setup for a ValueTask-returning member.
        transform.TransformPointsAsync(
                Arg.Any<double[]>(), Arg.Any<double[]>(), 4326, 3857, Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.ArgAt<double[]>(0)[0] = targetX;
                callInfo.ArgAt<double[]>(1)[0] = targetY;
                return new ValueTask<bool>(true);
            });
#pragma warning restore CA2012
        return transform;
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task FindAsync_DifferentSridWithoutTransform_DoesNotRankAsDistanceZero()
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(1, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    CreateItem((1, 0, 0, 4326)),
                    CreateItem((2, 50, 0, 3857)),
                ],
                TotalCount = 2,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        var handler = new ImageServerFindHandler(_graphProvider, reader, NullLogger<ImageServerFindHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["toGeometry"] = """{"x":0,"y":0,"spatialReference":{"wkid":3857}}""",
            ["maxCount"] = "1",
        };

        var result = await handler.FindAsync(CreateContext(), 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerFindResponse>>().Which;
        json.Value!.Images.Should().ContainSingle().Which.Id.Should().Be(2);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task FindAsync_HighLatitudeGeographic4326_RanksByGeodesicDistance()
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(1, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    CreateItem((1, 1.2, 60.0, 4326)),
                    CreateItem((2, 0.0, 61.0, 4326)),
                ],
                TotalCount = 2,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        var handler = new ImageServerFindHandler(_graphProvider, reader, NullLogger<ImageServerFindHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["toGeometry"] = """{"x":0,"y":60,"spatialReference":{"wkid":4326}}""",
            ["maxCount"] = "1",
        };

        var result = await handler.FindAsync(CreateContext(), 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerFindResponse>>().Which;
        json.Value!.Images.Should().ContainSingle().Which.Id.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task FindAsync_WebMercatorAlias900913And3857_RanksNearestWithoutTransform()
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(1, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    CreateItem((1, 500, 0, 3857)),
                    CreateItem((2, 10, 0, 3857)),
                ],
                TotalCount = 2,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        var handler = new ImageServerFindHandler(_graphProvider, reader, NullLogger<ImageServerFindHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["toGeometry"] = """{"x":0,"y":0,"spatialReference":{"wkid":900913}}""",
            ["maxCount"] = "1",
        };

        var result = await handler.FindAsync(CreateContext(), 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerFindResponse>>().Which;
        json.Value!.Images.Should().ContainSingle().Which.Id.Should().Be(2);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task FindAsync_NullFootprintSridAgainstDeclaredTargetSrid_DoesNotCompareMismatchedCoordinates()
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(1, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    CreateItem((1, 0, 0, null)),
                    CreateItem((2, 50, 0, 3857)),
                ],
                TotalCount = 2,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        var handler = new ImageServerFindHandler(_graphProvider, reader, NullLogger<ImageServerFindHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["toGeometry"] = """{"x":0,"y":0,"spatialReference":{"wkid":3857}}""",
            ["maxCount"] = "1",
        };

        var result = await handler.FindAsync(CreateContext(), 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerFindResponse>>().Which;
        json.Value!.Images.Should().ContainSingle().Which.Id.Should().Be(2);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task FindAsync_WhenCatalogPageExceedsTransferLimit_ReportsExceededTransferLimit()
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(1, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    CreateItem((1, 10, 0, 3857)),
                    CreateItem((2, 20, 0, 3857)),
                ],
                TotalCount = 1200,
                ExceededTransferLimit = true,
                AggregateExtent = null,
            });
        var handler = new ImageServerFindHandler(_graphProvider, reader, NullLogger<ImageServerFindHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["toGeometry"] = """{"x":0,"y":0,"spatialReference":{"wkid":3857}}""",
            ["maxCount"] = "2",
        };

        var context = CreateContext();
        var result = await handler.FindAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.TryGetProperty("exceededTransferLimit", out var exceeded).Should().BeTrue();
        exceeded.GetBoolean().Should().BeTrue();
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData(3857, 2)]
    [InlineData(4326, 3)]
    public async Task FindAsync_TargetWithoutSpatialReference_RanksInEachImagesOwnReference(
        int footprintSrid, long nearestObjectId)
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(1, Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items =
                [
                    CreateItem((1, 0, 80, footprintSrid)),
                    CreateItem((2, 0, 61, footprintSrid)),
                    CreateItem((3, 1.2, 60, footprintSrid)),
                ],
                TotalCount = 3,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        var handler = new ImageServerFindHandler(_graphProvider, reader, NullLogger<ImageServerFindHandler>.Instance);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["toGeometry"] = """{"x":0,"y":60}""",
            ["maxCount"] = "1",
        };

        var result = await handler.FindAsync(CreateContext(), 1, values, CancellationToken.None);

        var json = result.Should().BeOfType<JsonHttpResult<ImageServerFindResponse>>().Which;
        json.Value!.Images.Should().ContainSingle().Which.Id.Should().Be(nearestObjectId);
    }

    private static DefaultHttpContext CreateContext(ICoordinateTransformService? transform = null)
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
        return ImageServerTestFixtures.CreateContext("/find", services =>
        {
            services.AddSingleton(masks);
            if (transform is not null)
            {
                services.AddSingleton(transform);
            }
        });
    }

    private static ImageServerCatalogItem CreateItem((long ObjectId, double CenterX, double CenterY, int? Srid) item) => new()
    {
        ObjectId = item.ObjectId,
        Name = $"raster-{item.ObjectId}",
        CenterX = item.CenterX,
        CenterY = item.CenterY,
        FootprintSrid = item.Srid,
        Width = 64,
        Height = 64,
        MinPixelSize = 1,
        MaxPixelSize = 1,
        PixelType = "8BUI",
    };
}
