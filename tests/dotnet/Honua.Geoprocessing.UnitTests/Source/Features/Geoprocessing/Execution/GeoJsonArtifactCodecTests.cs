// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoJsonArtifactCodecTests
{
    [UnitTest]
    public void RoundTrip_AllGeometryTypesWith3DZAndAttributes_PreservesValuesWithoutReflection()
    {
        var factory = NtsGeometryServices.Instance.CreateGeometryFactory(3857);
        var point3d = factory.CreatePoint(new CoordinateZ(10.5, 20.25, 30.75));
        var line = factory.CreateLineString([new CoordinateZ(0, 0, 1), new CoordinateZ(1, 1, 2)]);
        var polygonWithHole = factory.CreatePolygon(
            factory.CreateLinearRing([new Coordinate(0, 0), new Coordinate(10, 0), new Coordinate(10, 10), new Coordinate(0, 10), new Coordinate(0, 0)]),
            [factory.CreateLinearRing([new Coordinate(2, 2), new Coordinate(2, 4), new Coordinate(4, 4), new Coordinate(4, 2), new Coordinate(2, 2)])]);
        var multiPoint = factory.CreateMultiPoint([point3d, factory.CreatePoint(new Coordinate(3, 4))]);
        var multiLine = factory.CreateMultiLineString([line]);
        var multiPolygon = factory.CreateMultiPolygon([polygonWithHole]);
        var collection = factory.CreateGeometryCollection([point3d, line]);

        var features = new IFeature[]
        {
            new Feature(point3d, new AttributesTable { { "name", "p1" }, { "count", 42L }, { "flag", true }, { "empty", null! } }),
            new Feature(line, new AttributesTable { { "ratio", 1.5 } }),
            new Feature(polygonWithHole, new AttributesTable()),
            new Feature(multiPoint, new AttributesTable()),
            new Feature(multiLine, new AttributesTable()),
            new Feature(multiPolygon, new AttributesTable()),
            new Feature(collection, new AttributesTable()),
        };

        var payload = FeatureCollectionArtifact.WriteFeatureCollection(features, "codec.test");
        var dataUri = FeatureCollectionArtifact.BuildDataUri(payload);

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

        var parsedPolygon = (Polygon)parsed[2].Geometry;
        parsedPolygon.NumInteriorRings.Should().Be(1);

        var parsedCollection = (GeometryCollection)parsed[6].Geometry;
        parsedCollection.NumGeometries.Should().Be(2);
    }

    [UnitTest]
    public void TryParseJson_NonFeatureCollectionOrMalformedJson_FailsCleanly()
    {
        FeatureCollectionArtifact.TryParseJson("""{"type":"Feature","geometry":null,"properties":{}}""", out _, out var err1)
            .Should().BeFalse();
        err1.Should().Contain("FeatureCollection");

        FeatureCollectionArtifact.TryParseJson("{not json", out _, out var err2)
            .Should().BeFalse();
        err2.Should().Contain("JsonException");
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
}
