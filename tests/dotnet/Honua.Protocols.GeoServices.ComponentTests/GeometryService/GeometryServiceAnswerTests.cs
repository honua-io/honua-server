// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

[Protocol(TestProtocols.GeometryService)]
[Collection("Database.GeoServicesRaster")]
public sealed class GeometryServiceAnswerTests(GeometryServiceComponentFixture fixture)
{
    private const string Server = "/rest/services/Utilities/Geometry/GeometryServer";
    private const string UnitSquare = """{"rings":[[[0,0],[1,0],[1,1],[0,1],[0,0]]]}""";
    private const string TenSquare = """{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}""";
    private const double SemiMajorAxis = 6378137;

    private sealed record Answer(Action<JsonElement> Verify, params (string Name, string Value)[] Parameters);

    private static readonly Dictionary<string, Answer> OverlayAnswers = new()
    {
        ["intersect"] = new(
            static root => ShouldCover(Single(root), 1, (1, 1, 2, 2)),
            ("geometries", Polygons("""{"rings":[[[0,0],[2,0],[2,2],[0,2],[0,0]]]}""")),
            ("geometry", """{"rings":[[[1,1],[3,1],[3,3],[1,3],[1,1]]]}"""), ("sr", "4326")),
        ["difference"] = new(
            static root => ShouldCover(Single(root), 8, (0, 0, 3, 3)),
            ("geometries", Polygons("""{"rings":[[[0,0],[3,0],[3,3],[0,3],[0,0]]]}""")),
            ("geometry", UnitSquare), ("sr", "4326")),
        ["union"] = new(
            static root => ShouldCover(root.GetProperty("geometry"), 2, (0, 0, 2, 1)),
            ("geometries", Polygons(UnitSquare, """{"rings":[[[0.5,0],[2,0],[2,1],[0.5,1],[0.5,0]]]}""")), ("sr", "4326")),
        ["clip"] = new(
            static root => ShouldCover(Single(root), 4, (1, 1, 3, 3)),
            ("geometries", Polygons("""{"rings":[[[0,0],[4,0],[4,4],[0,4],[0,0]]]}""")),
            ("envelope", """{"xmin":1,"ymin":1,"xmax":3,"ymax":3,"spatialReference":{"wkid":4326}}"""), ("sr", "4326")),
        ["cut"] = new(
            static root => root.GetProperty("geometries").EnumerateArray().Select(Area).Should()
                .HaveCount(2).And.OnlyContain(static area => Math.Abs(area - 0.5) < 1e-9),
            ("target", Polygons(UnitSquare)), ("cutter", """{"paths":[[[0.5,-1],[0.5,2]]]}"""), ("sr", "4326")),
        ["autoComplete"] = new(
            static root => ShouldCover(Single(root), 1, (1, 0, 2, 1)),
            ("polygons", $"[{UnitSquare}]"), ("polylines", """[{"paths":[[[1,0],[2,0],[2,1],[1,1]]]}]"""), ("sr", "4326")),
        ["reshape"] = new(
            static root => ShouldCover(root.GetProperty("geometry"), 1.5, (0, 0, 2, 1)),
            ("target", UnitSquare), ("reshaper", """{"paths":[[[1,0],[2,0.5],[1,1]]]}"""), ("sr", "4326")),
        ["relation"] = new(
            static root =>
            {
                var pair = root.GetProperty("relations").EnumerateArray().Should().ContainSingle().Subject;
                pair.GetProperty("geometry1Index").GetInt32().Should().Be(0);
                pair.GetProperty("geometry2Index").GetInt32().Should().Be(1);
            },
            ("geometries1", Polygons(UnitSquare)),
            ("geometries2", Polygons("""{"rings":[[[8,8],[9,8],[9,9],[8,9],[8,8]]]}""", """{"rings":[[[0.5,0.5],[3,0.5],[3,3],[0.5,3],[0.5,0.5]]]}""")),
            ("relation", "esriGeometryRelationIntersection"), ("sr", "4326")),
    };

    private static readonly Dictionary<string, Answer> ShapeAnswers = new()
    {
        // The ring crosses itself at (1,1), so its valid form is two triangles of area 1.
        ["simplify"] = new(
            static root =>
            {
                ShouldCover(Single(root), 2, (0, 0, 2, 2));
                Vertices(Single(root)).Should().Contain((1, 1));
            },
            ("geometries", Polygons("""{"rings":[[[0,0],[2,2],[2,0],[0,2],[0,0]]]}""")), ("sr", "4326")),
        ["convexHull"] = new(
            static root =>
            {
                ShouldCover(root.GetProperty("geometry"), 16, (0, 0, 4, 4));
                Vertices(root.GetProperty("geometry")).Should().HaveCount(5).And.NotContain((2, 2));
            },
            ("geometries", Wrap("esriGeometryPoint", """{"x":0,"y":0}""", """{"x":4,"y":0}""", """{"x":4,"y":4}""", """{"x":0,"y":4}""", """{"x":2,"y":2}""")),
            ("sr", "4326")),
        ["densify"] = new(
            static root => Vertices(Single(root)).Should().Equal((0, 0), (2, 0), (4, 0), (6, 0), (8, 0), (10, 0)),
            ("geometries", Wrap("esriGeometryPolyline", """{"paths":[[[0,0],[10,0]]]}""")), ("maxSegmentLength", "2"), ("sr", "3857")),
        ["generalize"] = new(
            static root => Vertices(Single(root)).Should().Equal((0, 0), (10, 0)),
            ("geometries", Wrap("esriGeometryPolyline", """{"paths":[[[0,0],[5,0.01],[10,0]]]}""")), ("maxDeviation", "1"), ("sr", "3857")),
        ["offset"] = new(
            static root => ShouldCover(Single(root), 64, (1, 1, 9, 9)),
            ("geometries", Polygons(TenSquare)), ("offsetDistance", "1"), ("offsetHow", "esriGeometryOffsetMitered"), ("sr", "3857")),
        // The default extension keeps the old end point and adds the new one.
        ["trimExtend"] = new(
            static root => Vertices(Single(root)).Should().Equal((0, 0), (2, 0), (5, 0)),
            ("polylines", Wrap("esriGeometryPolyline", """{"paths":[[[0,0],[2,0]]]}""")),
            ("trimExtendTo", """{"paths":[[[5,-2],[5,2]]]}"""), ("extendHow", "0"), ("sr", "4326")),
        ["labelPoints"] = new(
            static root =>
            {
                var point = root.GetProperty("labelPoints").EnumerateArray().Should().ContainSingle().Subject;
                point.GetProperty("x").GetDouble().Should().BeInRange(0.001, 9.999);
                point.GetProperty("y").GetDouble().Should().BeInRange(0.001, 9.999);
            },
            ("polygons", $"[{TenSquare}]"), ("sr", "4326")),
    };

    private static readonly Dictionary<string, Answer> GeodesyAnswers = new()
    {
        ["buffer"] = new(
            static root =>
            {
                var (minX, minY, maxX, maxY) = Extent(Single(root));
                var (halfWidth, halfHeight) = DegreesForMetres(1000, 37.7749);
                minX.Should().BeApproximately(-122.4194 - halfWidth, halfWidth / 100);
                maxX.Should().BeApproximately(-122.4194 + halfWidth, halfWidth / 100);
                minY.Should().BeApproximately(37.7749 - halfHeight, halfHeight / 100);
                maxY.Should().BeApproximately(37.7749 + halfHeight, halfHeight / 100);
            },
            ("geometries", "-122.4194,37.7749"), ("inSR", "4326"), ("outSR", "4326"),
            ("distances", "1000"), ("unit", "esriMeters"), ("geodesic", "true")),
        ["project"] = new(
            static root =>
            {
                var radians = 37.7749 * Math.PI / 180;
                Single(root).GetProperty("x").GetDouble().Should().BeApproximately(SemiMajorAxis * -122.4194 * Math.PI / 180, 0.01);
                Single(root).GetProperty("y").GetDouble().Should()
                    .BeApproximately(SemiMajorAxis * Math.Log(Math.Tan((Math.PI / 4) + (radians / 2))), 0.01);
            },
            ("geometries", "-122.4194,37.7749"), ("inSR", "4326"), ("outSR", "3857")),
        // One degree along the equator is the semi-major axis times one degree in radians.
        ["lengths"] = new(
            static root => root.GetProperty("lengths").EnumerateArray().Should().ContainSingle()
                .Which.GetDouble().Should().BeApproximately(SemiMajorAxis * Math.PI / 180, 1),
            ("polylines", """[{"paths":[[[0,0],[1,0]]]}]"""), ("sr", "4326"),
            ("lengthUnit", "esriMeters"), ("calculationType", "geodesic")),
        // The ellipsoidal area of the one-degree cell at the equator is 12,309 km2 and its outline is 443.8 km.
        ["areasAndLengths"] = new(
            static root =>
            {
                root.GetProperty("areas").EnumerateArray().Should().ContainSingle()
                    .Which.GetDouble().Should().BeApproximately(12_309, 10);
                root.GetProperty("lengths").EnumerateArray().Should().ContainSingle()
                    .Which.GetDouble().Should().BeApproximately(443.8, 0.5);
            },
            ("polygons", """[{"rings":[[[0,0],[0,1],[1,1],[1,0],[0,0]]]}]"""), ("sr", "4326"), ("lengthUnit", "9036"),
            ("areaUnit", """{"areaUnit":"esriSquareKilometers"}"""), ("calculationType", "preserveShape")),
        ["findTransformations"] = new(
            static root =>
            {
                var transformation = root.GetProperty("transformations").EnumerateArray().Should().ContainSingle().Subject;
                transformation.GetProperty("wkid").GetInt32().Should().Be(108001);
                transformation.GetProperty("name").GetString().Should().Be("NAD_1983_To_WGS_1984_1");
            },
            ("inSR", "4269"), ("outSR", "4326"), ("numOfResults", "1")),
    };

    public static TheoryData<string> OverlayOperations => new(OverlayAnswers.Keys);

    public static TheoryData<string> ShapeOperations => new(ShapeAnswers.Keys);

    public static TheoryData<string> GeodesyOperations => new(GeodesyAnswers.Keys);

    [IntegrationTheory]
    [MemberData(nameof(OverlayOperations))]
    [Operation(Operations.Intersect)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/intersect")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/difference")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/union")]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/union")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/clip")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/cut")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/autoComplete")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/reshape")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/relation")]
    public Task Overlay_GetAndPost_ReturnsTheCalculatedShape(string operation)
        => AssertGetAndPostAsync(operation, OverlayAnswers[operation]);

    [IntegrationTheory]
    [MemberData(nameof(ShapeOperations))]
    [Operation(Operations.Simplify)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/simplify")]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/simplify")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/convexHull")]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/convexHull")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/densify")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/generalize")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/offset")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/trimExtend")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/labelPoints")]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer/labelPoints")]
    public Task ShapeEdit_GetAndPost_ReturnsTheCalculatedVertices(string operation)
        => AssertGetAndPostAsync(operation, ShapeAnswers[operation]);

    [IntegrationTheory]
    [MemberData(nameof(GeodesyOperations))]
    [Operation(Operations.Buffer)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/buffer")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/project")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/lengths")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/areasAndLengths")]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/findTransformations")]
    public Task GeodeticOperation_GetAndPost_MatchesTheEllipsoid(string operation)
        => AssertGetAndPostAsync(operation, GeodesyAnswers[operation]);

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer")]
    [Endpoint("POST /rest/services/Utilities/Geometry/GeometryServer")]
    public Task ServiceDescription_GetAndPost_StatesTheItemLimits()
        => AssertGetAndPostAsync(string.Empty, new Answer(static root =>
        {
            root.GetProperty("maxBufferCount").GetInt32().Should().Be(1000);
            root.GetProperty("maxSimplifyCount").GetInt32().Should().Be(1000);
        }));

    private async Task AssertGetAndPostAsync(string operation, Answer answer)
    {
        var path = $"{Server}/{operation}".TrimEnd('/');
        var parameters = answer.Parameters.Append((Name: "f", Value: "json"))
            .Select(static parameter => KeyValuePair.Create(parameter.Name, (string?)parameter.Value)).ToArray();

        using var read = await fixture.Client.GetAsync(QueryHelpers.AddQueryString(path, parameters));
        answer.Verify(await read.ReadGeoServicesSuccessAsync());

        using var form = new FormUrlEncodedContent(parameters!);
        using var posted = await fixture.Client.PostAsync(path, form);
        answer.Verify(await posted.ReadGeoServicesSuccessAsync());
    }

    private static string Polygons(params string[] geometries) => Wrap("esriGeometryPolygon", geometries);

    private static string Wrap(string geometryType, params string[] geometries)
        => $$"""{"geometryType":"{{geometryType}}","geometries":[{{string.Join(',', geometries)}}]}""";

    private static JsonElement Single(JsonElement root)
        => root.GetProperty("geometries").EnumerateArray().Should().ContainSingle().Subject;

    private static void ShouldCover(JsonElement polygon, double area, (double, double, double, double) extent)
    {
        Area(polygon).Should().BeApproximately(area, 1e-6);
        Extent(polygon).Should().Be(extent);
    }

    private static double Area(JsonElement polygon)
        => polygon.GetProperty("rings").EnumerateArray().Sum(static ring => Math.Abs(ring.EnumerateArray()
            .Zip(ring.EnumerateArray().Skip(1), static (from, to) =>
                (from[0].GetDouble() * to[1].GetDouble()) - (to[0].GetDouble() * from[1].GetDouble()))
            .Sum()) / 2);

    private static (double MinX, double MinY, double MaxX, double MaxY) Extent(JsonElement geometry)
    {
        var vertices = Vertices(geometry);
        return (vertices.Min(static v => v.X), vertices.Min(static v => v.Y), vertices.Max(static v => v.X), vertices.Max(static v => v.Y));
    }

    private static (double X, double Y)[] Vertices(JsonElement geometry)
        => (geometry.TryGetProperty("rings", out var parts) ? parts : geometry.GetProperty("paths")).EnumerateArray()
            .SelectMany(static part => part.EnumerateArray())
            .Select(static vertex => (Math.Round(vertex[0].GetDouble(), 9), Math.Round(vertex[1].GetDouble(), 9))).ToArray();

    // Degrees of longitude and latitude spanned by a distance on the WGS 84 ellipsoid at a latitude.
    private static (double Longitude, double Latitude) DegreesForMetres(double metres, double latitude)
    {
        const double eccentricitySquared = 0.00669437999014;
        var radians = latitude * Math.PI / 180;
        var curvature = 1 - (eccentricitySquared * Math.Pow(Math.Sin(radians), 2));
        var primeVertical = SemiMajorAxis / Math.Sqrt(curvature);
        var meridional = primeVertical * (1 - eccentricitySquared) / curvature;
        return (metres / (primeVertical * Math.Cos(radians)) * 180 / Math.PI, metres / meridional * 180 / Math.PI);
    }
}
