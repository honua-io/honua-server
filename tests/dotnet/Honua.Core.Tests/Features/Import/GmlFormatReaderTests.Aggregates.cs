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

    [UnitTest]
    public async Task ReadStreamingAsync_OrientableSurfaceTopLevel_PreservesBasePolygon()
    {
        var topLevel = await CollectAsync(SingleGeometryFeature("""
            <gml:OrientableSurface orientation="-" srsName="EPSG:3857">
              <gml:baseSurface>
                <gml:Polygon>
                  <gml:exterior><gml:LinearRing><gml:posList>0 0 2 0 2 2 0 2 0 0</gml:posList></gml:LinearRing></gml:exterior>
                </gml:Polygon>
              </gml:baseSurface>
            </gml:OrientableSurface>
            """));

        var polygon = topLevel.Should().ContainSingle().Which.Geometry.Should().BeOfType<Polygon>().Subject;
        polygon.Area.Should().BeApproximately(4, 1e-9);
        polygon.SRID.Should().Be(3857);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_OrientableSurfaceInsideMultiSurface_PreservesAllBasePolygons()
    {
        var multi = await CollectAsync(SingleGeometryFeature("""
            <gml:MultiSurface srsName="EPSG:3857">
              <gml:surfaceMember>
                <gml:OrientableSurface orientation="+">
                  <gml:baseSurface>
                    <gml:Polygon>
                      <gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior>
                    </gml:Polygon>
                  </gml:baseSurface>
                </gml:OrientableSurface>
              </gml:surfaceMember>
              <gml:surfaceMember>
                <gml:OrientableSurface orientation="-">
                  <gml:baseSurface>
                    <gml:Polygon>
                      <gml:exterior><gml:LinearRing><gml:posList>2 0 3 0 3 1 2 1 2 0</gml:posList></gml:LinearRing></gml:exterior>
                    </gml:Polygon>
                  </gml:baseSurface>
                </gml:OrientableSurface>
              </gml:surfaceMember>
            </gml:MultiSurface>
            """));

        var surface = multi.Should().ContainSingle().Which.Geometry.Should().BeOfType<MultiPolygon>().Subject;
        surface.NumGeometries.Should().Be(2);
        surface.Area.Should().BeApproximately(2, 1e-9);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_OrientableCurveTopLevelAndInsideMultiCurve_ReversesWhenNegative()
    {
        var topLevel = await CollectAsync(SingleGeometryFeature("""
            <gml:OrientableCurve orientation="-" srsName="EPSG:3857">
              <gml:baseCurve>
                <gml:LineString><gml:posList>0 0 1 2 3 4</gml:posList></gml:LineString>
              </gml:baseCurve>
            </gml:OrientableCurve>
            """));

        var line = topLevel.Should().ContainSingle().Which.Geometry.Should().BeOfType<LineString>().Subject;
        line.Coordinates.Select(static c => (c.X, c.Y)).Should().Equal((3d, 4d), (1d, 2d), (0d, 0d));
        line.SRID.Should().Be(3857);

        var multi = await CollectAsync(SingleGeometryFeature("""
            <gml:MultiCurve srsName="EPSG:3857">
              <gml:curveMember>
                <gml:OrientableCurve orientation="+">
                  <gml:baseCurve><gml:LineString><gml:posList>0 0 1 0</gml:posList></gml:LineString></gml:baseCurve>
                </gml:OrientableCurve>
              </gml:curveMember>
              <gml:curveMember>
                <gml:OrientableCurve orientation="-">
                  <gml:baseCurve><gml:LineString><gml:posList>2 0 3 0</gml:posList></gml:LineString></gml:baseCurve>
                </gml:OrientableCurve>
              </gml:curveMember>
            </gml:MultiCurve>
            """));

        var curves = multi.Should().ContainSingle().Which.Geometry.Should().BeOfType<MultiLineString>().Subject;
        curves.NumGeometries.Should().Be(2);
        curves.GetGeometryN(1).Coordinates.Select(static c => (c.X, c.Y)).Should().Equal((3d, 0d), (2d, 0d));
    }

    [UnitTest]
    public async Task ReadStreamingAsync_NestedCompositesAndUnsupportedMembers_PreservesOrReportsUnreadable()
    {
        var nestedSurface = await CollectAsync(SingleGeometryFeature("""
            <gml:MultiSurface srsName="EPSG:3857">
              <gml:surfaceMember>
                <gml:CompositeSurface>
                  <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
                  <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>2 0 3 0 3 1 2 1 2 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
                </gml:CompositeSurface>
              </gml:surfaceMember>
            </gml:MultiSurface>
            """));

        nestedSurface.Should().ContainSingle().Which.Geometry.Should().BeOfType<MultiPolygon>()
            .Which.NumGeometries.Should().Be(2);

        var nestedCurve = await CollectAsync(SingleGeometryFeature("""
            <gml:CompositeCurve srsName="EPSG:3857">
              <gml:curveMember>
                <gml:CompositeCurve>
                  <gml:curveMember><gml:LineString><gml:posList>0 0 1 0</gml:posList></gml:LineString></gml:curveMember>
                  <gml:curveMember><gml:LineString><gml:posList>1 0 2 0</gml:posList></gml:LineString></gml:curveMember>
                </gml:CompositeCurve>
              </gml:curveMember>
            </gml:CompositeCurve>
            """));

        nestedCurve.Should().ContainSingle().Which.Geometry.Should().BeOfType<MultiLineString>()
            .Which.NumGeometries.Should().Be(2);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_EmptyNestedComposites_ReportUnreadable()
    {
        var emptyNestedSurface = await CollectAsync(SingleGeometryFeature("""
            <gml:MultiSurface srsName="EPSG:3857">
              <gml:surfaceMember><gml:CompositeSurface/></gml:surfaceMember>
            </gml:MultiSurface>
            """));

        emptyNestedSurface.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("CompositeSurface");

        var emptyNestedCurve = await CollectAsync(SingleGeometryFeature("""
            <gml:MultiCurve srsName="EPSG:3857">
              <gml:curveMember><gml:CompositeCurve/></gml:curveMember>
            </gml:MultiCurve>
            """));

        emptyNestedCurve.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("CompositeCurve");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_UnsupportedNestedSurfaceMemberAndTopoSurface_ReportUnreadable()
    {
        var unsupportedSurfaceMember = await CollectAsync(SingleGeometryFeature("""
            <gml:MultiSurface srsName="EPSG:3857">
              <gml:surfaceMember>
                <gml:PolyhedralSurface>
                  <gml:polygonPatches>
                    <gml:PolygonPatch><gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior></gml:PolygonPatch>
                  </gml:polygonPatches>
                </gml:PolyhedralSurface>
              </gml:surfaceMember>
            </gml:MultiSurface>
            """));

        unsupportedSurfaceMember.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("PolyhedralSurface");

        var topoAggregate = await CollectAsync(SingleGeometryFeature("""
            <gml:TopoSurface srsName="EPSG:3857">
              <gml:directedFace>
                <gml:Face>
                  <gml:surfaceProperty>
                    <gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>0 0 1 0 1 1 0 1 0 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon>
                  </gml:surfaceProperty>
                </gml:Face>
              </gml:directedFace>
            </gml:TopoSurface>
            """));

        topoAggregate.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("TopoSurface");
    }
}
