// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.GeometryService.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

public sealed partial class GeometryServiceAdvancedOperationsTests
{
    [IntegrationTest]
    [Operation(Operations.Intersect)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/intersect")]
    public async Task Intersect_PolygonsSharingAnEdge_ReturnsEmptyPolygon()
    {
        var rings = await IntersectPolygonRingsAsync("""{"rings": [[[1,0],[2,0],[2,1],[1,1],[1,0]]]}""");

        rings.GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Intersect)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/intersect")]
    public async Task Intersect_PolygonsSharingACorner_ReturnsEmptyPolygon()
    {
        var rings = await IntersectPolygonRingsAsync("""{"rings": [[[1,1],[2,1],[2,2],[1,2],[1,1]]]}""");

        rings.GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Intersect)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/intersect")]
    public async Task Intersect_PolygonByCrossingPolyline_ReturnsThePathInside()
    {
        var geometry = await IntersectUnitSquareAsync("""{"paths": [[[-1,0.5],[2,0.5]]]}""");

        geometry.TryGetProperty("paths", out var paths).Should().BeTrue();
        paths.GetArrayLength().Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Intersect)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/intersect")]
    public async Task Intersect_PolygonByPolylineCrossingAndTouchingCorner_ReturnsThePathInside()
    {
        var geometry = await IntersectUnitSquareAsync("""{"paths": [[[-1,0.5],[2,0.5]], [[2,2],[1,1],[2,1.5]]]}""");

        geometry.TryGetProperty("paths", out var paths).Should().BeTrue();
        paths.GetArrayLength().Should().Be(1);
        paths[0].EnumerateArray().Should().OnlyContain(vertex => Math.Abs(vertex[1].GetDouble() - 0.5) < 1e-9);
    }

    private async Task<JsonElement> IntersectPolygonRingsAsync(string operatorPolygon)
    {
        var geometry = await IntersectUnitSquareAsync(operatorPolygon);
        geometry.TryGetProperty("rings", out var rings).Should().BeTrue();
        return rings;
    }

    [IntegrationTest]
    [Operation(Operations.Intersect)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/intersect")]
    public async Task Intersect_PolygonByCrossingPolyline_NamesThePolylineResultType()
    {
        var response = await OverlayUnitSquareAsync("intersect", """{"paths": [[[-1,0.5],[2,0.5]]]}""");

        response.GeometryType.Should().Be("esriGeometryPolyline");
    }

    [IntegrationTest]
    [Operation(Operations.Intersect)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/intersect")]
    public async Task Intersect_PolygonByPolylineOutside_ReturnsEmptyPaths()
    {
        var response = await OverlayUnitSquareAsync("intersect", """{"paths": [[[5,5],[6,6]]]}""");

        response.GeometryType.Should().Be("esriGeometryPolyline");
        response.Geometries![0].GetProperty("paths").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Difference)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/difference")]
    public async Task Difference_PolygonByCrossingPolyline_KeepsThePolygon()
    {
        var response = await OverlayUnitSquareAsync("difference", """{"paths": [[[-1,0.5],[2,0.5]]]}""");

        response.GeometryType.Should().Be("esriGeometryPolygon");
        response.Geometries![0].GetProperty("rings").GetArrayLength().Should().Be(1);
    }

    private async Task<JsonElement> IntersectUnitSquareAsync(string operatorGeometry)
        => (await OverlayUnitSquareAsync("intersect", operatorGeometry)).Geometries![0];

    private async Task<GeometryServiceResponse> OverlayUnitSquareAsync(string operation, string operatorGeometry)
    {
        var body = $$"""
        {
            "geometries": {
                "geometryType": "esriGeometryPolygon",
                "geometries": [
                    {"rings": [[[0,0],[0,1],[1,1],[1,0],[0,0]]]}
                ]
            },
            "geometry": {{operatorGeometry}},
            "sr": "3857"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/Utilities/Geometry/GeometryServer/{operation}",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(1);
        return result;
    }
}
