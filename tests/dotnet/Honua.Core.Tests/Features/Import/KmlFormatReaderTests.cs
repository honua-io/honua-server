// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class KmlFormatReaderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PreservesMultiGeometryExtendedDataAndAltitude()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>Composite feature</name>
                  <ExtendedData>
                    <Data name="category"><value>survey</value></Data>
                    <SchemaData schemaUrl="#schema">
                      <SimpleData name="priority">high</SimpleData>
                    </SchemaData>
                  </ExtendedData>
                  <MultiGeometry>
                    <Point><coordinates>-122.1,37.1,15</coordinates></Point>
                    <LineString><coordinates>-122.2,37.2,20 -122.3,37.3,30</coordinates></LineString>
                  </MultiGeometry>
                </Placemark>
              </Document>
            </kml>
            """));

        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var parsedFeature in KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(parsedFeature);
        }

        features.Should().ContainSingle();
        var result = features[0];
        result.Attributes["name"].Should().Be("Composite feature");
        result.Attributes["category"].Should().Be("survey");
        result.Attributes["priority"].Should().Be("high");

        result.Geometry.Should().BeOfType<GeometryCollection>();
        result.Geometry!.NumGeometries.Should().Be(2);
        var point = result.Geometry.GetGeometryN(0).Should().BeOfType<Point>().Subject;
        // This test asserted only Z, so a reader that swapped longitude
        // and latitude passed it. KML is lon,lat[,alt] while most XML geo formats are lat-first,
        // which makes transposition the characteristic silent-wrong-data failure for this format.
        point.X.Should().Be(-122.1);
        point.Y.Should().Be(37.1);
        point.Coordinate.Z.Should().Be(15);
        var line = result.Geometry.GetGeometryN(1).Should().BeOfType<LineString>().Subject;
        line.Coordinates[0].X.Should().Be(-122.2);
        line.Coordinates[0].Y.Should().Be(37.2);
        line.Coordinates[0].Z.Should().Be(20);
        line.Coordinates[1].X.Should().Be(-122.3);
        line.Coordinates[1].Y.Should().Be(37.3);
        line.Coordinates[1].Z.Should().Be(30);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PointCoordinates_AreLongitudeThenLatitude()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>Ushuaia</name>
                  <Point><coordinates>-68.3029,-54.8019,7.5</coordinates></Point>
                </Placemark>
              </Document>
            </kml>
            """);

        var point = features.Should().ContainSingle().Subject.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().Be(-68.3029, "KML coordinates are longitude first");
        point.Y.Should().Be(-54.8019, "KML coordinates are latitude second");
        point.Coordinate.Z.Should().Be(7.5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PolygonWithHole_PreservesBothRingsAndTheirWinding()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>zone-with-hole</name>
                  <Polygon>
                    <outerBoundaryIs><LinearRing><coordinates>
                      -122.5,37.7 -122.3,37.7 -122.3,37.9 -122.5,37.9 -122.5,37.7
                    </coordinates></LinearRing></outerBoundaryIs>
                    <innerBoundaryIs><LinearRing><coordinates>
                      -122.45,37.75 -122.35,37.75 -122.35,37.85 -122.45,37.85 -122.45,37.75
                    </coordinates></LinearRing></innerBoundaryIs>
                  </Polygon>
                </Placemark>
              </Document>
            </kml>
            """);

        var polygon = features.Should().ContainSingle().Subject.Geometry.Should().BeOfType<Polygon>().Subject;
        polygon.NumInteriorRings.Should().Be(1, "the innerBoundaryIs ring must become a hole, not a second shell");
        polygon.ExteriorRing.Coordinates.Should().HaveCount(5);
        polygon.ExteriorRing.Coordinates[0].X.Should().Be(-122.5);
        polygon.ExteriorRing.Coordinates[0].Y.Should().Be(37.7);
        polygon.ExteriorRing.Coordinates[2].X.Should().Be(-122.3);
        polygon.ExteriorRing.Coordinates[2].Y.Should().Be(37.9);
        polygon.GetInteriorRingN(0).Coordinates[0].X.Should().Be(-122.45);
        polygon.GetInteriorRingN(0).Coordinates[0].Y.Should().Be(37.75);
        polygon.Area.Should().BeApproximately(0.03, 1e-12, "0.2 x 0.2 outer minus 0.1 x 0.1 hole");
        polygon.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UnclosedRing_IsClosedRatherThanDiscarded()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <Polygon><outerBoundaryIs><LinearRing><coordinates>
                    -1,-1 1,-1 1,1 -1,1
                  </coordinates></LinearRing></outerBoundaryIs></Polygon>
                </Placemark>
              </Document>
            </kml>
            """);

        var polygon = features.Should().ContainSingle().Subject.Geometry.Should().BeOfType<Polygon>().Subject;
        polygon.ExteriorRing.IsClosed.Should().BeTrue();
        polygon.ExteriorRing.Coordinates[0].Should().Be(polygon.ExteriorRing.Coordinates[^1]);
        polygon.Area.Should().BeApproximately(4d, 1e-12, "a 2 x 2 square");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PlacemarksInNestedFolders_YieldsEveryPlacemarkInOrder()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Folder>
                  <name>west</name>
                  <Placemark><name>first</name><Point><coordinates>-122.4194,37.7749</coordinates></Point></Placemark>
                  <Folder>
                    <name>west/inner</name>
                    <Placemark><name>second</name><Point><coordinates>-157.8583,21.3069</coordinates></Point></Placemark>
                  </Folder>
                </Folder>
                <Placemark><name>third</name><Point><coordinates>-68.3029,-54.8019</coordinates></Point></Placemark>
              </Document>
            </kml>
            """);

        features.Should().HaveCount(3);
        features.Select(feature => feature.Attributes["name"]).Should().Equal("first", "second", "third");
        var expected = new[] { (-122.4194, 37.7749), (-157.8583, 21.3069), (-68.3029, -54.8019) };
        for (var i = 0; i < expected.Length; i++)
        {
            var point = features[i].Geometry.Should().BeOfType<Point>().Subject;
            point.X.Should().Be(expected[i].Item1);
            point.Y.Should().Be(expected[i].Item2);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_LinearRing_IsImportedAsClosedLineString()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>ring</name>
                  <LinearRing><coordinates>-122,37 -121,37 -121,38 -122,38</coordinates></LinearRing>
                </Placemark>
              </Document>
            </kml>
            """);

        var line = features.Should().ContainSingle().Subject.Geometry.Should().BeOfType<LineString>().Subject;
        line.IsClosed.Should().BeTrue();
        line.Coordinates.Should().HaveCount(5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_GxTrack_ImportsLineOrPointAndIgnoresWhen()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2" xmlns:gx="http://www.google.com/kml/ext/2.2">
              <Document>
                <Placemark>
                  <name>two-points</name>
                  <gx:Track>
                    <when>2026-01-01T00:00:00Z</when>
                    <when>2026-01-01T00:01:00Z</when>
                    <gx:coord>-122.1 37.1 10</gx:coord>
                    <gx:coord>-122.2 37.2 20</gx:coord>
                  </gx:Track>
                </Placemark>
                <Placemark>
                  <name>one-point</name>
                  <gx:Track>
                    <when>2026-01-01T00:00:00Z</when>
                    <gx:coord>-122.3 37.3 30</gx:coord>
                  </gx:Track>
                </Placemark>
              </Document>
            </kml>
            """);

        features.Should().HaveCount(2);
        features[0].Attributes.Exists("when").Should().BeFalse();
        var line = features[0].Geometry.Should().BeOfType<LineString>().Subject;
        line.Coordinates.Select(c => (c.X, c.Y, c.Z)).Should().Equal((-122.1, 37.1, 10d), (-122.2, 37.2, 20d));
        features[1].Attributes.Exists("when").Should().BeFalse();
        var point = features[1].Geometry.Should().BeOfType<Point>().Subject;
        (point.X, point.Y, point.Coordinate.Z).Should().Be((-122.3, 37.3, 30d));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_GxMultiTrackAndMultiGeometry_ImportsLines()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2" xmlns:gx="http://www.google.com/kml/ext/2.2">
              <Document>
                <Placemark>
                  <gx:MultiTrack>
                    <gx:Track><gx:coord>-122.1 37.1</gx:coord><gx:coord>-122.2 37.2</gx:coord></gx:Track>
                    <gx:Track><gx:coord>-122.3 37.3</gx:coord><gx:coord>-122.4 37.4</gx:coord></gx:Track>
                  </gx:MultiTrack>
                </Placemark>
                <Placemark>
                  <MultiGeometry>
                    <LinearRing><coordinates>0,0 1,0 1,1 0,1 0,0</coordinates></LinearRing>
                    <gx:Track><gx:coord>2 3</gx:coord><gx:coord>4 5</gx:coord></gx:Track>
                    <gx:MultiTrack>
                      <gx:Track><gx:coord>6 7</gx:coord><gx:coord>8 9</gx:coord></gx:Track>
                    </gx:MultiTrack>
                  </MultiGeometry>
                </Placemark>
              </Document>
            </kml>
            """);

        features.Should().HaveCount(2);
        features[0].Geometry.Should().BeOfType<MultiLineString>().Which.NumGeometries.Should().Be(2);
        var multiLine = features[1].Geometry.Should().BeOfType<MultiLineString>().Subject;
        multiLine.NumGeometries.Should().Be(3);
        multiLine.Geometries.Should().AllBeOfType<LineString>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_NestedNameAndDescription_DoNotReplacePlacemarkValues()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>outer-name</name>
                  <description>outer-desc</description>
                  <ExtendedData><name>inner-name</name><description>inner-desc</description></ExtendedData>
                  <Point><coordinates>0,0</coordinates></Point>
                </Placemark>
                <Placemark>
                  <Region><name>region-name</name><description>region-desc</description></Region>
                  <Point><coordinates>1,1</coordinates></Point>
                </Placemark>
              </Document>
            </kml>
            """);

        features.Should().HaveCount(2);
        features[0].Attributes["name"].Should().Be("outer-name");
        features[0].Attributes["description"].Should().Be("outer-desc");
        features[1].Attributes.Exists("name").Should().BeFalse();
        features[1].Attributes.Exists("description").Should().BeFalse();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_PlacemarkWithAtomAuthorName_KeepsPlacemarkName()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2" xmlns:atom="http://www.w3.org/2005/Atom">
              <Document>
                <Placemark>
                  <name>Honolulu Harbor</name>
                  <atom:author><atom:name>Surveyor Jane</atom:name></atom:author>
                  <Point><coordinates>-157.86,21.31</coordinates></Point>
                </Placemark>
              </Document>
            </kml>
            """);

        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes["name"].Should().Be("Honolulu Harbor");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GxTrackWithEmptyCoordAndExtendedData_PreservesAttributesAndSkipsEmptyCoord()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2" xmlns:gx="http://www.google.com/kml/ext/2.2">
              <Document>
                <Placemark>
                  <name>survey-track</name>
                  <gx:Track>
                    <when>2026-01-01T00:00:00Z</when>
                    <when>2026-01-01T00:01:00Z</when>
                    <when>2026-01-01T00:02:00Z</when>
                    <gx:coord>-122.1 37.1 10</gx:coord>
                    <gx:coord/>
                    <gx:coord>-122.2 37.2 20</gx:coord>
                    <ExtendedData>
                      <Data name="vehicle"><value>boat-7</value></Data>
                    </ExtendedData>
                  </gx:Track>
                </Placemark>
              </Document>
            </kml>
            """);

        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes["vehicle"].Should().Be("boat-7");
        var line = feature.Geometry.Should().BeOfType<LineString>().Subject;
        line.Coordinates.Select(c => (c.X, c.Y, c.Z)).Should().Equal((-122.1, 37.1, 10d), (-122.2, 37.2, 20d));
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GxMultiTrackWithEmptyMember_KeepsValidTracksAndExtendedData()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2" xmlns:gx="http://www.google.com/kml/ext/2.2">
              <Document>
                <Placemark>
                  <name>mixed-tracks</name>
                  <gx:MultiTrack>
                    <gx:Track><gx:coord/></gx:Track>
                    <gx:Track><gx:coord>-122.1 37.1</gx:coord><gx:coord>-122.2 37.2</gx:coord></gx:Track>
                    <ExtendedData>
                      <Data name="mission"><value>coastal</value></Data>
                    </ExtendedData>
                  </gx:MultiTrack>
                </Placemark>
              </Document>
            </kml>
            """);

        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes["mission"].Should().Be("coastal");
        var line = feature.Geometry.Should().BeOfType<LineString>().Subject;
        line.Coordinates.Select(c => (c.X, c.Y)).Should().Equal((-122.1, 37.1), (-122.2, 37.2));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_DeeplyNestedMultiGeometry_ThrowsInvalidDataException()
    {
        const int depth = 40;
        var builder = new StringBuilder();
        builder.Append("""<?xml version="1.0" encoding="UTF-8"?><kml xmlns="http://www.opengis.net/kml/2.2"><Document><Placemark>""");
        for (var i = 0; i < depth; i++)
        {
            builder.Append("<MultiGeometry>");
        }

        builder.Append("<Point><coordinates>0,0</coordinates></Point>");
        for (var i = 0; i < depth; i++)
        {
            builder.Append("</MultiGeometry>");
        }

        builder.Append("</Placemark></Document></kml>");

        var act = () => ReadAllAsync(builder.ToString());

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*MultiGeometry*depth*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ExcessiveXmlDepth_ThrowsInvalidDataException()
    {
        const int depth = 70;
        var builder = new StringBuilder();
        builder.Append("""<?xml version="1.0" encoding="UTF-8"?><kml xmlns="http://www.opengis.net/kml/2.2">""");
        for (var i = 0; i < depth; i++)
        {
            builder.Append("<Folder>");
        }

        for (var i = 0; i < depth; i++)
        {
            builder.Append("</Folder>");
        }

        builder.Append("</kml>");

        var act = () => ReadAllAsync(builder.ToString());

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*depth*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE kml [<!ENTITY xxe SYSTEM "file:///etc/passwd">]><kml xmlns="http://www.opengis.net/kml/2.2"><Document><Placemark><name>&xxe;</name><Point><coordinates>0,0</coordinates></Point></Placemark></Document></kml>""")]
    [InlineData("""<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE kml [<!ENTITY a "lol"><!ENTITY b "&a;&a;&a;&a;">]><kml xmlns="http://www.opengis.net/kml/2.2"><Document><Placemark><name>&b;</name><Point><coordinates>0,0</coordinates></Point></Placemark></Document></kml>""")]
    public async Task ReadStreamingAsync_DtdOrExternalEntity_ThrowsInvalidDataException(string kml)
    {
        var act = () => ReadAllAsync(kml);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    private static async Task<List<NetTopologySuite.Features.IFeature>> ReadAllAsync(string kml)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(kml));
        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }
}
