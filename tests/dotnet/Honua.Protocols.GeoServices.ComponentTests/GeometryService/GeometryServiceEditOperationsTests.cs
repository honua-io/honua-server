// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.GeometryService.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

[Protocol(TestProtocols.GeometryService)]
[Collection("Database.GeoServicesRaster")]
public sealed class GeometryServiceEditOperationsTests
{
    private readonly GeometryServiceComponentFixture _fixture;

    public GeometryServiceEditOperationsTests(GeometryServiceComponentFixture fixture)
    {
        _fixture = fixture;
    }

    // --- cut ---

    [IntegrationTest]
    [Operation(Operations.Cut)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/cut")]
    public async Task Cut_PostPolygonByCutter_ReturnsTwoPieces()
    {
        // A unit square cut by a vertical line through x=0.5 yields two halves.
        var body = """
        {
            "target": {
                "geometryType": "esriGeometryPolygon",
                "geometries": [
                    {"rings": [[[0,0],[1,0],[1,1],[0,1],[0,0]]]}
                ]
            },
            "cutter": {
                "paths": [[[0.5,-1],[0.5,2]]]
            },
            "sr": "4326"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/cut",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceCutResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(2);
        result.CutIndexes.Should().NotBeNull();
        result.CutIndexes!.Should().OnlyContain(index => index == 0);
    }

    [IntegrationTest]
    [Operation(Operations.Cut)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/cut")]
    public async Task Cut_PostPolylineByCrossingCutter_SplitsLine()
    {
        var body = """
        {
            "target": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [
                    {"paths": [[[0,0],[4,0]]]}
                ]
            },
            "cutter": {
                "paths": [[[2,-1],[2,1]]]
            },
            "sr": "4326"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/cut",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceCutResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCountGreaterThanOrEqualTo(2);
    }

    [IntegrationTest]
    [Operation(Operations.Cut)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/cut")]
    public async Task Cut_GetMissingCutter_Returns400()
    {
        var target = Uri.EscapeDataString("""{"geometryType":"esriGeometryPolygon","geometries":[{"rings":[[[0,0],[1,0],[1,1],[0,1],[0,0]]]}]}""");
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/Utilities/Geometry/GeometryServer/cut?target={target}&sr=4326");
        await response.AssertGeoServicesErrorAsync(400);
    }

    // --- trimExtend ---

    [IntegrationTest]
    [Operation(Operations.TrimExtend)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/trimExtend")]
    public async Task TrimExtend_PostExtendsPolylineToTrimLine_ReturnsLongerLine()
    {
        // The polyline ends at x=2; the trim line is the vertical line x=5.
        // Extending should lengthen the polyline so its end reaches x=5.
        var body = """
        {
            "polylines": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [
                    {"paths": [[[0,0],[2,0]]]}
                ]
            },
            "trimExtendTo": {
                "paths": [[[5,-2],[5,2]]]
            },
            "sr": "4326",
            "extendHow": "0"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/trimExtend",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(1);

        var geometry = result.Geometries![0];
        var paths = geometry.GetProperty("paths");
        var lastPath = paths[paths.GetArrayLength() - 1];
        var lastVertex = lastPath[lastPath.GetArrayLength() - 1];
        lastVertex[0].GetDouble().Should().BeApproximately(5.0, 0.001);
    }

    [IntegrationTest]
    [Operation(Operations.TrimExtend)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/trimExtend")]
    public async Task TrimExtend_PostTrimsPolylineAtCrossing_ReturnsShorterLine()
    {
        // The polyline runs to x=10 but crosses the trim line at x=3, so it is trimmed there.
        var body = """
        {
            "polylines": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [
                    {"paths": [[[0,0],[10,0]]]}
                ]
            },
            "trimExtendTo": {
                "paths": [[[3,-2],[3,2]]]
            },
            "sr": "4326"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/trimExtend",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(1);

        var paths = result.Geometries![0].GetProperty("paths");
        var lastPath = paths[paths.GetArrayLength() - 1];
        var lastVertex = lastPath[lastPath.GetArrayLength() - 1];
        lastVertex[0].GetDouble().Should().BeApproximately(3.0, 0.001);
    }

    [IntegrationTest]
    [Operation(Operations.TrimExtend)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/trimExtend")]
    public async Task TrimExtend_TrimLineOrientedSouth_KeepsEastPart()
    {
        // A south-oriented trim line has the east half on its left. The previous
        // implementation always kept the start of the line, so the first vertex was (0,0).
        var body = """
        {
            "polylines": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [
                    {"paths": [[[0,0],[10,0]]]}
                ]
            },
            "trimExtendTo": {
                "paths": [[[3,2],[3,-2]]]
            },
            "sr": "3857"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/trimExtend",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(1);

        var paths = result.Geometries![0].GetProperty("paths");
        var firstVertex = paths[0][0];
        firstVertex[0].GetDouble().Should().BeApproximately(3.0, 0.001);
        firstVertex[1].GetDouble().Should().BeApproximately(0.0, 0.001);
    }

    [IntegrationTest]
    [Operation(Operations.TrimExtend)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/trimExtend")]
    public async Task TrimExtend_GetMissingTrimLine_Returns400()
    {
        var polylines = Uri.EscapeDataString("""{"geometryType":"esriGeometryPolyline","geometries":[{"paths":[[[0,0],[2,0]]]}]}""");
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/Utilities/Geometry/GeometryServer/trimExtend?polylines={polylines}&sr=4326");
        await response.AssertGeoServicesErrorAsync(400);
    }

    // --- offset ---

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_PostPolyline_ReturnsParallelLine()
    {
        // Offsetting a horizontal line by +1 in the SR's native units (degrees on
        // sr=4326) should shift it to y=1. offsetUnit is omitted so the supplied
        // distance is taken directly in native units rather than being converted
        // from meters to degrees (1 m on sr=4326 would be ~8.98e-6 degrees).
        var body = """
        {
            "geometries": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [
                    {"paths": [[[0,0],[5,0]]]}
                ]
            },
            "sr": "4326",
            "offsetDistance": 1,
            "offsetHow": "esriGeometryOffsetRounded"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/offset",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(1);

        var paths = result.Geometries![0].GetProperty("paths");
        var firstPath = paths[0];
        var firstVertex = firstPath[0];
        Math.Abs(firstVertex[1].GetDouble()).Should().BeApproximately(1.0, 0.001);
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_GeographicAt60NWithMetersUnit_MatchesGroundDistance()
    {
        var body = """
        {
            "geometries": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [
                    {"paths": [[[0,60],[0,60.01]]]}
                ]
            },
            "sr": "4326",
            "offsetDistance": 100,
            "offsetUnit": "esriMeters",
            "offsetHow": "esriGeometryOffsetRounded"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/offset",
            requestContent);

        response.Be200Ok();
        var result = JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(), GeometryServiceJsonContext.Default.GeometryServiceResponse);
        var x = result!.Geometries![0].GetProperty("paths")[0][0][0].GetDouble();
        // At 60N, 100 m east is ~0.0017921 deg on WGS84 (isotropic equatorial scaling yields ~0.0008993 deg).
        Math.Abs(x).Should().BeApproximately(0.0017921, 0.00002);
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_WebMercatorAt60NWithMetersUnit_MatchesGroundDistance()
    {
        var body = """
        {
            "geometries": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [
                    {"paths": [[[0,8399737.89],[0,8400737.89]]]}
                ]
            },
            "sr": "3857",
            "offsetDistance": 100,
            "offsetUnit": "esriMeters",
            "offsetHow": "esriGeometryOffsetRounded"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/offset",
            requestContent);

        response.Be200Ok();
        var result = JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(), GeometryServiceJsonContext.Default.GeometryServiceResponse);
        var x = result!.Geometries![0].GetProperty("paths")[0][0][0].GetDouble();
        // At 60N, sec(60N) = 2, so 100 ground meters is ~200 Mercator units.
        Math.Abs(x).Should().BeApproximately(200.0, 2.0);
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_PostPolygon_ShrinksArea()
    {
        var ring = await OffsetSquareAsync(offsetDistance: 1, offsetHow: "esriGeometryOffsetMitered");

        ShoelaceArea(ring).Should().BeApproximately(64, 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_PostPolygonNegativeDistance_GrowsArea()
    {
        var ring = await OffsetSquareAsync(offsetDistance: -1, offsetHow: "esriGeometryOffsetRounded");

        ShoelaceArea(ring).Should().BeApproximately(140 + Math.PI, 0.05);
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_PostPolygonMitered_KeepsSquareCorners()
    {
        var ring = await OffsetSquareAsync(offsetDistance: -1, offsetHow: "esriGeometryOffsetMitered");

        ShoelaceArea(ring).Should().BeApproximately(144, 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_PostPolygonBevelled_CutsEachCornerOnce()
    {
        var ring = await OffsetSquareAsync(offsetDistance: -1, offsetHow: "esriGeometryOffsetBevelled");

        ShoelaceArea(ring).Should().BeApproximately(142, 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_PostPolygonMiteredBeyondBevelRatio_BevelsCorners()
    {
        // A square corner mitres out to about 1.41 times the distance, past a bevelRatio of 1.
        var ring = await OffsetSquareAsync(offsetDistance: -1, offsetHow: "esriGeometryOffsetMitered", bevelRatio: 1);

        ShoelaceArea(ring).Should().BeInRange(142 - 1e-6, 143.5);
    }

    private async Task<JsonElement> OffsetSquareAsync(double offsetDistance, string offsetHow, double? bevelRatio = null)
    {
        var bevelRatioMember = bevelRatio is { } ratio
            ? $", \"bevelRatio\": {ratio.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : string.Empty;
        var body = $$"""
        {
            "geometries": {
                "geometryType": "esriGeometryPolygon",
                "geometries": [
                    {"rings": [[[0,0],[0,10],[10,10],[10,0],[0,0]]]}
                ]
            },
            "sr": "3857",
            "offsetDistance": {{offsetDistance.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
            "offsetHow": "{{offsetHow}}"{{bevelRatioMember}}
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/offset",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(1);
        var rings = result.Geometries![0].GetProperty("rings");
        rings.GetArrayLength().Should().Be(1);
        return rings[0];
    }

    private static double ShoelaceArea(JsonElement ring)
    {
        var twiceArea = 0d;
        for (var i = 1; i < ring.GetArrayLength(); i++)
        {
            var previous = ring[i - 1];
            var current = ring[i];
            twiceArea += (previous[0].GetDouble() * current[1].GetDouble()) - (current[0].GetDouble() * previous[1].GetDouble());
        }

        return Math.Abs(twiceArea) / 2;
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_GetMissingOffsetDistance_Returns400()
    {
        var geometries = Uri.EscapeDataString("""{"geometryType":"esriGeometryPolyline","geometries":[{"paths":[[[0,0],[5,0]]]}]}""");
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/Utilities/Geometry/GeometryServer/offset?geometries={geometries}&sr=4326");
        await response.AssertGeoServicesErrorAsync(400);
    }

    // --- autoComplete ---

    [IntegrationTest]
    [Operation(Operations.AutoComplete)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/autoComplete")]
    public async Task AutoComplete_PostPolylinesFormingClosedLoop_ReturnsPolygon()
    {
        // Two polylines that together trace the full boundary of a unit square.
        var body = """
        {
            "polygons": [],
            "polylines": [
                {"paths": [[[0,0],[1,0],[1,1]]]},
                {"paths": [[[1,1],[0,1],[0,0]]]}
            ],
            "sr": "4326"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/autoComplete",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(1);
        result.Geometries![0].TryGetProperty("rings", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.AutoComplete)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/autoComplete")]
    public async Task AutoComplete_ExistingParcelPlusClosingPolyline_ReturnsOnlyNewPolygon()
    {
        // Existing left square [0,0]-[1,1] plus a polyline tracing the three open sides of the
        // adjacent right square. Polygonization yields both faces; autoComplete must return ONLY
        // the new right square, not the pre-existing input polygon.
        var body = """
        {
            "polygons": [
                {"rings": [[[0,0],[1,0],[1,1],[0,1],[0,0]]]}
            ],
            "polylines": [
                {"paths": [[[1,0],[2,0],[2,1],[1,1]]]}
            ],
            "sr": "4326"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/autoComplete",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        result!.Geometries.Should().HaveCount(1);

        // The single returned face must be the NEW right square (max x = 2), not the input square.
        result.Geometries![0].TryGetProperty("rings", out var rings).Should().BeTrue();
        var maxX = double.MinValue;
        foreach (var ring in rings.EnumerateArray())
        {
            foreach (var point in ring.EnumerateArray())
            {
                maxX = Math.Max(maxX, point[0].GetDouble());
            }
        }

        maxX.Should().BeApproximately(2d, 1e-9);
    }

    [IntegrationTest]
    [Operation(Operations.AutoComplete)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/autoComplete")]
    public async Task AutoComplete_GetMissingPolylines_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/autoComplete?sr=4326");
        await response.AssertGeoServicesErrorAsync(400);
    }

    // --- reshape ---

    [IntegrationTest]
    [Operation(Operations.Reshape)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/reshape")]
    public async Task Reshape_PostPolygonWithReshaper_ReturnsModifiedPolygon()
    {
        // Reshaper bulges the right edge of the square outward to x=2.
        var body = """
        {
            "target": {
                "rings": [[[0,0],[1,0],[1,1],[0,1],[0,0]]]
            },
            "reshaper": {
                "paths": [[[1,0],[2,0.5],[1,1]]]
            },
            "sr": "4326"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/reshape",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceGeometryResponse);
        result.Should().NotBeNull();
        result!.Geometry.TryGetProperty("rings", out var rings).Should().BeTrue();
        // Square (area 1) plus the outward lobe triangle (area 0.5). The longest original
        // boundary is preserved, so the result is not the untouched square.
        PolygonArea(rings).Should().BeApproximately(1.5, 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Reshape)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/reshape")]
    public async Task Reshape_PostInwardReshaper_DropsLargerFace()
    {
        // The reshaper runs from the bottom-left corner to the bottom-right corner through
        // the interior, close to the three-side boundary. That longer boundary encloses
        // area 0.25; the short bottom edge plus the reshaper encloses 0.75. GSR keeps the
        // longer boundary, so the larger face is the part that is removed.
        var body = """
        {
            "target": {
                "rings": [[[0,0],[1,0],[1,1],[0,1],[0,0]]]
            },
            "reshaper": {
                "paths": [[[0,0],[0.125,0.8571428571428571],[0.875,0.8571428571428571],[1,0]]]
            },
            "sr": "4326"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/reshape",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceGeometryResponse);
        result.Should().NotBeNull();
        result!.Geometry.TryGetProperty("rings", out var rings).Should().BeTrue();
        PolygonArea(rings).Should().BeApproximately(0.25, 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Reshape)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/reshape")]
    public async Task Reshape_PostPolylineWithReshaper_KeepsOuterSections()
    {
        // Keep (0,0)-(3,0), splice the reshaper, then keep (7,0)-(10,0). Length is
        // 3+2+4+2+3 = 14. Returning only the reshaper (length 8) drops the line.
        var body = """
        {
            "target": {
                "paths": [[[0,0],[10,0]]]
            },
            "reshaper": {
                "paths": [[[3,0],[3,2],[7,2],[7,0]]]
            },
            "sr": "3857"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/reshape",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceGeometryResponse);
        result.Should().NotBeNull();
        result!.Geometry.TryGetProperty("paths", out var paths).Should().BeTrue();
        var path = paths[0];
        PathLength(path).Should().BeApproximately(14, 1e-6);
        path[0][0].GetDouble().Should().BeApproximately(0, 1e-6);
        path[0][1].GetDouble().Should().BeApproximately(0, 1e-6);
        var last = path[path.GetArrayLength() - 1];
        last[0].GetDouble().Should().BeApproximately(10, 1e-6);
        last[1].GetDouble().Should().BeApproximately(0, 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Reshape)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/reshape")]
    public async Task Reshape_GetMissingReshaper_Returns400()
    {
        var target = Uri.EscapeDataString("""{"rings":[[[0,0],[1,0],[1,1],[0,1],[0,0]]]}""");
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/Utilities/Geometry/GeometryServer/reshape?target={target}&sr=4326");
        await response.AssertGeoServicesErrorAsync(400);
    }

    // --- findTransformations ---

    [IntegrationTest]
    [Operation(Operations.FindTransformations)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/findTransformations")]
    public async Task FindTransformations_PostValidSpatialReferences_ReturnsTransformationsArray()
    {
        var body = """
        {
            "inSR": "4267",
            "outSR": "4326"
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/findTransformations",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(content, GeometryServiceJsonContext.Default.GeometryServiceFindTransformationsResponse);
        result.Should().NotBeNull();
        result!.Transformations.Should().NotBeNull();
    }

    [IntegrationTheory]
    [InlineData(4269, 4326, 108001, "NAD_1983_To_WGS_1984_1")]
    [InlineData(4267, 4269, 1241, "NAD_1927_To_NAD_1983_NADCON")]
    [Operation(Operations.FindTransformations)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/findTransformations")]
    public async Task FindTransformations_KnownDatumPair_ReturnsCatalogCandidate(
        int inSr,
        int outSr,
        int expectedWkid,
        string expectedName)
    {
        var body = $$"""
        {
            "inSR": {{inSr}},
            "outSR": {{outSr}},
            "numOfResults": 1
        }
        """;

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/findTransformations",
            requestContent);

        response.Be200Ok();
        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(
            content,
            GeometryServiceJsonContext.Default.GeometryServiceFindTransformationsResponse);

        result.Should().NotBeNull();
        result!.Transformations.Should().ContainSingle();
        result.Transformations![0].Wkid.Should().Be(expectedWkid);
        result.Transformations[0].LatestWkid.Should().Be(expectedWkid);
        result.Transformations[0].Name.Should().Be(expectedName);
    }

    [IntegrationTest]
    [Operation(Operations.FindTransformations)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/findTransformations")]
    public async Task FindTransformations_GetMissingOutSR_Returns400()
    {
        var response = await _fixture.Client.GetAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/findTransformations?inSR=4326");
        await response.AssertGeoServicesErrorAsync(400);
    }

    private static double PolygonArea(JsonElement rings)
    {
        double area = 0;
        var index = 0;
        foreach (var ring in rings.EnumerateArray())
        {
            var ringArea = Math.Abs(SignedArea(ring));
            area += index == 0 ? ringArea : -ringArea;
            index++;
        }

        return area;
    }

    private static double SignedArea(JsonElement ring)
    {
        double sum = 0;
        var count = ring.GetArrayLength();
        for (var i = 0; i < count; i++)
        {
            var start = ring[i];
            var end = ring[(i + 1) % count];
            sum += (start[0].GetDouble() * end[1].GetDouble()) - (end[0].GetDouble() * start[1].GetDouble());
        }

        return sum / 2;
    }

    private static double PathLength(JsonElement path)
    {
        double length = 0;
        for (var i = 1; i < path.GetArrayLength(); i++)
        {
            var start = path[i - 1];
            var end = path[i];
            var dx = end[0].GetDouble() - start[0].GetDouble();
            var dy = end[1].GetDouble() - start[1].GetDouble();
            length += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return length;
    }
}
