// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoJsonArtifactCodecTests
{
    [UnitTest]
    public void RoundTrip_AllGeometryTypesWith3DZAndAttributes_PreservesValuesWithoutReflection()
    {
        var features = BuildSampleFeatures(NtsGeometryServices.Instance.CreateGeometryFactory(3857));
        var dataUri = FeatureCollectionArtifact.BuildDataUri(
            FeatureCollectionArtifact.WriteFeatureCollection(features, "codec.test"));

        FeatureCollectionArtifact.TryParseDataUri(dataUri, out var parsed, out var error)
            .Should().BeTrue(error);
        parsed.Should().HaveCount(features.Length);

        var parsedPoint = (Point)parsed[0].Geometry;
        parsedPoint.SRID.Should().Be(3857);
        parsedPoint.X.Should().Be(10.5);
        parsedPoint.Y.Should().Be(20.25);
        parsedPoint.Coordinate.Z.Should().Be(30.75);
        parsed[0].Attributes["name"].Should().Be("p1");
        parsed[0].Attributes["count"].Should().Be(42L);
        parsed[0].Attributes["flag"].Should().Be(true);
        parsed[0].Attributes["empty"].Should().BeNull();
        ((Polygon)parsed[2].Geometry).NumInteriorRings.Should().Be(1);
        ((GeometryCollection)parsed[6].Geometry).NumGeometries.Should().Be(2);
    }

    [UnitTest]
    public void Writer_ByteArrayAttribute_EmitsBase64StringInsteadOfNumericArray()
    {
        var bytes = new byte[] { 1, 2, 3, 255 };
        var feature = new Feature(new Point(0, 0), new AttributesTable { { "blob", bytes } });

        var json = GeoJsonArtifactCodec.CreateWriter().Write(feature);
        using var document = JsonDocument.Parse(json);
        var blobProp = document.RootElement.GetProperty("properties").GetProperty("blob");

        blobProp.ValueKind.Should().Be(JsonValueKind.String);
        Convert.FromBase64String(blobProp.GetString()!).Should().Equal(bytes);
    }

    [UnitTest]
    public void TryParseJson_NonFeatureCollectionOrMalformedJson_FailsCleanly()
    {
        FeatureCollectionArtifact.TryParseJson("""{"type":"Feature","geometry":null,"properties":{}}""", out _, out var err1)
            .Should().BeFalse();
        err1.Should().Contain("FeatureCollection");

        FeatureCollectionArtifact.TryParseJson("{not json", out _, out var err2)
            .Should().BeFalse();
        err2.Should().Contain("JsonReaderException");
    }

    [UnitTest]
    public void Reader_TopLevelFeatureId_PreservesIdWhenAbsentFromProperties()
    {
        const string geoJson = """
            {"type":"Feature","id":"feat-9","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"label":"ok"}}
            """;
        var feature = GeoJsonArtifactCodec.CreateReader().Read<Feature>(geoJson);
        feature.Should().NotBeNull();
        feature!.Attributes["id"].Should().Be("feat-9");
        feature.Attributes["label"].Should().Be("ok");
    }

    [UnitTest]
    public void Reader_LargeInt64AttributeAndStreamSrid_PreservesExactLongWithoutDoublePromotion()
    {
        var factory = NtsGeometryServices.Instance.CreateGeometryFactory(3857);
        var original = new Feature(
            factory.CreatePoint(new Coordinate(1, 2)),
            new AttributesTable { { "serial", 9007199254740993L } });

        var line = FeatureStreamArtifact.SerializeLine(GeoJsonArtifactCodec.CreateWriter(), original);
        var restored = FeatureStreamArtifact.DeserializeLine(
            GeoJsonArtifactCodec.CreateReader(),
            line,
            out var hasProducerSpatialReference);

        restored.Should().NotBeNull();
        hasProducerSpatialReference.Should().BeTrue();
        restored!.Geometry.SRID.Should().Be(3857);
        restored.Attributes["serial"].Should().BeOfType<long>().Which.Should().Be(9007199254740993L);
    }

    [UnitTest]
    public void TryParseJson_MalformedNestedMultiPointOrMultiPolygon_RejectsCleanlyWithJsonException()
    {
        const string badMultiPoint = """
            {"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"MultiPoint","coordinates":[1]},"properties":{}}]}
            """;
        const string badMultiPolygon = """
            {"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"MultiPolygon","coordinates":[1]},"properties":{}}]}
            """;

        FeatureCollectionArtifact.TryParseJson(badMultiPoint, out _, out var mpError)
            .Should().BeFalse();
        mpError.Should().Contain("JsonException");

        FeatureCollectionArtifact.TryParseJson(badMultiPolygon, out _, out var mpolyError)
            .Should().BeFalse();
        mpolyError.Should().Contain("JsonException");
    }

    [UnitTest]
    public void Reader_NestedObjectAndArrayAttributes_RoundTripThroughArtifactAndFileSinkWriters()
    {
        const string geoJson = """
            {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"meta":{"owner":"ops","tags":["a",2,true]},"scores":[10,{"nested":"ok"}]}}
            """;
        var feature = GeoJsonArtifactCodec.CreateReader().Read<Feature>(geoJson);
        feature.Should().NotBeNull();

        foreach (var serialized in new[] { GeoJsonArtifactCodec.CreateWriter().Write(feature!), new GeoJsonWriter().Write(feature!) })
        {
            using var doc = JsonDocument.Parse(serialized);
            var props = doc.RootElement.GetProperty("properties");
            props.GetProperty("meta").GetProperty("owner").GetString().Should().Be("ops");
            props.GetProperty("meta").GetProperty("tags")[0].GetString().Should().Be("a");
            props.GetProperty("meta").GetProperty("tags")[1].GetInt64().Should().Be(2L);
            props.GetProperty("scores")[1].GetProperty("nested").GetString().Should().Be("ok");
            serialized.Should().NotContain("ValueKind");
        }
    }

    [UnitTest]
    public void Writer_PolygonRings_EnforcesRfc7946WindingOrder()
    {
        var factory = NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);
        var clockwiseExterior = factory.CreateLinearRing([new(0, 0), new(0, 10), new(10, 10), new(10, 0), new(0, 0)]);
        var ccwHole = factory.CreateLinearRing([new(2, 2), new(4, 2), new(4, 4), new(2, 4), new(2, 2)]);
        var polygon = factory.CreatePolygon(clockwiseExterior, [ccwHole]);

        var serialized = GeoJsonArtifactCodec.CreateWriter().Write(polygon);
        var roundTripped = GeoJsonArtifactCodec.CreateReader().Read<Polygon>(serialized);

        roundTripped.Should().NotBeNull();
        Orientation.IsCCW(roundTripped!.ExteriorRing.CoordinateSequence).Should().BeTrue();
        Orientation.IsCCW(roundTripped.GetInteriorRingN(0).CoordinateSequence).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("""{"type":"name","properties":{"name":"urn:ogc:def:crs:EPSG::26904"}}""", 26904)]
    [InlineData("""{"type":"name","properties":{"name":"EPSG:3857"}}""", 3857)]
    [InlineData("""{"type":"name","properties":{"name":"CRS84"}}""", 4326)]
    public void TryParseJson_DeclaredGeoJsonCrs_AppliesSrid(string crsJson, int expectedSrid)
    {
        var json = $$$"""
            {"type":"FeatureCollection","crs":{{{crsJson}}},"features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{}}]}
            """;

        FeatureCollectionArtifact.TryParseJson(json, out var parsed, out var error).Should().BeTrue(error);
        parsed.Should().ContainSingle().Which.Geometry.SRID.Should().Be(expectedSrid);
    }

    private static IFeature[] BuildSampleFeatures(GeometryFactory factory)
    {
        var point3d = factory.CreatePoint(new CoordinateZ(10.5, 20.25, 30.75));
        var line = factory.CreateLineString([new CoordinateZ(0, 0, 1), new CoordinateZ(1, 1, 2)]);
        var polygon = factory.CreatePolygon(
            factory.CreateLinearRing([new Coordinate(0, 0), new Coordinate(10, 0), new Coordinate(10, 10), new Coordinate(0, 10), new Coordinate(0, 0)]),
            [factory.CreateLinearRing([new Coordinate(2, 2), new Coordinate(2, 4), new Coordinate(4, 4), new Coordinate(4, 2), new Coordinate(2, 2)])]);
        return
        [
            new Feature(point3d, new AttributesTable { { "name", "p1" }, { "count", 42L }, { "flag", true }, { "empty", null! } }),
            new Feature(line, new AttributesTable { { "ratio", 1.5 } }),
            new Feature(polygon, new AttributesTable()),
            new Feature(factory.CreateMultiPoint([point3d, factory.CreatePoint(new Coordinate(3, 4))]), new AttributesTable()),
            new Feature(factory.CreateMultiLineString([line]), new AttributesTable()),
            new Feature(factory.CreateMultiPolygon([polygon]), new AttributesTable()),
            new Feature(factory.CreateGeometryCollection([point3d, line]), new AttributesTable()),
        ];
    }
}
