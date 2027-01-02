// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

// GSR JSON feature sets must parse into features with their geometry and attributes rather than
// being mis-read as GeoJSON.
public sealed class GeoServicesJsonFormatReaderTests
{
    private static async Task<List<NetTopologySuite.Features.IFeature>> ReadAsync(string json)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in GeoServicesJsonFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PointFeatureSet_ReturnsPointsWithAttributes()
    {
        const string json = """
            {"geometryType":"esriGeometryPoint","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"zone_code":"030","zone_name":"Residential"},"geometry":{"x":-156.30,"y":20.80}},
            {"attributes":{"zone_code":"500","zone_name":"Commercial"},"geometry":{"x":-156.40,"y":20.90}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().HaveCount(2);
        var first = features[0];
        first.Geometry.Should().BeOfType<Point>();
        first.Geometry!.Coordinate.X.Should().Be(-156.30);
        first.Geometry!.Coordinate.Y.Should().Be(20.80);
        first.Geometry!.SRID.Should().Be(4326);
        first.Attributes["zone_code"].Should().Be("030");
        first.Attributes["zone_name"].Should().Be("Residential");

        features[1].Attributes["zone_code"].Should().Be("500");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    // GSR commonly emits a legacy GSR-only wkid with no latestWkid; these must map to the
    // EPSG code (3857) rather than pass through verbatim and fail import SRID validation.
    [InlineData("{\"spatialReference\":{\"wkid\":102100},\"features\":[]}", 3857)]
    [InlineData("{\"spatialReference\":{\"wkid\":102113},\"features\":[]}", 3857)]
    [InlineData("{\"spatialReference\":{\"wkid\":900913},\"features\":[]}", 3857)]
    // A registered EPSG code passes through unchanged.
    [InlineData("{\"spatialReference\":{\"wkid\":26910},\"features\":[]}", 26910)]
    // latestWkid (modern EPSG) wins over the legacy wkid when both are present.
    [InlineData("{\"spatialReference\":{\"wkid\":102100,\"latestWkid\":3857},\"features\":[]}", 3857)]
    // No spatial reference at all → undetected.
    [InlineData("{\"features\":[]}", null)]
    public async Task TryDetectSridAsync_ResolvesGsrWkid(string json, int? expected)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var srid = await GeoServicesJsonFormatReader.TryDetectSridAsync(stream, CancellationToken.None);
        srid.Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PolygonRings_ReturnsPolygon()
    {
        const string json = """
            {"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"id":1},"geometry":{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeAssignableTo<Polygon>();
        features[0].Geometry!.Area.Should().BeApproximately(100, 0.001);
        features[0].Attributes["id"].Should().Be(1L);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PolylinePaths_ReturnsLineString()
    {
        const string json = """
            {"geometryType":"esriGeometryPolyline","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"id":2},"geometry":{"paths":[[[0,0],[1,1],[2,2]]]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeOfType<LineString>();
        features[0].Geometry!.NumPoints.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_CurveRings_ReturnsDensifiedPolygon()
    {
        const string json = """
            {"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":3857},"features":[
            {"attributes":{"id":4},"geometry":{"curveRings":[[[0,0],[0,10],[10,10],[10,0],{"c":[[0,0],[5,-5]]}]]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().ContainSingle();
        var polygon = features[0].Geometry.Should().BeOfType<Polygon>().Subject;
        polygon.IsValid.Should().BeTrue();
        polygon.Area.Should().BeApproximately(100 + (Math.PI * 25 / 2), 0.5);
        polygon.EnvelopeInternal.MinY.Should().BeApproximately(-5, 0.01);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_CurvePaths_ReturnsDensifiedLineString()
    {
        const string json = """
            {"geometryType":"esriGeometryPolyline","spatialReference":{"wkid":3857},"features":[
            {"attributes":{"id":5},"geometry":{"curvePaths":[[[0,0],{"c":[[2,0],[1,1]]}]]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().ContainSingle();
        var line = features[0].Geometry.Should().BeOfType<LineString>().Subject;
        line.NumPoints.Should().BeGreaterThan(3);
        line.EndPoint.X.Should().Be(2);
        line.EnvelopeInternal.MaxY.Should().BeApproximately(1, 0.01);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_MalformedCurveSegment_ReportsOnlyThatRowUnreadable()
    {
        const string json = """
            {"geometryType":"esriGeometryPolyline","spatialReference":{"wkid":3857},"features":[
            {"attributes":{"id":1},"geometry":{"curvePaths":[[[0,0],{"q":[[2,0]]}]]}},
            {"attributes":{"id":2},"geometry":{"paths":[[[0,0],[1,1]]]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().HaveCount(2);
        var unreadable = features[0].Should().BeOfType<UnreadableSourceFeature>().Subject;
        unreadable.FeatureIndex.Should().Be(0);
        unreadable.Reason.Should().Contain("true curve");
        features[1].Geometry.Should().BeOfType<LineString>();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CurvePathWithNullMeasures_ImportsLikeLinearPath()
    {
        const string json = """
            {"geometryType":"esriGeometryPolyline","hasM":true,"spatialReference":{"wkid":3857},"features":[
            {"attributes":{"id":1},"geometry":{"curvePaths":[[[0,0,null],{"c":[[2,0,null],[1,1]]}]]}},
            {"attributes":{"id":2},"geometry":{"paths":[[[0,0,null],[1,1,null]]]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().HaveCount(2);
        var curve = features[0].Geometry.Should().BeOfType<LineString>().Subject;
        curve.EndPoint.X.Should().Be(2);
        curve.EnvelopeInternal.MaxY.Should().BeApproximately(1, 0.01);
        features[1].Geometry.Should().BeOfType<LineString>();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_UnrecognisedGeometryObject_ReportsTheRowUnreadable()
    {
        const string json = """
            {"geometryType":"esriGeometryPolyline","spatialReference":{"wkid":3857},"features":[
            {"attributes":{"id":1},"geometry":{"curvePaths":{"c":[[2,0],[1,1]]}}},
            {"attributes":{"id":2},"geometry":{"x":5}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().HaveCount(2).And.AllBeOfType<UnreadableSourceFeature>();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_EmptyGeometryObjects_ImportWithoutGeometry()
    {
        const string json = """
            {"geometryType":"esriGeometryPoint","spatialReference":{"wkid":3857},"features":[
            {"attributes":{"id":1},"geometry":{}},
            {"attributes":{"id":2},"geometry":{"x":null,"y":null,"spatialReference":{"wkid":3857}}},
            {"attributes":{"id":3},"geometry":{"x":"NaN","y":"NaN"}},
            {"attributes":{"id":4},"geometry":{"paths":[]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().HaveCount(4).And.OnlyContain(feature => feature is NetTopologySuite.Features.Feature && feature.Geometry == null);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_SameWindingNestedRings_PreservesIslandAndItsHole()
    {
        const string json = """
            {"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"id":3},"geometry":{"rings":[
              [[5,5],[5,15],[15,15],[15,5],[5,5]],
              [[7,7],[7,13],[13,13],[13,7],[7,7]],
              [[0,0],[0,20],[20,20],[20,0],[0,0]],
              [[2,2],[2,18],[18,18],[18,2],[2,2]]
            ]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().ContainSingle();
        var multi = features[0].Geometry.Should().BeOfType<MultiPolygon>().Subject;
        multi.NumGeometries.Should().Be(2);
        multi.IsValid.Should().BeTrue();
        multi.Area.Should().BeApproximately(208, 0.001);
        multi.Covers(multi.Factory.CreatePoint(new Coordinate(6, 6))).Should().BeTrue();
        multi.Covers(multi.Factory.CreatePoint(new Coordinate(10, 10))).Should().BeFalse();
        multi.Covers(multi.Factory.CreatePoint(new Coordinate(3, 3))).Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_CounterClockwiseShellsWithClockwiseHoles_KeepsEveryHoleHollow()
    {
        const string json = """
            {"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"id":3},"geometry":{"rings":[
              [[0,0],[10,0],[10,10],[0,10],[0,0]],
              [[20,0],[30,0],[30,10],[20,10],[20,0]],
              [[4,4],[4,6],[6,6],[6,4],[4,4]],
              [[24,4],[24,6],[26,6],[26,4],[24,4]]
            ]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().ContainSingle();
        var multi = features[0].Geometry.Should().BeOfType<MultiPolygon>().Subject;
        multi.IsValid.Should().BeTrue();
        multi.Geometries.Cast<Polygon>()
            .Should().HaveCount(2)
            .And.OnlyContain(polygon => polygon.NumInteriorRings == 1);
        multi.Area.Should().BeApproximately(192, 0.001);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_MultiRingPolygonWithHolesAndNestedShell_PairsHolesWithSmallestContainingShell()
    {
        // Outer shell CW [0..20] (area 400), outer hole CCW [2..18] (area 256),
        // island shell CW [5..15] (area 100), island hole CCW [7..13] (area 36).
        const string json = """
            {"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"id":3},"geometry":{"rings":[
              [[0,0],[0,20],[20,20],[20,0],[0,0]],
              [[5,5],[5,15],[15,15],[15,5],[5,5]],
              [[2,2],[18,2],[18,18],[2,18],[2,2]],
              [[7,7],[13,7],[13,13],[7,13],[7,7]]
            ]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().ContainSingle();
        var multi = features[0].Geometry.Should().BeOfType<MultiPolygon>().Subject;
        multi.NumGeometries.Should().Be(2);

        // Total area = (400 - 256) + (100 - 36) = 144 + 64 = 208
        multi.Area.Should().BeApproximately(208, 0.001);

        for (var i = 0; i < multi.NumGeometries; i++)
        {
            var poly = (Polygon)multi.GetGeometryN(i);
            poly.NumInteriorRings.Should().Be(1);
            Orientation.IsCCW(poly.ExteriorRing.CoordinateSequence).Should().BeTrue();
            Orientation.IsCCW(poly.GetInteriorRingN(0).CoordinateSequence).Should().BeFalse();
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PolygonExceedingMaxRings_ThrowsInvalidDataException()
    {
        var rings = string.Join(",", Enumerable.Range(0, 6).Select(i =>
            $"[[{i},{i}],[{i},{i + 1}],[{i + 1},{i + 1}],[{i + 1},{i}],[{i},{i}]]"));
        var json = $$$"""{"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":4326},"features":[{"geometry":{"rings":[{{{rings}}}]}}]}""";
        var limits = new ImportLimits { MaxRings = 4 };

        var act = async () =>
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            await foreach (var feature in GeoServicesJsonFormatReader.ReadStreamingAsync(stream, new(limits), CancellationToken.None))
            {
                _ = feature;
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ring count*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PolygonExceedingMaxVertices_ThrowsInvalidDataException()
    {
        const string json = """
            {"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":4326},"features":[
            {"geometry":{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}}]}
            """;
        var limits = new ImportLimits { MaxVertices = 3 };

        var act = async () =>
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            await foreach (var feature in GeoServicesJsonFormatReader.ReadStreamingAsync(stream, new(limits), CancellationToken.None))
            {
                _ = feature;
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*vertex count*");
    }

    [UnitTheory]
    [InlineData("""{"geometryType":"esriGeometryPolygon","features":[{"geometry":{"rings":[123]}}]}""")]
    [InlineData("""{"geometryType":"esriGeometryPolyline","features":[{"geometry":{"paths":["bad"]}}]}""")]
    public async Task ReadStreamingAsync_NonArrayRingOrPathElement_ThrowsInvalidDataException(string json)
    {
        var act = async () => await ReadAsync(json);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_HighPrecisionAndOutOfRangeNumbers_PreservedAsExactText()
    {
        const string json = """
            {"geometryType":"esriGeometryPoint","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"huge":1e400,"big_id":12345678901234567890,"precise":0.1234567890123456789,"int64_max_plus":9007199254740993,"exact_double":12.5},"geometry":{"x":1,"y":2}}]}
            """;

        var features = await ReadAsync(json);

        var attributes = features.Should().ContainSingle().Subject.Attributes;
        attributes["huge"].Should().Be("1e400");
        attributes["big_id"].Should().Be("12345678901234567890");
        attributes["precise"].Should().Be("0.1234567890123456789");
        attributes["int64_max_plus"].Should().Be(9007199254740993L);
        attributes["exact_double"].Should().Be(12.5d);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_NonObjectFeatureElement_ReportsOnlyThatRowUnreadable()
    {
        const string json = """
            {"geometryType":"esriGeometryPoint","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"id":1},"geometry":{"x":1,"y":2}},
            null,
            42,
            {"attributes":{"id":4},"geometry":{"x":3,"y":4}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().HaveCount(4);
        features[0].Geometry.Should().BeOfType<Point>();
        features[1].Should().BeOfType<UnreadableSourceFeature>().Which.FeatureIndex.Should().Be(1);
        features[1].As<UnreadableSourceFeature>().Reason.Should().Contain("not a JSON object");
        features[2].Should().BeOfType<UnreadableSourceFeature>().Which.FeatureIndex.Should().Be(2);
        features[2].As<UnreadableSourceFeature>().Reason.Should().Contain("not a JSON object");
        features[3].Geometry.Should().BeOfType<Point>();
    }

    [UnitTheory]
    [InlineData("""["NaN","NaN"]""")]
    [InlineData("null")]
    [InlineData("[1]")]
    [InlineData("[1e400,0]")]
    [InlineData("[5,0,1e400]")]
    public async Task ReadStreamingAsync_PolylineWithUnreadableVertex_ReportsRowUnreadable(string badVertex)
    {
        var json = $$$"""
            {"geometryType":"esriGeometryPolyline","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"id":1},"geometry":{"paths":[[[0,0],{{{badVertex}}},[10,0]]]}},
            {"attributes":{"id":2},"geometry":{"paths":[[[0,0],[1,1]]]}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>().Which.FeatureIndex.Should().Be(0);
        features[1].Geometry.Should().BeOfType<LineString>();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_PointWithOutOfRangeOrdinate_ReportsOnlyThatRowUnreadable()
    {
        const string json = """
            {"geometryType":"esriGeometryPoint","spatialReference":{"wkid":4326},"features":[
            {"attributes":{"id":1},"geometry":{"x":1e400,"y":0}},
            {"attributes":{"id":2},"geometry":{"x":1,"y":2}}]}
            """;

        var features = await ReadAsync(json);

        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>().Which.FeatureIndex.Should().Be(0);
        features[1].Geometry.Should().BeOfType<Point>();
    }
}
