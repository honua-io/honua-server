// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerProjectAndSensorRegressionTests
{
    [UnitTest]
    public void HasHole_AntimeridianSameWindingHole_DetectsContainment()
    {
        var exterior = new (double X, double Y)[]
        {
            (179d, 0d), (-179d, 0d), (-179d, 1d), (179d, 1d), (179d, 0d),
        };
        var sameWindingHole = new (double X, double Y)[]
        {
            (-179.5d, 0.25d), (-179.5d, 0.75d), (179.5d, 0.75d), (179.5d, 0.25d), (-179.5d, 0.25d),
        };
        var reversedHole = sameWindingHole.Reverse().ToArray();
        var disjointRing = new (double X, double Y)[]
        {
            (0d, 0d), (1d, 0d), (1d, 1d), (0d, 1d), (0d, 0d),
        };

        var budget = new MensurationBudget(CancellationToken.None);
        var ring = new ImageServerMensurationMath.GeographicExteriorRing(exterior);

        ring.HasHole(reversedHole, budget).Should().BeTrue();
        ring.HasHole(sameWindingHole, budget).Should().BeTrue();
        ring.HasHole(disjointRing, budget).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("""{"sunElevation": "NaN"}""")]
    [InlineData("""{"sunElevation": "Infinity"}""")]
    [InlineData("""{"sunElevation": "-Infinity"}""")]
    public void TryReadSunGeometry_NonFiniteStringElevation_ReturnsNull(string json)
    {
        var metadata = new RasterSensorMetadata { RasterDataId = 1, ExteriorOrientationJson = json };
        ImageServerSensorModel.TryReadSunGeometry(metadata).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("""{"offNadirAngle": "NaN"}""")]
    [InlineData("""{"offNadirAngle": "Infinity"}""")]
    public void TryReadOffNadirAngle_NonFiniteString_ReturnsNull(string json)
    {
        var metadata = new RasterSensorMetadata { RasterDataId = 1, ExteriorOrientationJson = json };
        ImageServerSensorModel.TryReadOffNadirAngle(metadata).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void TryReadRpc_NonFiniteStringScale_ReturnsNull(string scale)
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = $$"""
            {
                "sampleOffset": 0, "lineOffset": 0, "longOffset": 0, "latOffset": 0,
                "sampleScale": "{{scale}}", "lineScale": 1, "longScale": 1, "latScale": 1
            }
            """,
        };

        ImageServerSensorModel.TryReadRpc(metadata).Should().BeNull();
    }

    [UnitTheory]
    [InlineData(
        """["NaN",0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""")]
    [InlineData(
        """["Infinity",0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""")]
    [InlineData(
        """[0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        "\"Infinity 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\"",
        """[1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""")]
    [InlineData(
        """[0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        """[0,0,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]""",
        "\"-Infinity 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\"")]
    public void TryReadRpc_NonFiniteCoefficients_ReturnsNull(
        string sampNum,
        string sampDen,
        string lineNum,
        string lineDen)
    {
        var metadata = new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = $$"""
            {
                "sampleOffset": 0, "lineOffset": 0, "longOffset": 0, "latOffset": 0,
                "sampleScale": 1, "lineScale": 1, "longScale": 1, "latScale": 1,
                "sampNumCoeff": {{sampNum}},
                "sampDenCoeff": {{sampDen}},
                "lineNumCoeff": {{lineNum}},
                "lineDenCoeff": {{lineDen}}
            }
            """,
        };

        var (rpc, error) = ImageServerSensorModel.ParseRpc(metadata);
        rpc.Should().BeNull();
        error.Should().Contain("malformed");
    }

    [UnitTheory]
    [InlineData("invalid")]
    [InlineData("inverse")]
    public async Task ProjectHandler_UnsupportedTransformationValue_ReturnsBadRequest(string transformation)
    {
        var handler = ImageServerProjectTestFixtures.CreateWgs84ProjectHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326, ImageServerProjectTestFixtures.BuildMinimalRpcMetadata()));
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["transformation"] = transformation,
            ["outSR"] = "4326",
            ["geometries"] = """{"geometryType":"esriGeometryPoint","geometries":[{"x":1000,"y":800}]}""",
        };

        var result = await handler.ProjectAsync(new DefaultHttpContext(), 1, values, CancellationToken.None);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task ProjectHandler_ImageTransformationWithInSr_ReturnsBadRequest()
    {
        var handler = ImageServerProjectTestFixtures.CreateWgs84ProjectHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326, ImageServerProjectTestFixtures.BuildMinimalRpcMetadata()));
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["transformation"] = "image",
            ["inSR"] = "4326",
            ["outSR"] = "4326",
            ["geometries"] = """{"geometryType":"esriGeometryPoint","geometries":[{"x":1000,"y":800}]}""",
        };

        var result = await handler.ProjectAsync(new DefaultHttpContext(), 1, values, CancellationToken.None);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task ProjectHandler_ImageTransformationWithoutInSr_ReturnsGroundPoint()
    {
        var handler = ImageServerProjectTestFixtures.CreateWgs84ProjectHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326, ImageServerProjectTestFixtures.BuildMinimalRpcMetadata()));
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/project");
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["transformation"] = "IMAGE",
            ["outSR"] = "4326",
            ["geometries"] = """{"geometryType":"esriGeometryPoint","geometries":[{"x":1000,"y":800}]}""",
        };

        var result = await handler.ProjectAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var point = doc.RootElement.GetProperty("geometries")[0];
        point.GetProperty("x").GetDouble().Should().BeApproximately(-120d, 1e-9);
        point.GetProperty("y").GetDouble().Should().BeApproximately(35d, 1e-9);
    }

    [UnitTheory]
    [InlineData("""[{"x":"abc","y":1}]""")]
    [InlineData("""{"geometryType":"esriGeometryPolygon","geometries":[{"rings":"bad"}]}""")]
    public async Task ProjectHandler_GeometryFieldWithWrongJsonType_ReturnsBadRequest(string geometries)
    {
        var handler = ImageServerProjectTestFixtures.CreateWgs84ProjectHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326));
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/project");
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["inSR"] = "4326",
            ["outSR"] = "4326",
            ["geometries"] = geometries,
        };

        var result = await handler.ProjectAsync(context, 1, values, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var body = await reader.ReadToEndAsync();
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.TryGetProperty("error", out var error).Should().BeTrue(body);
        error.GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("Invalid geometry input.");
    }

    [UnitTheory]
    [MemberData(nameof(ImageServerSensorModelTests.UnconvergedOrSingularRpcCases), MemberType = typeof(ImageServerSensorModelTests))]
    public async Task ProjectHandler_UnconvergedOrSingularRpcInversion_ReturnsBadRequest(
        string rpcJson,
        double sample,
        double line)
    {
        var metadata = new RasterSensorMetadata { RasterDataId = 1, RpcJson = rpcJson };
        var handler = ImageServerProjectTestFixtures.CreateWgs84ProjectHandler(
            ImageServerProjectTestFixtures.CreateMeasureStore(srid: 4326, metadata));
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["transformation"] = "image",
            ["outSR"] = "4326",
            ["geometries"] = $$"""{"geometryType":"esriGeometryPoint","geometries":[{"x":{{sample}},"y":{{line}}}]}""",
        };

        var result = await handler.ProjectAsync(new DefaultHttpContext(), 1, values, CancellationToken.None);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }
}
