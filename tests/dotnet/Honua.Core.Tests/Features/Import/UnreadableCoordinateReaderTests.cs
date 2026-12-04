// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed class UnreadableCoordinateReaderTests
{
    private const string GpxHead = """<?xml version="1.0"?><gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1">""";
    private const string KmlHead = """<?xml version="1.0"?><kml xmlns="http://www.opengis.net/kml/2.2"><Document>""";
    private const string GmlHead = """<?xml version="1.0"?><ogr:FeatureCollection xmlns:gml="http://www.opengis.net/gml" xmlns:ogr="http://ogr.maptools.org/">""";

    [UnitTest]
    public async Task GpxReadStreamingAsync_WaypointsWithBadLatLon_ReportsEachAsUnreadableWithItsIndex()
    {
        var features = await ReadAsync(GpxFormatReader.ReadStreamingAsync, GpxHead
            + """<wpt lon="-157.8"><name>nolat</name></wpt><wpt lat="abc" lon="def"><name>text</name></wpt>"""
            + """<wpt lat="21,3" lon="-157,8"><name>comma</name></wpt><wpt lat="21.3" lon="-157.8"><name>ok</name></wpt></gpx>""");

        features.Should().HaveCount(4);
        features.Take(3).Should().AllBeOfType<UnreadableSourceFeature>();
        features.Take(3).Cast<UnreadableSourceFeature>().Select(feature => feature.FeatureIndex).Should().Equal(0, 1, 2);
        features[3].Attributes["name"].Should().Be("ok");
    }

    [UnitTest]
    public async Task GpxReadStreamingAsync_TrackWithoutPointsOrWithABadPoint_IsUnreadableNotDropped()
    {
        var features = await ReadAsync(GpxFormatReader.ReadStreamingAsync, GpxHead
            + """<trk><name>empty</name><trkseg></trkseg></trk>"""
            + """<trk><name>bad</name><trkseg><trkpt lat="21.3" lon="-157.8"/><trkpt lat="x" lon="-157.9"/></trkseg></trk></gpx>""");

        features.Should().HaveCount(2).And.AllBeOfType<UnreadableSourceFeature>();
    }

    [UnitTest]
    public async Task KmlReadStreamingAsync_SpacesAfterCommas_ReadsEveryVertex()
    {
        var features = await ReadAsync(KmlFormatReader.ReadStreamingAsync, KmlHead
            + "<Placemark><name>line</name><LineString><coordinates>-157.8, 21.3, 0 -157.9, 21.4, 0</coordinates></LineString></Placemark>"
            + "</Document></kml>");

        var line = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<LineString>().Subject;
        line.Coordinates.Select(c => (c.X, c.Y)).Should().Equal((-157.8, 21.3), (-157.9, 21.4));
    }

    [UnitTest]
    public async Task KmlReadStreamingAsync_UnparseableCoordinates_ReportsThePlacemarkAsUnreadable()
    {
        var features = await ReadAsync(KmlFormatReader.ReadStreamingAsync, KmlHead
            + "<Placemark><name>ok</name><Point><coordinates>-157.8,21.3</coordinates></Point></Placemark>"
            + "<Placemark><name>bad</name><LineString><coordinates>-157.8,abc -157.9,21.4</coordinates></LineString></Placemark>"
            + "</Document></kml>");

        features.Should().HaveCount(2);
        features[1].Should().BeOfType<UnreadableSourceFeature>().Which.FeatureIndex.Should().Be(1);
    }

    [UnitTest]
    public async Task GmlReadStreamingAsync_Gml2CoordinatesPoint_ReadsThePoint()
    {
        var features = await ReadAsync(GmlFormatReader.ReadStreamingAsync, GmlHead
            + """<gml:featureMember><ogr:places fid="1"><ogr:name>A</ogr:name><ogr:geometryProperty>"""
            + """<gml:Point srsName="EPSG:4326"><gml:coordinates>-157.8,21.3</gml:coordinates></gml:Point>"""
            + "</ogr:geometryProperty></ogr:places></gml:featureMember></ogr:FeatureCollection>");

        var point = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<Point>().Subject;
        (point.X, point.Y).Should().Be((-157.8, 21.3));
    }

    [UnitTest]
    public async Task GmlReadStreamingAsync_UnreadablePosition_ReportsTheFeatureAndReadsTheNext()
    {
        var features = await ReadAsync(GmlFormatReader.ReadStreamingAsync, GmlHead
            + """<gml:featureMember><ogr:places fid="1"><ogr:name>A</ogr:name><ogr:geometryProperty>"""
            + "<gml:Point><gml:pos>abc def</gml:pos></gml:Point></ogr:geometryProperty></ogr:places></gml:featureMember>"
            + """<gml:featureMember><ogr:places fid="2"><ogr:name>B</ogr:name><ogr:geometryProperty>"""
            + "<gml:Point><gml:pos>-157.8 21.3</gml:pos></gml:Point></ogr:geometryProperty></ogr:places></gml:featureMember>"
            + "</ogr:FeatureCollection>");

        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>().Which.FeatureIndex.Should().Be(0);
        features[1].Attributes["name"].Should().Be("B");
        features[1].Geometry.Should().BeOfType<Point>();
    }

    [UnitTest]
    public async Task GpxReadStreamingAsync_ForeignNamespacePointName_IsIgnored()
    {
        var features = await ReadAsync(GpxFormatReader.ReadStreamingAsync, GpxHead
            + """<trk><name>ext</name><extensions><x:trkpt xmlns:x="urn:example"/></extensions>"""
            + """<trkseg><trkpt lat="21.3" lon="-157.8"/><trkpt lat="21.4" lon="-157.9"/></trkseg></trk></gpx>""");

        features.Should().ContainSingle().Which.Geometry.Should().BeOfType<LineString>();
    }

    [UnitTest]
    public async Task GpxReadStreamingAsync_BadTrackElevation_ReportsTheTrackAndReadsTheNext()
    {
        var features = await ReadAsync(GpxFormatReader.ReadStreamingAsync, GpxHead
            + """<trk><name>ele</name><trkseg><trkpt lat="21.3" lon="-157.8"><ele>high</ele></trkpt></trkseg></trk>"""
            + """<wpt lat="21.3" lon="-157.8"><name>after</name></wpt></gpx>""");

        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("elevation");
        features[1].Attributes["name"].Should().Be("after");
    }

    [UnitTest]
    public async Task KmlReadStreamingAsync_SelfClosingPoint_IsUnreadableAndTheNextPlacemarkKeepsItsGeometry()
    {
        var features = await ReadAsync(KmlFormatReader.ReadStreamingAsync, KmlHead
            + "<Placemark><name>empty</name><Point/></Placemark>"
            + "<Placemark><name>next</name><Point><coordinates>-157.8,21.3</coordinates></Point></Placemark>"
            + "</Document></kml>");

        AssertFirstUnreadableAndSecondNamed(features, "next");
    }

    [UnitTest]
    public async Task GmlReadStreamingAsync_SelfClosingPoint_IsUnreadableAndTheNextFeatureKeepsItsGeometry()
    {
        var features = await ReadAsync(GmlFormatReader.ReadStreamingAsync, GmlHead
            + """<gml:featureMember><ogr:places fid="1"><ogr:name>A</ogr:name><ogr:geometryProperty>"""
            + "<gml:Point/></ogr:geometryProperty></ogr:places></gml:featureMember>"
            + """<gml:featureMember><ogr:places fid="2"><ogr:name>B</ogr:name><ogr:geometryProperty>"""
            + "<gml:Point><gml:pos>-157.8 21.3</gml:pos></gml:Point></ogr:geometryProperty></ogr:places></gml:featureMember>"
            + "</ogr:FeatureCollection>");

        AssertFirstUnreadableAndSecondNamed(features, "B");
    }

    [UnitTest]
    public async Task KmlReadStreamingAsync_PolygonRingOfThreePoints_IsUnreadableWithAReason()
    {
        var features = await ReadAsync(KmlFormatReader.ReadStreamingAsync, KmlHead
            + "<Placemark><name>three</name><Polygon><outerBoundaryIs><LinearRing><coordinates>-157.9,21.3 -157.8,21.3 -157.9,21.3"
            + "</coordinates></LinearRing></outerBoundaryIs></Polygon></Placemark></Document></kml>");

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>()
            .Which.Reason.Should().Contain("fewer than 4 coordinates");
    }

    private static void AssertFirstUnreadableAndSecondNamed(List<IFeature> features, string secondName)
    {
        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>();
        features[1].Attributes["name"].Should().Be(secondName);
        features[1].Geometry.Should().BeOfType<Point>();
    }

    private static async Task<List<IFeature>> ReadAsync(
        Func<Stream, CancellationToken, IAsyncEnumerable<IFeature>> reader,
        string document)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(document));
        var features = new List<IFeature>();
        await foreach (var feature in reader(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }
}
