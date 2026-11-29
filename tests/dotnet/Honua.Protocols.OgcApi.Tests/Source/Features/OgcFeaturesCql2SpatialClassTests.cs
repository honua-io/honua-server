// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed class OgcFeaturesCql2SpatialClassTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

// Class evidence for the CQL2 spatial conformance classes the server declares. Every function of
// spatial-functions and every literal type of basic-spatial-functions-plus runs in both encodings
// against tests/seed/server.yaml layer 0:
//   1 (-122.5, 37.5)   2 (-122.7, 37.7)   3 (no geometry)   4 (-121.9, 37.3)   5 (-122.3, 37.8)
// A point layer has no interior-crossing or same-dimension overlap with a single point, so
// S_CROSSES and S_OVERLAPS have no match by DE-9IM definition.
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
[Collection("Database")]
public sealed class OgcFeaturesCql2SpatialClassTests : IClassFixture<OgcFeaturesCql2SpatialClassTestsFixture>
{
    private const int SeededLayerId = 0;
    private const string BoxAroundFeatureOneText = "POLYGON((-122.6 37.4, -122.4 37.4, -122.4 37.6, -122.6 37.6, -122.6 37.4))";
    private const string BoxAroundFeatureOneJson = """{"type":"Polygon","coordinates":[[[-122.6,37.4],[-122.4,37.4],[-122.4,37.6],[-122.6,37.6],[-122.6,37.4]]]}""";
    private const string NorthBandText = "POLYGON((-122.8 37.6, -122.2 37.6, -122.2 37.9, -122.8 37.9, -122.8 37.6))";
    private const string NorthBandJson = """{"type":"Polygon","coordinates":[[[-122.8,37.6],[-122.2,37.6],[-122.2,37.9],[-122.8,37.9],[-122.8,37.6]]]}""";

    private readonly WebAppFixture _fixture;

    public OgcFeaturesCql2SpatialClassTests(OgcFeaturesCql2SpatialClassTestsFixture fixture)
    {
        _fixture = fixture.App;
    }

    private sealed record SpatialClassCase
    {
        public required string Requirement { get; init; }

        public required string TextFilter { get; init; }

        public required string JsonFilter { get; init; }

        public required long[] ExpectedIds { get; init; }

    }

    public static TheoryData<string> SpatialClassRequirements
    {
        get
        {
            var requirements = new TheoryData<string>();
            foreach (var spatialCase in SpatialClassCases)
            {
                requirements.Add(spatialCase.Requirement);
            }

            return requirements;
        }
    }

    private static readonly SpatialClassCase[] SpatialClassCases =
    [
        new()
        {
            Requirement = "basic-spatial-functions: point literal",
            TextFilter = "S_INTERSECTS(geometry, POINT(-122.5 37.5))",
            JsonFilter = """{"op":"s_intersects","args":[{"property":"geometry"},{"type":"Point","coordinates":[-122.5,37.5]}]}""",
            ExpectedIds = [1],
        },
        new()
        {
            Requirement = "basic-spatial-functions: bbox literal",
            TextFilter = "S_INTERSECTS(geometry, BBOX(-122.6, 37.4, -122.2, 37.9))",
            JsonFilter = """{"op":"s_intersects","args":[{"property":"geometry"},{"bbox":[-122.6,37.4,-122.2,37.9]}]}""",
            ExpectedIds = [1, 5],
        },
        new()
        {
            Requirement = "basic-spatial-functions-plus: multipoint literal",
            TextFilter = "S_INTERSECTS(geometry, MULTIPOINT((-122.5 37.5), (-121.9 37.3)))",
            JsonFilter = """{"op":"s_intersects","args":[{"property":"geometry"},{"type":"MultiPoint","coordinates":[[-122.5,37.5],[-121.9,37.3]]}]}""",
            ExpectedIds = [1, 4],
        },
        new()
        {
            Requirement = "basic-spatial-functions-plus: linestring literal",
            TextFilter = "S_INTERSECTS(geometry, LINESTRING(-122.7 37.7, -122.3 37.8))",
            JsonFilter = """{"op":"s_intersects","args":[{"property":"geometry"},{"type":"LineString","coordinates":[[-122.7,37.7],[-122.3,37.8]]}]}""",
            ExpectedIds = [2, 5],
        },
        new()
        {
            Requirement = "basic-spatial-functions-plus: multilinestring literal",
            TextFilter = "S_INTERSECTS(geometry, MULTILINESTRING((-122.7 37.7, -122.6 37.7), (-121.9 37.3, -121.8 37.3)))",
            JsonFilter = """{"op":"s_intersects","args":[{"property":"geometry"},{"type":"MultiLineString","coordinates":[[[-122.7,37.7],[-122.6,37.7]],[[-121.9,37.3],[-121.8,37.3]]]}]}""",
            ExpectedIds = [2, 4],
        },
        new()
        {
            Requirement = "basic-spatial-functions-plus: polygon literal",
            TextFilter = $"S_INTERSECTS(geometry, {BoxAroundFeatureOneText})",
            JsonFilter = $$"""{"op":"s_intersects","args":[{"property":"geometry"},{{BoxAroundFeatureOneJson}}]}""",
            ExpectedIds = [1],
        },
        new()
        {
            Requirement = "basic-spatial-functions-plus: multipolygon literal",
            TextFilter = "S_INTERSECTS(geometry, MULTIPOLYGON(((-122.6 37.4, -122.4 37.4, -122.4 37.6, -122.6 37.6, -122.6 37.4)), ((-122.0 37.2, -121.8 37.2, -121.8 37.4, -122.0 37.4, -122.0 37.2))))",
            JsonFilter = """{"op":"s_intersects","args":[{"property":"geometry"},{"type":"MultiPolygon","coordinates":[[[[-122.6,37.4],[-122.4,37.4],[-122.4,37.6],[-122.6,37.6],[-122.6,37.4]]],[[[-122.0,37.2],[-121.8,37.2],[-121.8,37.4],[-122.0,37.4],[-122.0,37.2]]]]}]}""",
            ExpectedIds = [1, 4],
        },
        new()
        {
            Requirement = "basic-spatial-functions-plus: geometry collection literal",
            TextFilter = "S_INTERSECTS(geometry, GEOMETRYCOLLECTION(POINT(-122.3 37.8), POLYGON((-122.8 37.6, -122.6 37.6, -122.6 37.8, -122.8 37.8, -122.8 37.6))))",
            JsonFilter = """{"op":"s_intersects","args":[{"property":"geometry"},{"type":"GeometryCollection","geometries":[{"type":"Point","coordinates":[-122.3,37.8]},{"type":"Polygon","coordinates":[[[-122.8,37.6],[-122.6,37.6],[-122.6,37.8],[-122.8,37.8],[-122.8,37.6]]]}]}]}""",
            ExpectedIds = [2, 5],
        },
        new()
        {
            Requirement = "spatial-functions: S_EQUALS",
            TextFilter = "S_EQUALS(geometry, POINT(-122.3 37.8))",
            JsonFilter = """{"op":"s_equals","args":[{"property":"geometry"},{"type":"Point","coordinates":[-122.3,37.8]}]}""",
            ExpectedIds = [5],
        },
        new()
        {
            Requirement = "spatial-functions: S_DISJOINT",
            TextFilter = $"S_DISJOINT(geometry, {BoxAroundFeatureOneText})",
            JsonFilter = $$"""{"op":"s_disjoint","args":[{"property":"geometry"},{{BoxAroundFeatureOneJson}}]}""",
            ExpectedIds = [2, 4, 5],
        },
        new()
        {
            Requirement = "spatial-functions: S_WITHIN",
            TextFilter = $"S_WITHIN(geometry, {NorthBandText})",
            JsonFilter = $$"""{"op":"s_within","args":[{"property":"geometry"},{{NorthBandJson}}]}""",
            ExpectedIds = [2, 5],
        },
        new()
        {
            Requirement = "spatial-functions: S_CONTAINS",
            TextFilter = "S_CONTAINS(geometry, POINT(-122.5 37.5))",
            JsonFilter = """{"op":"s_contains","args":[{"property":"geometry"},{"type":"Point","coordinates":[-122.5,37.5]}]}""",
            ExpectedIds = [1],
        },
        new()
        {
            Requirement = "spatial-functions: S_TOUCHES",
            TextFilter = "S_TOUCHES(geometry, POLYGON((-122.5 37.5, -122.4 37.5, -122.4 37.6, -122.5 37.6, -122.5 37.5)))",
            JsonFilter = """{"op":"s_touches","args":[{"property":"geometry"},{"type":"Polygon","coordinates":[[[-122.5,37.5],[-122.4,37.5],[-122.4,37.6],[-122.5,37.6],[-122.5,37.5]]]}]}""",
            ExpectedIds = [1],
        },
        new()
        {
            Requirement = "spatial-functions: S_CROSSES",
            TextFilter = "S_CROSSES(geometry, LINESTRING(-122.8 37.5, -121.8 37.5))",
            JsonFilter = """{"op":"s_crosses","args":[{"property":"geometry"},{"type":"LineString","coordinates":[[-122.8,37.5],[-121.8,37.5]]}]}""",
            ExpectedIds = [],
        },
        new()
        {
            Requirement = "spatial-functions: S_OVERLAPS",
            TextFilter = "S_OVERLAPS(geometry, MULTIPOINT((-122.5 37.5), (-120.0 30.0)))",
            JsonFilter = """{"op":"s_overlaps","args":[{"property":"geometry"},{"type":"MultiPoint","coordinates":[[-122.5,37.5],[-120.0,30.0]]}]}""",
            ExpectedIds = [],
        },
        // Feature 2 is about 28.4 km from feature 1 on the ellipsoid; 5 and 4 are farther.
        new()
        {
            Requirement = "vendor S_DWITHIN: 30 km in meters",
            TextFilter = "S_DWITHIN(geometry, POINT(-122.5 37.5), 30000)",
            JsonFilter = """{"op":"s_dwithin","args":[{"property":"geometry"},{"type":"Point","coordinates":[-122.5,37.5]},30000]}""",
            ExpectedIds = [1, 2],
        },
        new()
        {
            Requirement = "vendor S_DWITHIN: 27 km in meters",
            TextFilter = "S_DWITHIN(geometry, POINT(-122.5 37.5), 27000)",
            JsonFilter = """{"op":"s_dwithin","args":[{"property":"geometry"},{"type":"Point","coordinates":[-122.5,37.5]},27000]}""",
            ExpectedIds = [1],
        },
    ];

    [IntegrationTheory]
    [MemberData(nameof(SpatialClassRequirements))]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_SpatialClassFilter_MatchesKnownFeaturesInBothEncodings(string requirement)
    {
        var spatialCase = SpatialClassCases.Single(candidate => candidate.Requirement == requirement);
        var textIds = await FilteredIdsAsync("cql2-text", spatialCase.TextFilter);
        var jsonIds = await FilteredIdsAsync("cql2-json", spatialCase.JsonFilter);

        textIds.Should().Equal(spatialCase.ExpectedIds, spatialCase.Requirement);
        jsonIds.Should().Equal(spatialCase.ExpectedIds, spatialCase.Requirement);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/conformance")]
    public async Task GetConformance_DeclaresMeterDistanceVendorClass()
    {
        using var response = await _fixture.Client.GetAsync("/ogc/features/conformance");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        json.RootElement.GetProperty("conformsTo").EnumerateArray()
            .Select(value => value.GetString())
            .Should().Contain("http://honua.dev/spec/ogcapi-features/1.0/conf/cql2-s-dwithin");
    }

    private async Task<long[]> FilteredIdsAsync(string filterLanguage, string filter)
    {
        using var response = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{SeededLayerId}/items?filter-lang={filterLanguage}&filter={Uri.EscapeDataString(filter)}&limit=100");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var collection = JsonDocument.Parse(body);
        return collection.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("id").GetInt64())
            .Order()
            .ToArray();
    }
}
