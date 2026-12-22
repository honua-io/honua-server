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
public sealed class GeometryServiceLocalMetricTests(GeometryServiceComponentFixture fixture)
{
    private const string GeometryServer = "/rest/services/Utilities/Geometry/GeometryServer";

    [IntegrationTest]
    [Operation(Operations.Generalize)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/generalize")]
    public async Task Generalize_GeographicAt60NWithMetersUnit_UsesLocalGroundDistance()
    {
        // At 60N, 0.00134 degrees of longitude is ~74.8 m on the ground (< 100 m),
        // whereas isotropic equatorial scaling miscomputes it as ~149 m (> 100 m).
        const string body = """
        {
            "geometries": {"geometryType":"esriGeometryPolyline","geometries":[
                {"paths":[[[0,60],[0.00134,60.0005],[0,60.001]]]}
            ]},
            "sr": 4326,
            "maxDeviation": 100,
            "deviationUnit": "esriMeters"
        }
        """;

        var result = await PostGeometryAsync("generalize", body);
        result.Geometries![0].GetProperty("paths")[0].GetArrayLength().Should().Be(2,
            "74.8 m east-west deviation at 60N is below the 100 m tolerance");
    }

    [IntegrationTest]
    [Operation(Operations.Generalize)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/generalize")]
    public async Task Generalize_WebMercatorAt60NWithMetersUnit_UsesLocalGroundDistance()
    {
        // At 60N (y ~ 8,399,737.89), 150 Mercator units is ~75 m on the ground (< 100 m).
        const string body = """
        {
            "geometries": {"geometryType":"esriGeometryPolyline","geometries":[
                {"paths":[[[0,8399737.89],[150,8399837.89],[0,8399937.89]]]}
            ]},
            "sr": 3857,
            "maxDeviation": 100,
            "deviationUnit": "esriMeters"
        }
        """;

        var result = await PostGeometryAsync("generalize", body);
        result.Geometries![0].GetProperty("paths")[0].GetArrayLength().Should().Be(2,
            "150 Mercator units at 60N is ~75 m on the ground, below the 100 m tolerance");
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_GeographicAt60NWithMetersUnit_MatchesGroundDistance()
    {
        const string body = """
        {
            "geometries": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [{"paths": [[[0,60],[0,60.01]]]}]
            },
            "sr": "4326",
            "offsetDistance": 100,
            "offsetUnit": "esriMeters",
            "offsetHow": "esriGeometryOffsetRounded"
        }
        """;

        var result = await PostGeometryAsync("offset", body);
        var x = result.Geometries![0].GetProperty("paths")[0][0][0].GetDouble();
        // At 60N, 100 m east is ~0.0017921 deg on WGS84 (isotropic equatorial scaling yields ~0.0008993 deg).
        Math.Abs(x).Should().BeApproximately(0.0017921, 0.00002);
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_WebMercatorAt60NWithMetersUnit_MatchesGroundDistance()
    {
        const string body = """
        {
            "geometries": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [{"paths": [[[0,8399737.89],[0,8400737.89]]]}]
            },
            "sr": "3857",
            "offsetDistance": 100,
            "offsetUnit": "esriMeters",
            "offsetHow": "esriGeometryOffsetRounded"
        }
        """;

        var result = await PostGeometryAsync("offset", body);
        var x = result.Geometries![0].GetProperty("paths")[0][0][0].GetDouble();
        // At 60N, sec(60N) = 2, so 100 ground meters is ~200 Mercator units.
        Math.Abs(x).Should().BeApproximately(200.0, 2.0);
    }

    [IntegrationTest]
    [Operation(Operations.Generalize)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/generalize")]
    public async Task Generalize_WebMercatorMultipartSpanningLatitudes_UsesPerPartScale()
    {
        // Equatorial part has a 110 m deviation (> 100 m); a distant part at 60N must not pull
        // the shared envelope scale down and drop the equatorial vertex.
        const string body = """
        {
            "geometries": {"geometryType":"esriGeometryPolyline","geometries":[
                {"paths":[
                    [[0,0],[110,100],[0,200]],
                    [[0,8399737.89],[0,8399937.89]]
                ]}
            ]},
            "sr": 3857,
            "maxDeviation": 100,
            "deviationUnit": "esriMeters"
        }
        """;

        var result = await PostGeometryAsync("generalize", body);
        result.Geometries![0].GetProperty("paths")[0].GetArrayLength().Should().Be(3,
            "equatorial 110 m deviation exceeds 100 m when each part uses its own local metric space");
    }

    [IntegrationTest]
    [Operation(Operations.Offset)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/offset")]
    public async Task Offset_WebMercatorMultipartSpanningLatitudes_UsesPerPartScale()
    {
        const string body = """
        {
            "geometries": {
                "geometryType": "esriGeometryPolyline",
                "geometries": [{"paths": [
                    [[0,0],[0,1000]],
                    [[0,8399737.89],[0,8400737.89]]
                ]}]
            },
            "sr": "3857",
            "offsetDistance": 100,
            "offsetUnit": "esriMeters",
            "offsetHow": "esriGeometryOffsetRounded"
        }
        """;

        var result = await PostGeometryAsync("offset", body);
        var paths = result.Geometries![0].GetProperty("paths");
        paths.GetArrayLength().Should().Be(2);
        Math.Abs(paths[0][0][0].GetDouble()).Should().BeApproximately(100.0, 2.0);
        Math.Abs(paths[1][0][0].GetDouble()).Should().BeApproximately(200.0, 2.0);
    }

    // Each path has one vertex that deviates just over 100 m, at the end where the ground scale of that
    // axis is largest: 117 m east at the equator, or 100.4 m north at 70 degrees.
    [IntegrationTheory]
    [InlineData(4326, "[0,0],[0.00105,0.0005],[0,0.001],[0,70]", 3)]
    [InlineData(4326, "[0,0],[0.00105,-0.0005],[0,-0.001],[0,-70]", 3)]
    [InlineData(4326, "[0,0],[0,70],[0.01,70.0009],[0.02,70]", 4)]
    [InlineData(3857, "[0,0],[117,100],[0,200],[0,11068715.66]", 3)]
    [Operation(Operations.Generalize)]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/generalize")]
    public async Task Generalize_SinglePartSpanningLatitudes_KeepsVertexBeyondMaxDeviation(
        int sr, string path, int expectedVertices)
    {
        var body = $$"""
        {
            "geometries": {"geometryType":"esriGeometryPolyline","geometries":[{"paths":[[{{path}}]]}]},
            "sr": {{sr}},
            "maxDeviation": 100,
            "deviationUnit": "esriMeters"
        }
        """;

        var result = await PostGeometryAsync("generalize", body);
        result.Geometries![0].GetProperty("paths")[0].GetArrayLength().Should().BeGreaterThanOrEqualTo(expectedVertices,
            "removing the vertex would move the line by more than maxDeviation");
    }

    private async Task<GeometryServiceResponse> PostGeometryAsync(string operation, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync($"{GeometryServer}/{operation}", content);
        response.Be200Ok();
        var result = JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(), GeometryServiceJsonContext.Default.GeometryServiceResponse);
        result.Should().NotBeNull();
        return result!;
    }
}
