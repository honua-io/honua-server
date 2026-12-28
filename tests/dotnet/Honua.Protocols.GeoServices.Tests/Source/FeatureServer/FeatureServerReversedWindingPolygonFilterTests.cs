// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerReversedWindingPolygonFilterTests(WebAppFixture fixture)
    : IClassFixture<WebAppFixture>
{
    private static readonly double[][] OuterBox = ClockwiseBox((-123.0, 37.0), (-121.8, 38.0));
    private static readonly double[][] CenteredHole = CounterClockwiseBox((-122.6, 37.4), (-122.2, 37.6));
    private static readonly double[][] WestBox = ClockwiseBox((-122.9, 37.3), (-122.2, 37.75));
    private static readonly double[][] WestHole = CounterClockwiseBox((-122.6, 37.45), (-122.45, 37.6));
    private static readonly double[][] EastBox = ClockwiseBox((-122.0, 37.2), (-121.6, 37.6));
    private static readonly double[][] EastHole = CounterClockwiseBox((-121.85, 37.35), (-121.75, 37.45));

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task Query_PolygonWithCenteredHole_ReversedWindingSelectsSameRows()
    {
        var standardIds = await QueryObjectIdsAsync([OuterBox, CenteredHole]);
        var reversedIds = await QueryObjectIdsAsync([ReverseRing(OuterBox), ReverseRing(CenteredHole)]);

        standardIds.Should().Equal(2, 4, 5);
        reversedIds.Should().Equal(standardIds);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task Query_MultiPartPolygonWithHoles_ReversedWindingSelectsSameRows()
    {
        var standardIds = await QueryObjectIdsAsync([WestBox, EastBox, WestHole, EastHole]);
        var reversedIds = await QueryObjectIdsAsync(
            [ReverseRing(WestBox), ReverseRing(EastBox), ReverseRing(WestHole), ReverseRing(EastHole)]);

        standardIds.Should().Equal(2, 4);
        reversedIds.Should().Equal(standardIds);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task Query_SingleRingPolygonWithDistance_ReversedWindingSelectsSameRows()
    {
        var standardIds = await QueryObjectIdsAsync([OuterBox], "&distance=1000&units=esriSRUnit_Meter");
        var reversedIds = await QueryObjectIdsAsync([ReverseRing(OuterBox)], "&distance=1000&units=esriSRUnit_Meter");

        standardIds.Should().Equal(1, 2, 4, 5);
        reversedIds.Should().Equal(standardIds);
    }

    private async Task<long[]> QueryObjectIdsAsync(double[][][] rings, string extraQuery = "")
    {
        var geometry = Uri.EscapeDataString(JsonSerializer.Serialize(new
        {
            rings,
            spatialReference = new { wkid = 4326 }
        }));
        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query"
            + $"?f=json&returnIdsOnly=true&geometryType=esriGeometryPolygon&spatialRel=esriSpatialRelIntersects&geometry={geometry}{extraQuery}";

        var response = await fixture.Client.GetAsync(url);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var doc = JsonDocument.Parse(content);
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse($"unexpected GeoServices error: {content}");
        return doc.RootElement.GetProperty("objectIds")
            .EnumerateArray()
            .Select(static id => id.GetInt64())
            .OrderBy(static id => id)
            .ToArray();
    }

    private static double[][] ClockwiseBox((double X, double Y) min, (double X, double Y) max)
        => [[min.X, min.Y], [min.X, max.Y], [max.X, max.Y], [max.X, min.Y], [min.X, min.Y]];

    private static double[][] CounterClockwiseBox((double X, double Y) min, (double X, double Y) max)
        => [[min.X, min.Y], [max.X, min.Y], [max.X, max.Y], [min.X, max.Y], [min.X, min.Y]];

    private static double[][] ReverseRing(double[][] ring)
        => ring.Reverse().ToArray();
}
