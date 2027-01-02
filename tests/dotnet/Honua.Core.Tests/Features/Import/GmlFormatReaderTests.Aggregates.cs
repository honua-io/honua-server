// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class GmlFormatReaderTests
{
    [UnitTest]
    public async Task ReadStreamingAsync_CompositeSurfaceWithMultipleMembers_ReturnsMultiPolygonWithAllMembers()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:CompositeSurface srsName="EPSG:3857">
              <gml:surfaceMember>
                <gml:Polygon>
                  <gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Polygon>
              </gml:surfaceMember>
              <gml:surfaceMember>
                <gml:Polygon>
                  <gml:exterior><gml:LinearRing><gml:posList>2 0 3 0 3 1 2 1 2 0</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Polygon>
              </gml:surfaceMember>
              <gml:surfaceMember>
                <gml:Polygon>
                  <gml:exterior><gml:LinearRing><gml:posList>4 0 5 0 5 1 4 1 4 0</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Polygon>
              </gml:surfaceMember>
            </gml:CompositeSurface>
            """));

        var surface = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<MultiPolygon>().Subject;
        surface.NumGeometries.Should().Be(3);
        surface.Area.Should().BeApproximately(3, 1e-9);
        surface.SRID.Should().Be(3857);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CompositeCurveWithMultipleMembers_ReturnsMultiLineStringWithAllMembers()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:CompositeCurve srsName="EPSG:3857">
              <gml:curveMember>
                <gml:LineString><gml:posList>0 0 1 0</gml:posList></gml:LineString>
              </gml:curveMember>
              <gml:curveMember>
                <gml:Curve><gml:segments>
                  <gml:LineStringSegment><gml:posList>1 0 1 2</gml:posList></gml:LineStringSegment>
                </gml:segments></gml:Curve>
              </gml:curveMember>
            </gml:CompositeCurve>
            """));

        var curves = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<MultiLineString>().Subject;
        curves.NumGeometries.Should().Be(2);
        curves.Length.Should().BeApproximately(3, 1e-9);
        curves.SRID.Should().Be(3857);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_UnsupportedPolyhedralSurface_ReportsUnreadableNotLastPatch()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:PolyhedralSurface srsName="EPSG:3857">
              <gml:polygonPatches>
                <gml:PolygonPatch>
                  <gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior>
                </gml:PolygonPatch>
                <gml:PolygonPatch>
                  <gml:exterior><gml:LinearRing><gml:posList>2 0 3 0 3 1 2 1 2 0</gml:posList></gml:LinearRing></gml:exterior>
                </gml:PolygonPatch>
              </gml:polygonPatches>
            </gml:PolyhedralSurface>
            """));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("PolyhedralSurface");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_UnsupportedTin_ReportsUnreadableNotLastTriangle()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:Tin srsName="EPSG:3857">
              <gml:trianglePatches>
                <gml:Triangle>
                  <gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Triangle>
                <gml:Triangle>
                  <gml:exterior><gml:LinearRing><gml:posList>2 0 3 0 2 1 2 0</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Triangle>
              </gml:trianglePatches>
            </gml:Tin>
            """));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("Tin");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_UnsupportedSolidFollowedByValidFeature_ReportsFirstUnreadableAndImportsSecond()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:sf="http://example.com/sf">
              <wfs:member>
                <sf:Parcel>
                  <sf:name>SolidParcel</sf:name>
                  <sf:geometry>
                    <gml:Solid srsName="EPSG:3857">
                      <gml:exterior>
                        <gml:Shell>
                          <gml:surfaceMember>
                            <gml:Polygon>
                              <gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior>
                            </gml:Polygon>
                          </gml:surfaceMember>
                        </gml:Shell>
                      </gml:exterior>
                    </gml:Solid>
                  </sf:geometry>
                </sf:Parcel>
              </wfs:member>
              <wfs:member>
                <sf:Parcel>
                  <sf:name>PointParcel</sf:name>
                  <sf:geometry><gml:Point srsName="EPSG:3857"><gml:pos>5 6</gml:pos></gml:Point></sf:geometry>
                </sf:Parcel>
              </wfs:member>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("Solid");
        features[1].Attributes["name"].Should().Be("PointParcel");
        features[1].Geometry.Should().BeOfType<Point>().Which.X.Should().Be(5);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_UnsupportedAggregateInsideMultiGeometry_ReportsUnreadable()
    {
        var features = await CollectAsync(SingleGeometryFeature("""
            <gml:MultiGeometry srsName="EPSG:3857">
              <gml:geometryMember>
                <gml:Point><gml:pos>1 2</gml:pos></gml:Point>
              </gml:geometryMember>
              <gml:geometryMember>
                <gml:PolyhedralSurface>
                  <gml:polygonPatches>
                    <gml:PolygonPatch>
                      <gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior>
                    </gml:PolygonPatch>
                  </gml:polygonPatches>
                </gml:PolyhedralSurface>
              </gml:geometryMember>
            </gml:MultiGeometry>
            """));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("PolyhedralSurface");
    }
}
