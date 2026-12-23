// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerMeasureHandlerRegressionTests
{
    [UnitTheory]
    [InlineData("""{"rings":[[["bad",1],[0,0],[1,0],[1,1],[0,0]]]}""")]
    [InlineData("""{"rings":[[[0],[0,0],[1,0],[1,1],[0,0]]]}""")]
    [InlineData("""{"rings":["not-a-ring",[[0,0],[1,0],[1,1],[0,0]]]}""")]
    [InlineData("""{"rings":[[],[[0,0],[1,0],[1,1],[0,0]]]}""")]
    [InlineData("""{"rings":[[[0,0],[1,0],[1,1],[0,0]],[[2,2],[3,3]]]}""")]
    public async Task MeasureHandler_MalformedPolygonRingsOrVertices_ReturnsBadRequest(string fromGeometry)
    {
        var handler = new ImageServerMeasureHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326),
            NullLogger<ImageServerMeasureHandler>.Instance);
        var context = CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = ImageServerMeasureHandler.OperationAreaAndPerimeter,
            ["geometryType"] = "esriGeometryPolygon",
            ["fromGeometry"] = fromGeometry,
        };

        var code = await ExecuteAndReadErrorCodeAsync(
            await handler.MeasureAsync(context, 1, values, CancellationToken.None),
            context);

        code.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTheory]
    [InlineData("esriGeometryPoint", """{"x":1e400,"y":0}""")]
    [InlineData("esriGeometryPoint", """{"x":0,"y":0,"z":1e400}""")]
    [InlineData("esriGeometryEnvelope", """{"xmin":0,"ymin":0,"xmax":1e400,"ymax":1}""")]
    public async Task MeasureHandler_NonFinitePointOrEnvelopeCoordinate_ReturnsBadRequest(
        string geometryType,
        string fromGeometry)
    {
        var handler = new ImageServerMeasureHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326),
            NullLogger<ImageServerMeasureHandler>.Instance);
        var context = CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = geometryType == "esriGeometryPoint"
                ? ImageServerMeasureHandler.OperationPoint
                : ImageServerMeasureHandler.OperationAreaAndPerimeter,
            ["geometryType"] = geometryType,
            ["fromGeometry"] = fromGeometry,
        };

        var code = await ExecuteAndReadErrorCodeAsync(
            await handler.MeasureAsync(context, 1, values, CancellationToken.None),
            context);

        code.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task MeasureHandler_AntimeridianPolygonWithHole_ComputesCentroidNearDateLine()
    {
        // Exterior [179..181] x [0..2] (area 4, center 180.0); asymmetric hole [179.25..179.75] x [0.5..1.5]
        // (area 0.5, center 179.5) shifts centroid east to (4*180 - 0.5*179.5) / 3.5 = 180.0714286 => -179.9285714.
        var handler = new ImageServerMeasureHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326),
            NullLogger<ImageServerMeasureHandler>.Instance);
        var context = CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = ImageServerMeasureHandler.OperationCentroid,
            ["geometryType"] = "esriGeometryPolygon",
            ["fromGeometry"] = """
            {
                "rings": [
                    [[179,0],[-179,0],[-179,2],[179,2],[179,0]],
                    [[179.25,0.5],[179.75,0.5],[179.75,1.5],[179.25,1.5],[179.25,0.5]]
                ],
                "spatialReference": {"wkid": 4326}
            }
            """,
        };

        var result = await handler.MeasureAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var point = doc.RootElement.GetProperty("point").GetProperty("value");

        point.GetProperty("x").GetDouble().Should().BeApproximately(-179.92857142857142d, 1e-6);
        point.GetProperty("y").GetDouble().Should().BeApproximately(1d, 1e-6);
    }

    [UnitTest]
    public async Task MeasureHandler_AntimeridianDisjointEqualRings_ComputesCentroidNearDateLine()
    {
        var handler = new ImageServerMeasureHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326),
            NullLogger<ImageServerMeasureHandler>.Instance);
        var context = CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = ImageServerMeasureHandler.OperationCentroid,
            ["geometryType"] = "esriGeometryPolygon",
            ["fromGeometry"] = """
            {
                "rings": [
                    [[179,0],[179.5,0],[179.5,1],[179,1],[179,0]],
                    [[-179.5,0],[-179,0],[-179,1],[-179.5,1],[-179.5,0]]
                ],
                "spatialReference": {"wkid": 4326}
            }
            """,
        };

        var result = await handler.MeasureAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var point = doc.RootElement.GetProperty("point").GetProperty("value");

        Math.Abs(point.GetProperty("x").GetDouble()).Should().BeApproximately(180d, 1e-6);
        point.GetProperty("y").GetDouble().Should().BeApproximately(0.5d, 1e-6);
    }

    [UnitTheory]
    [InlineData(
        """{"x":500000,"y":4000000,"spatialReference":{"wkid":32618}}""",
        """{"x":-74.0,"y":40.7,"spatialReference":{"wkid":4326}}""")]
    [InlineData(
        """{"x":500000,"y":4000000,"spatialReference":{"wkid":32618}}""",
        """{"x":500100,"y":4000100,"spatialReference":{"wkid":32619}}""")]
    public async Task MeasureHandler_CrossSridDistanceWithoutTransformService_ReturnsNotImplemented(
        string fromGeometry,
        string toGeometry)
    {
        var handler = new ImageServerMeasureHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 32618),
            NullLogger<ImageServerMeasureHandler>.Instance);
        var context = CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = ImageServerMeasureHandler.OperationDistanceAndAngle,
            ["geometryType"] = "esriGeometryPoint",
            ["fromGeometry"] = fromGeometry,
            ["toGeometry"] = toGeometry,
        };

        var code = await ExecuteAndReadErrorCodeAsync(
            await handler.MeasureAsync(context, 1, values, CancellationToken.None),
            context);

        code.Should().Be(StatusCodes.Status501NotImplemented);
    }

    [UnitTest]
    public async Task MeasureHandler_ShadowHeightCrossSridWithoutTransformService_ReturnsNotImplemented()
    {
        var store = ImageServerProjectTestFixtures.CreateMeasureStore(
            srid: 32618,
            sensorMetadata: new RasterSensorMetadata
            {
                RasterDataId = 1,
                ExteriorOrientationJson = """{"sunElevation": 45.0}""",
            });
        var handler = new ImageServerMeasureHandler(
            store,
            NullLogger<ImageServerMeasureHandler>.Instance);
        var context = CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = ImageServerMeasureHandler.OperationHeightFromBaseAndTopShadow,
            ["geometryType"] = "esriGeometryPoint",
            ["fromGeometry"] = """{"x":500000,"y":4000000,"spatialReference":{"wkid":32618}}""",
            ["toGeometry"] = """{"x":-74.0,"y":40.7,"spatialReference":{"wkid":4326}}""",
        };

        var code = await ExecuteAndReadErrorCodeAsync(
            await handler.MeasureAsync(context, 1, values, CancellationToken.None),
            context);

        code.Should().Be(StatusCodes.Status501NotImplemented);
    }

    [UnitTest]
    public async Task MeasureHandler_SameSridPartialPointTransformFailure_FallsBackToPlanar()
    {
        var transformService = Substitute.For<ICoordinateTransformService>();
        transformService.TransformPointAsync(
                Arg.Any<double>(),
                Arg.Any<double>(),
                32618,
                4326,
                Arg.Any<CancellationToken>())
            .Returns(((double X, double Y)?)(-74.0, 40.7), ((double X, double Y)?)null);

        var handler = new ImageServerMeasureHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 32618),
            NullLogger<ImageServerMeasureHandler>.Instance,
            transformService: transformService);
        var context = CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = ImageServerMeasureHandler.OperationDistanceAndAngle,
            ["geometryType"] = "esriGeometryPoint",
            ["fromGeometry"] = """{"x":500000,"y":4000000,"spatialReference":{"wkid":32618}}""",
            ["toGeometry"] = """{"x":500100,"y":4000000,"spatialReference":{"wkid":32618}}""",
            ["linearUnit"] = "esriMeters",
        };

        var result = await handler.MeasureAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);

        doc.RootElement.GetProperty("distance").GetProperty("value").GetDouble()
            .Should().BeApproximately(100d, 1e-6);
    }

    [UnitTest]
    public async Task MeasureHandler_PartialRingReprojectionFailure_FallsBackAllRingsToPlanar()
    {
        var handler = new ImageServerMeasureHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 32618),
            NullLogger<ImageServerMeasureHandler>.Instance,
            transformService: CreateFirstRingOnlyTransformService());
        var context = CreateMeasureContext();
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["measureOperation"] = ImageServerMeasureHandler.OperationAreaAndPerimeter,
            ["geometryType"] = "esriGeometryPolygon",
            ["fromGeometry"] = """
            {
                "rings": [
                    [[0,0],[0,100],[100,100],[100,0],[0,0]],
                    [[40,40],[60,40],[60,60],[40,60],[40,40]]
                ],
                "spatialReference": {"wkid": 32618}
            }
            """,
            ["linearUnit"] = "esriMeters",
            ["areaUnit"] = "esriSquareMeters",
        };

        var result = await handler.MeasureAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);

        doc.RootElement.GetProperty("area").GetProperty("value").GetDouble()
            .Should().BeApproximately(9_600d, 1e-6);
        doc.RootElement.GetProperty("perimeter").GetProperty("value").GetDouble()
            .Should().BeApproximately(480d, 1e-6);
    }

    private static ICoordinateTransformService CreateFirstRingOnlyTransformService()
    {
        var transformService = Substitute.For<ICoordinateTransformService>();
        transformService.TransformPointsAsync(
                Arg.Any<double[]>(),
                Arg.Any<double[]>(),
                32618,
                4326,
                Arg.Any<CancellationToken>())
            .Returns(
                callInfo =>
                {
                    var xs = callInfo.ArgAt<double[]>(0);
                    var ys = callInfo.ArgAt<double[]>(1);
                    for (var i = 0; i < xs.Length; i++)
                    {
                        xs[i] = xs[i] / 1000d;
                        ys[i] = ys[i] / 1000d;
                    }

                    return true;
                },
                _ => false);
        return transformService;
    }

    private static DefaultHttpContext CreateMeasureContext()
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
        return ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/measure", services =>
        {
            services.AddSingleton<IMetadataV2GraphProvider>(ImageServerTestFixtures.BuildGraphWithLayer(1));
            services.AddSingleton(maskSource);
        });
    }

    private static async Task<int> ExecuteAndReadErrorCodeAsync(IResult result, HttpContext context)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        return doc.RootElement.GetProperty("error").GetProperty("code").GetInt32();
    }
}
