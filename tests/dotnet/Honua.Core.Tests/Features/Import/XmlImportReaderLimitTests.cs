// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;

namespace Honua.Core.Tests.Features.Import;

public sealed class XmlImportReaderLimitTests
{
    private const int VertexLimit = 100_000;

    [UnitTest]
    public async Task ReadStreamingAsync_KmlPlacemarkOverVertexLimit_IsUnreadable()
    {
        const int lines = 11;
        var line = $"<LineString><coordinates>{string.Join(' ', Enumerable.Repeat("1,2", 10_000))}</coordinates></LineString>";
        using var stream = Utf8(Kml($"<MultiGeometry>{string.Concat(Enumerable.Repeat(line, lines))}</MultiGeometry>") );

        var feature = (await CollectAsync(KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("100,000");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_LargeKmlPlacemark_KeepsEveryVertex()
    {
        const int lines = 9;
        var line = $"<LineString><coordinates>{string.Join(' ', Enumerable.Repeat("1,2", 10_000))}</coordinates></LineString>";
        using var stream = Utf8(Kml($"<MultiGeometry>{string.Concat(Enumerable.Repeat(line, lines))}</MultiGeometry>"));

        var feature = (await CollectAsync(KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Geometry!.NumPoints.Should().Be(90_000);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GmlFeatureOverVertexLimit_IsUnreadable()
    {
        using var stream = Utf8(Gml(lines: 11));

        var feature = (await CollectAsync(GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("100,000");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_LargeGmlFeature_KeepsEveryVertex()
    {
        using var stream = Utf8(Gml(lines: 9));

        var feature = (await CollectAsync(GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Geometry!.NumPoints.Should().Be(90_000);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_KmlCoordinateListOverVertexLimit_IsUnreadableAndTheRestIsRead()
    {
        const string placemark = "<Placemark><LineString><coordinates>{0}</coordinates></LineString></Placemark>";
        using var stream = Utf8("<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Document>"
            + string.Format(CultureInfo.InvariantCulture, placemark, Repeated("1,2", VertexLimit + 1))
            + string.Format(CultureInfo.InvariantCulture, placemark, Repeated("1,2", VertexLimit))
            + "</Document></kml>");

        var features = await CollectAsync(KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None));

        AssertFirstIsOverVertexLimit(features);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GmlFeatureWithTwoGeometriesWithinVertexLimit_KeepsTheLast()
    {
        const string property = "<{0}><gml:LineString srsName=\"EPSG:3857\"><gml:posList>{1}</gml:posList></gml:LineString></{0}>";
        using var stream = Utf8("<gml:FeatureCollection xmlns:gml=\"http://www.opengis.net/gml\"><gml:featureMember><road>"
            + string.Format(CultureInfo.InvariantCulture, property, "centerline", Repeated("1 2", 60_000))
            + string.Format(CultureInfo.InvariantCulture, property, "edge", Repeated("1 2", 60_001))
            + "</road></gml:featureMember></gml:FeatureCollection>");

        var feature = (await CollectAsync(GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Geometry.Should().NotBeNull();
        feature.Geometry!.NumPoints.Should().Be(60_001);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_KmlPlacemarkWithTwoGeometriesWithinVertexLimit_KeepsTheLast()
    {
        const string line = "<LineString><coordinates>{0}</coordinates></LineString>";
        using var stream = Utf8(Kml(
            string.Format(CultureInfo.InvariantCulture, line, Repeated("1,2", 60_000))
            + string.Format(CultureInfo.InvariantCulture, line, Repeated("1,2", 60_001))));

        var feature = (await CollectAsync(KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Geometry.Should().NotBeNull();
        feature.Geometry!.NumPoints.Should().Be(60_001);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CoordinateListOverTextLimit_IsUnreadableAndTheRestIsRead()
    {
        const int positions = 5_000_000;
        using var stream = Utf8(GmlLines("posList", Repeated("1 2", positions), Repeated("1 2", 3)));

        var features = await CollectAsync(GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None));

        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("16,777,216 characters");
        features[1].Geometry!.NumPoints.Should().Be(3);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_XmlPolygonOverRingLimit_IsUnreadable()
    {
        const string ring = "0,0 0,1 1,1 0,0";
        var inner = string.Concat(Enumerable.Repeat($"<innerBoundaryIs><LinearRing><coordinates>{ring}</coordinates></LinearRing></innerBoundaryIs>", 1_000));
        var polygon = $"<Polygon><outerBoundaryIs><LinearRing><coordinates>{ring}</coordinates></LinearRing></outerBoundaryIs>{inner}</Polygon>";
        using var kml = Utf8(Kml(polygon));
        using var gml = Utf8($"<FeatureCollection xmlns=\"http://www.opengis.net/gml\"><featureMember><road><geometry>{polygon}</geometry></road></featureMember></FeatureCollection>");

        var features = await CollectAsync(KmlFormatReader.ReadStreamingAsync(kml, CancellationToken.None));
        features.AddRange(await CollectAsync(GmlFormatReader.ReadStreamingAsync(gml, CancellationToken.None)));

        features.Should().HaveCount(2).And.AllBeOfType<UnreadableSourceFeature>();
        features.Cast<UnreadableSourceFeature>().Should().OnlyContain(feature => feature.Reason.Contains("more rings than the import limit (1,000)"));
    }

    [UnitTheory]
    [InlineData("posList", "1 2")]
    [InlineData("coordinates", "1,2")]
    public async Task ReadStreamingAsync_GmlCoordinateListOverVertexLimit_IsUnreadableAndTheRestIsRead(string element, string position)
    {
        using var stream = Utf8(GmlLines(element, Repeated(position, VertexLimit + 1), Repeated(position, VertexLimit)));

        var features = await CollectAsync(GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None));

        AssertFirstIsOverVertexLimit(features);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CoordinateListWithinConfiguredVertexLimit_IsRead()
    {
        const int vertices = VertexLimit + 50_000;
        var limits = new ImportLimits { MaxVertices = vertices };
        using var kml = Utf8(Kml($"<LineString><coordinates>{Repeated("1,2", vertices)}</coordinates></LineString>"));
        using var gml = Utf8(GmlLines("posList", Repeated("1 2", vertices)));

        var features = await CollectAsync(KmlFormatReader.ReadStreamingAsync(kml, limits, CancellationToken.None));
        features.AddRange(await CollectAsync(GmlFormatReader.ReadStreamingAsync(gml, limits, CancellationToken.None)));

        features.Should().HaveCount(2).And.OnlyContain(feature => feature.Geometry!.NumPoints == vertices);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GpxTrackOverVertexLimit_IsUnreadable()
    {
        using var stream = Utf8(Gpx(points: VertexLimit + 1));

        var feature = (await CollectAsync(GpxFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("100,000");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GpxTrackAtVertexLimit_IsRead()
    {
        using var stream = Utf8(Gpx(points: VertexLimit));

        var feature = (await CollectAsync(GpxFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Geometry!.NumPoints.Should().Be(VertexLimit);
    }

    private static string Kml(string geometry)
        => $"<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Document><Placemark><name>a</name>{geometry}</Placemark></Document></kml>";

    private static string Gml(int lines)
    {
        var line = $"<gml:lineStringMember><gml:LineString><gml:posList>{string.Join(' ', Enumerable.Repeat("1 2", 10_000))}</gml:posList></gml:LineString></gml:lineStringMember>";
        return "<gml:FeatureCollection xmlns:gml=\"http://www.opengis.net/gml\"><gml:featureMember><road><geometry><gml:MultiLineString srsName=\"EPSG:3857\">"
            + string.Concat(Enumerable.Repeat(line, lines))
            + "</gml:MultiLineString></geometry></road></gml:featureMember></gml:FeatureCollection>";
    }

    private static string GmlLines(string element, params string[] coordinateLists)
        => "<gml:FeatureCollection xmlns:gml=\"http://www.opengis.net/gml\">"
            + string.Concat(coordinateLists.Select(coordinates =>
                $"<gml:featureMember><road><geometry><gml:LineString srsName=\"EPSG:3857\"><gml:{element}>{coordinates}</gml:{element}></gml:LineString></geometry></road></gml:featureMember>"))
            + "</gml:FeatureCollection>";

    private static string Repeated(string position, int count) => string.Join(' ', Enumerable.Repeat(position, count));

    private static void AssertFirstIsOverVertexLimit(List<IFeature> features)
    {
        features.Should().HaveCount(2);
        features[0].Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("more vertices than the import limit (100,000)");
        features[1].Geometry!.NumPoints.Should().Be(VertexLimit);
    }

    private static string Gpx(int points)
        => "<gpx xmlns=\"http://www.topografix.com/GPX/1/1\" version=\"1.1\"><trk><trkseg>"
            + string.Concat(Enumerable.Repeat("<trkpt lat=\"1\" lon=\"2\"/>", points))
            + "</trkseg></trk></gpx>";

    private static MemoryStream Utf8(string text) => new(Encoding.UTF8.GetBytes(text));

    private static async Task<List<IFeature>> CollectAsync(IAsyncEnumerable<IFeature> source)
    {
        var features = new List<IFeature>();
        await foreach (var feature in source)
        {
            features.Add(feature);
        }

        return features;
    }
}
