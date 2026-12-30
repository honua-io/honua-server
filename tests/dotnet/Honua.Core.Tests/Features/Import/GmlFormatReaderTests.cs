// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class GmlFormatReaderTests
{
    // -----------------------------------------------------------------------
    // ParseSrsNameToSrid
    // -----------------------------------------------------------------------

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("EPSG:4326", 4326)]
    [InlineData("urn:ogc:def:crs:EPSG::4326", 4326)]
    [InlineData("urn:ogc:def:crs:EPSG::25832", 25832)]
    [InlineData("http://www.opengis.net/gml/srs/epsg.xml#4326", 4326)]
    // OGC CRS84 (WGS 84 long/lat) resolves to EPSG:4326 across its URN, short, and URL forms.
    [InlineData("CRS84", 4326)]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", 4326)]
    [InlineData("CRS:84", 4326)]
    [InlineData("http://www.opengis.net/def/crs/OGC/1.3/CRS84", 4326)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseSrsNameToSrid_ReturnsExpectedSrid(string? srsName, int? expected)
    {
        var result = GmlFormatReader.ParseSrsNameToSrid(srsName);
        result.Should().Be(expected);
    }

    // -----------------------------------------------------------------------
    // GML 3 FeatureCollection — basic geometry types
    // -----------------------------------------------------------------------

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_Gml3Point_ReturnsPointFeature()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf"
              srsName="EPSG:4326">
              <gml:featureMember>
                <sf:Road>
                  <sf:name>Main St</sf:name>
                  <sf:geometry>
                    <gml:Point>
                      <gml:pos>-122.1 37.5</gml:pos>
                    </gml:Point>
                  </sf:geometry>
                </sf:Road>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeOfType<Point>();
        var point = (Point)features[0].Geometry!;
        point.X.Should().BeApproximately(-122.1, 0.0001);
        point.Y.Should().BeApproximately(37.5, 0.0001);
        features[0].Attributes["name"].Should().Be("Main St");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_Gml3LineString_ReturnsLineStringFeature()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf">
              <gml:featureMember>
                <sf:Road>
                  <sf:name>Highway 1</sf:name>
                  <sf:geom>
                    <gml:LineString srsName="EPSG:4326">
                      <gml:posList>-122.1 37.5 -122.2 37.6 -122.3 37.7</gml:posList>
                    </gml:LineString>
                  </sf:geom>
                </sf:Road>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeOfType<LineString>();
        var line = (LineString)features[0].Geometry!;
        line.NumPoints.Should().Be(3);
        features[0].Attributes["name"].Should().Be("Highway 1");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_Gml3Polygon_ReturnsPolygonFeature()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf">
              <gml:featureMember>
                <sf:Parcel>
                  <sf:parcelId>P-001</sf:parcelId>
                  <sf:shape>
                    <gml:Polygon srsName="EPSG:4326">
                      <gml:exterior>
                        <gml:LinearRing>
                          <gml:posList>0 0 0 1 1 1 1 0 0 0</gml:posList>
                        </gml:LinearRing>
                      </gml:exterior>
                    </gml:Polygon>
                  </sf:shape>
                </sf:Parcel>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().ContainSingle();
        features[0].Geometry.Should().BeOfType<Polygon>();
        features[0].Attributes["parcelId"].Should().Be("P-001");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_Gml3PolygonWithHole_PreservesInteriorRing()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf">
              <gml:featureMember>
                <sf:Zone>
                  <sf:geom>
                    <gml:Polygon>
                      <gml:exterior>
                        <gml:LinearRing>
                          <gml:posList>0 0 0 10 10 10 10 0 0 0</gml:posList>
                        </gml:LinearRing>
                      </gml:exterior>
                      <gml:interior>
                        <gml:LinearRing>
                          <gml:posList>2 2 2 4 4 4 4 2 2 2</gml:posList>
                        </gml:LinearRing>
                      </gml:interior>
                    </gml:Polygon>
                  </sf:geom>
                </sf:Zone>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().ContainSingle();
        var polygon = features[0].Geometry.Should().BeOfType<Polygon>().Subject;
        polygon.NumInteriorRings.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_MultipleFeatureMembers_ReturnsAllFeatures()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf">
              <gml:featureMember>
                <sf:City>
                  <sf:name>Springfield</sf:name>
                  <sf:location>
                    <gml:Point><gml:pos>-89.6 39.8</gml:pos></gml:Point>
                  </sf:location>
                </sf:City>
              </gml:featureMember>
              <gml:featureMember>
                <sf:City>
                  <sf:name>Shelbyville</sf:name>
                  <sf:location>
                    <gml:Point><gml:pos>-88.5 40.1</gml:pos></gml:Point>
                  </sf:location>
                </sf:City>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().HaveCount(2);
        features[0].Attributes["name"].Should().Be("Springfield");
        features[1].Attributes["name"].Should().Be("Shelbyville");
    }

    // -----------------------------------------------------------------------
    // GML 2 coordinates element
    // -----------------------------------------------------------------------

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_Gml2Coordinates_ParsesTupleList()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs/1.1"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com">
              <gml:featureMember>
                <sf:Road>
                  <sf:name>Old Road</sf:name>
                  <sf:geom>
                    <gml:LineString srsName="EPSG:4326">
                      <gml:coordinates>-122.1,37.5 -122.2,37.6 -122.3,37.7</gml:coordinates>
                    </gml:LineString>
                  </sf:geom>
                </sf:Road>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().ContainSingle();
        var line = features[0].Geometry.Should().BeOfType<LineString>().Subject;
        line.NumPoints.Should().Be(3);
        line.Coordinates[0].X.Should().BeApproximately(-122.1, 0.0001);
        line.Coordinates[0].Y.Should().BeApproximately(37.5, 0.0001);
    }

    // -----------------------------------------------------------------------
    // SRS detection
    // -----------------------------------------------------------------------

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryDetectSridAsync_SrsNameOnCollection_ReturnsEpsgCode()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              srsName="urn:ogc:def:crs:EPSG::25832">
            </wfs:FeatureCollection>
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gml));
        var srid = await GmlFormatReader.TryDetectSridAsync(stream, CancellationToken.None);

        srid.Should().Be(25832);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryDetectSridAsync_NoSrsName_ReturnsNull()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml">
            </wfs:FeatureCollection>
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gml));
        var srid = await GmlFormatReader.TryDetectSridAsync(stream, CancellationToken.None);

        srid.Should().BeNull();
    }

    // -----------------------------------------------------------------------
    // Multi-geometry types
    // -----------------------------------------------------------------------

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_MultiPoint_ReturnsMultiPoint()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com">
              <gml:featureMember>
                <sf:Cluster>
                  <sf:geom>
                    <gml:MultiPoint>
                      <gml:Point><gml:pos>1 2</gml:pos></gml:Point>
                      <gml:Point><gml:pos>3 4</gml:pos></gml:Point>
                    </gml:MultiPoint>
                  </sf:geom>
                </sf:Cluster>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().ContainSingle();
        var mp = features[0].Geometry.Should().BeOfType<MultiPoint>().Subject;
        mp.NumGeometries.Should().Be(2);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    // -----------------------------------------------------------------------
    // CRS-dependent axis order
    // -----------------------------------------------------------------------

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UrnGeographicCrs_SwapsLatLonToLonLat()
    {
        // urn:ogc:def:crs:EPSG::4326 carries the authority axis order (latitude, longitude), so
        // ordinates written "lat lon" must be swapped into the internal lon/lat (X=lon, Y=lat).
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf"
              srsName="urn:ogc:def:crs:EPSG::4326">
              <gml:featureMember>
                <sf:Site>
                  <sf:geometry>
                    <gml:Point>
                      <gml:pos>37.5 -122.1</gml:pos>
                    </gml:Point>
                  </sf:geometry>
                </sf:Site>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var point = (Point)features.Should().ContainSingle().Subject.Geometry!;
        point.X.Should().BeApproximately(-122.1, 0.0001, "longitude must land on X after the swap");
        point.Y.Should().BeApproximately(37.5, 0.0001, "latitude must land on Y after the swap");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ShortEpsgGeographicCrs_DoesNotSwap()
    {
        // The legacy short form EPSG:4326 is long/lat by convention (the ogr/QGIS default), so
        // ordinates written "lon lat" pass through unswapped.
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf"
              srsName="EPSG:4326">
              <gml:featureMember>
                <sf:Site>
                  <sf:geometry>
                    <gml:Point>
                      <gml:pos>-122.1 37.5</gml:pos>
                    </gml:Point>
                  </sf:geometry>
                </sf:Site>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var point = (Point)features.Should().ContainSingle().Subject.Geometry!;
        point.X.Should().BeApproximately(-122.1, 0.0001);
        point.Y.Should().BeApproximately(37.5, 0.0001);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UrnProjectedCrs_DoesNotSwap()
    {
        // ETRS89 / UTM zone 32N (25832) is projected easting/northing; even in URN form the axes
        // are not swapped, so easting stays on X and northing on Y.
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf"
              srsName="urn:ogc:def:crs:EPSG::25832">
              <gml:featureMember>
                <sf:Site>
                  <sf:geometry>
                    <gml:Point>
                      <gml:pos>500000 5600000</gml:pos>
                    </gml:Point>
                  </sf:geometry>
                </sf:Site>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var point = (Point)features.Should().ContainSingle().Subject.Geometry!;
        point.X.Should().BeApproximately(500000, 0.0001, "easting must stay on X for a projected CRS");
        point.Y.Should().BeApproximately(5600000, 0.0001, "northing must stay on Y for a projected CRS");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("urn:ogc:def:crs:EPSG::3851", 2901000, 7100000)]
    [InlineData("EPSG:3851", 7100000, 2901000)]
    public async Task ReadStreamingAsync_NorthingFirstProjectedCrs_SwapsOnlyInAuthorityForm(string srsName, double x, double y)
    {
        var gml = $"""
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs" xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf" srsName="{srsName}">
              <gml:featureMember>
                <sf:Site><sf:geometry><gml:Point><gml:pos>7100000 2901000</gml:pos></gml:Point></sf:geometry></sf:Site>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var point = (Point)(await CollectAsync(gml)).Should().ContainSingle().Subject.Geometry!;

        (point.X, point.Y).Should().Be((x, y));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_Crs84Urn_DoesNotSwap()
    {
        // CRS84 is explicitly long/lat even in URN form, so ordinates written "lon lat" are kept.
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf"
              srsName="urn:ogc:def:crs:OGC:1.3:CRS84">
              <gml:featureMember>
                <sf:Site>
                  <sf:geometry>
                    <gml:Point>
                      <gml:pos>-122.1 37.5</gml:pos>
                    </gml:Point>
                  </sf:geometry>
                </sf:Site>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var point = (Point)features.Should().ContainSingle().Subject.Geometry!;
        point.X.Should().BeApproximately(-122.1, 0.0001);
        point.Y.Should().BeApproximately(37.5, 0.0001);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_UrnGeographicCrs_SwapsPolygonRing()
    {
        // The swap must reach ring coordinates of an areal geometry, not just points, and must be
        // applied exactly once (no double-swap through the Polygon container).
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf"
              srsName="urn:ogc:def:crs:EPSG::4326">
              <gml:featureMember>
                <sf:Zone>
                  <sf:geometry>
                    <gml:Polygon>
                      <gml:exterior>
                        <gml:LinearRing>
                          <gml:posList>37.0 -122.0 37.0 -121.0 38.0 -121.0 38.0 -122.0 37.0 -122.0</gml:posList>
                        </gml:LinearRing>
                      </gml:exterior>
                    </gml:Polygon>
                  </sf:geometry>
                </sf:Zone>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var polygon = (Polygon)features.Should().ContainSingle().Subject.Geometry!;
        // All longitudes are in [-122,-121] (X) and latitudes in [37,38] (Y) after the swap.
        polygon.Coordinates.Should().OnlyContain(c => c.X <= -121.0 && c.X >= -122.0 && c.Y >= 37.0 && c.Y <= 38.0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_Gml3PolygonWithSrsDimension3EvenVertices_PreservesZOrdinates()
    {
        // A closed 4-vertex 3D triangle has 4 * 3 = 12 ordinates (divisible by both 2 and 3).
        // srsDimension="3" must force 3D parsing so Z is preserved instead of reading 6 2D vertices.
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf">
              <gml:featureMember>
                <sf:Roof>
                  <sf:geometry>
                    <gml:Polygon srsName="EPSG:4326" srsDimension="3">
                      <gml:exterior>
                        <gml:LinearRing>
                          <gml:posList>0 0 10 10 0 20 0 10 30 0 0 10</gml:posList>
                        </gml:LinearRing>
                      </gml:exterior>
                    </gml:Polygon>
                  </sf:geometry>
                </sf:Roof>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var polygon = (Polygon)features.Should().ContainSingle().Subject.Geometry!;
        polygon.ExteriorRing.NumPoints.Should().Be(4);
        polygon.ExteriorRing.GetCoordinateN(0).Z.Should().Be(10);
        polygon.ExteriorRing.GetCoordinateN(1).Z.Should().Be(20);
        polygon.ExteriorRing.GetCoordinateN(2).Z.Should().Be(30);
        polygon.ExteriorRing.GetCoordinateN(3).Z.Should().Be(10);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_Gml3UnclosedLinearRing_ClosesRingAutomatically()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs"
              xmlns:gml="http://www.opengis.net/gml"
              xmlns:sf="http://example.com/sf">
              <gml:featureMember>
                <sf:Triangle>
                  <sf:geometry>
                    <gml:Polygon srsName="EPSG:4326">
                      <gml:exterior>
                        <gml:LinearRing>
                          <gml:posList srsDimension="3">0 0 5 10 0 6 0 10 7</gml:posList>
                        </gml:LinearRing>
                      </gml:exterior>
                    </gml:Polygon>
                  </sf:geometry>
                </sf:Triangle>
              </gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var polygon = (Polygon)features.Should().ContainSingle().Subject.Geometry!;
        polygon.ExteriorRing.NumPoints.Should().Be(4);
        polygon.ExteriorRing.IsClosed.Should().BeTrue();
        polygon.ExteriorRing.GetCoordinateN(3).Z.Should().Be(5);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("GeometryCollection")]
    [InlineData("MultiGeometry")]
    public async Task ReadStreamingAsync_DeeplyNestedGeometryCollection_ThrowsInvalidDataException(string elementName)
    {
        const int depth = 40;
        var builder = new StringBuilder();
        builder.Append("""
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs" xmlns:gml="http://www.opengis.net/gml" xmlns:sf="http://example.com/sf">
              <gml:featureMember><sf:Item><sf:geom>
            """);
        for (var i = 0; i < depth; i++)
        {
            builder.Append("<gml:").Append(elementName).Append('>');
        }

        builder.Append("<gml:Point><gml:pos>1 2</gml:pos></gml:Point>");
        for (var i = 0; i < depth; i++)
        {
            builder.Append("</gml:").Append(elementName).Append('>');
        }

        builder.Append("</sf:geom></sf:Item></gml:featureMember></wfs:FeatureCollection>");

        var act = () => CollectAsync(builder.ToString());

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*depth*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_LineStringOfPosElements_ReadsEveryPosition()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:LineString srsName="EPSG:3857"><gml:pos>0 0</gml:pos><gml:pos>1 0</gml:pos><gml:pos>1 1</gml:pos></gml:LineString>
            """));

        var line = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<LineString>().Subject;
        line.Coordinates.Select(static c => (c.X, c.Y)).Should().Equal((0d, 0d), (1d, 0d), (1d, 1d));
    }

    [UnitTest]
    public async Task ReadStreamingAsync_InteriorRingOfPosElements_KeepsTheHole()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Polygon srsName="EPSG:3857">
              <gml:exterior><gml:LinearRing><gml:posList>0 0 10 0 10 10 0 10 0 0</gml:posList></gml:LinearRing></gml:exterior>
              <gml:interior><gml:LinearRing>
                <gml:pos>2 2</gml:pos><gml:pos>2 4</gml:pos><gml:pos>4 4</gml:pos><gml:pos>4 2</gml:pos><gml:pos>2 2</gml:pos>
              </gml:LinearRing></gml:interior>
            </gml:Polygon>
            """));

        var polygon = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<Polygon>().Subject;
        polygon.NumInteriorRings.Should().Be(1);
        polygon.Area.Should().BeApproximately(96, 1e-9);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CurveWithSeveralSegments_KeepsEveryLineStringSegment()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Curve srsName="EPSG:3857"><gml:segments>
              <gml:LineStringSegment><gml:posList>0 0 1 0</gml:posList></gml:LineStringSegment>
              <gml:LineStringSegment><gml:posList>1 0 1 1</gml:posList></gml:LineStringSegment>
            </gml:segments></gml:Curve>
            """));

        var line = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<LineString>().Subject;
        line.Coordinates.Select(static c => (c.X, c.Y)).Should().Equal((0d, 0d), (1d, 0d), (1d, 1d));
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CurveWithDisconnectedSegments_IsUnreadableNotBridged()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Curve srsName="EPSG:3857"><gml:segments>
              <gml:LineStringSegment><gml:posList>0 0 1 0</gml:posList></gml:LineStringSegment>
              <gml:LineStringSegment><gml:posList>5 5 6 5</gml:posList></gml:LineStringSegment>
            </gml:segments></gml:Curve>
            """));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("previous segment");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CurveWithArcSegment_IsUnreadableNotStraightened()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Curve srsName="EPSG:3857"><gml:segments>
              <gml:Arc><gml:posList>0 0 1 1 2 0</gml:posList></gml:Arc>
            </gml:segments></gml:Curve>
            """));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("Arc");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_SurfaceWithSeveralPatches_KeepsEveryPolygonPatch()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Surface srsName="EPSG:3857"><gml:patches>
              <gml:PolygonPatch>
                <gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior>
              </gml:PolygonPatch>
              <gml:PolygonPatch>
                <gml:exterior><gml:LinearRing><gml:posList>3 0 4 0 4 1 3 1 3 0</gml:posList></gml:LinearRing></gml:exterior>
              </gml:PolygonPatch>
            </gml:patches></gml:Surface>
            """));

        var surface = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<MultiPolygon>().Subject;
        surface.NumGeometries.Should().Be(2);
        surface.Area.Should().BeApproximately(2, 1e-9);
        surface.SRID.Should().Be(3857);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_SurfaceWithSelfIntersectingPatch_LeavesThePatchToTheValidityGate()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Surface srsName="EPSG:3857"><gml:patches>
              <gml:PolygonPatch>
                <gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior>
              </gml:PolygonPatch>
              <gml:PolygonPatch>
                <gml:exterior><gml:LinearRing><gml:posList>3 0 4 1 4 0 3 1 3 0</gml:posList></gml:LinearRing></gml:exterior>
              </gml:PolygonPatch>
            </gml:patches></gml:Surface>
            """));

        var surface = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<MultiPolygon>().Subject;
        surface.NumGeometries.Should().Be(2);
        surface.IsValid.Should().BeFalse();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CurveWithPosSegments_JoinsSegmentsEndToStart()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Curve srsName="EPSG:3857"><gml:segments>
              <gml:LineStringSegment><gml:pos>0 0</gml:pos><gml:pos>1 0</gml:pos></gml:LineStringSegment>
              <gml:LineStringSegment><gml:pos>1 0</gml:pos><gml:pos>1 1</gml:pos></gml:LineStringSegment>
            </gml:segments></gml:Curve>
            """));

        var line = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<LineString>().Subject;
        line.Coordinates.Select(static c => (c.X, c.Y)).Should().Equal((0d, 0d), (1d, 0d), (1d, 1d));
    }

    [UnitTest]
    public async Task ReadStreamingAsync_LineStringWithoutPositions_IsUnreadableNotStoredWithoutGeometry()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:LineString srsName="EPSG:3857"><gml:pointProperty/></gml:LineString>
            """));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_PolygonWithoutExterior_IsUnreadableNotStoredWithoutGeometry()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Polygon srsName="EPSG:3857"><gml:exterior><gml:Ring/></gml:exterior></gml:Polygon>
            """));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>();
    }

    private static string SingleGeometryFeature(string geometry) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:sf="http://example.com/sf">
          <wfs:member><sf:Parcel><sf:name>A</sf:name><sf:geometry>{geometry}</sf:geometry></sf:Parcel></wfs:member>
        </wfs:FeatureCollection>
        """;

    private static async Task<List<NetTopologySuite.Features.IFeature>> CollectAsync(string gml)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gml));
        var results = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            results.Add(feature);
        }

        return results;
    }
}
