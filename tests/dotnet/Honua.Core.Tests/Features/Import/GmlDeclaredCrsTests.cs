// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed class GmlDeclaredCrsTests
{
    private const string UrnWgs84 = "urn:ogc:def:crs:EPSG::4326";
    private const string HttpWgs84 = "http://www.opengis.net/def/crs/EPSG/0/4326";

    [UnitTheory]
    [InlineData(HttpWgs84, 4326)]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/3857", 3857)]
    public void ParseSrsNameToSrid_HttpDefinitionUri_ReturnsTheEpsgCode(string srsName, int expected)
        => GmlFormatReader.ParseSrsNameToSrid(srsName).Should().Be(expected);

    [UnitTheory]
    [InlineData("EPSG:4326")]
    [InlineData(UrnWgs84)]
    [InlineData(HttpWgs84)]
    public async Task InspectCoordinateSystemAsync_SrsNameOnlyOnTheGeometry_DetectsIt(string srsName)
    {
        await using var stream = Gml(envelopeSrsName: null, pointSrsName: srsName);

        var detected = await GmlFormatReader.InspectCoordinateSystemAsync(stream, CancellationToken.None);

        detected.DetectedSrid.Should().Be(4326);
    }

    [UnitTheory]
    [InlineData(UrnWgs84)]
    [InlineData(HttpWgs84)]
    public async Task ReadStreamingAsync_AuthorityCrsOnlyOnTheEnvelope_ReadsLatitudeFirst(string srsName)
    {
        await using var stream = Gml(envelopeSrsName: srsName, pointSrsName: null);

        var point = await ReadSinglePointAsync(stream);

        point.Should().Be((-157.8, 21.3));
    }

    [UnitTest]
    public async Task ReadStreamingAsync_AuthorityCrsOnTheEnvelopeAndThePoint_ReadsTheSameAxisOrder()
    {
        await using var stream = Gml(envelopeSrsName: UrnWgs84, pointSrsName: UrnWgs84);

        var point = await ReadSinglePointAsync(stream);

        point.Should().Be((-157.8, 21.3));
    }

    private static async Task<(double X, double Y)> ReadSinglePointAsync(Stream stream)
    {
        var points = new List<(double X, double Y)>();
        await foreach (var feature in GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            points.Add((feature.Geometry!.Coordinate.X, feature.Geometry.Coordinate.Y));
        }

        return points.Should().ContainSingle().Subject;
    }

    private static MemoryStream Gml(string? envelopeSrsName, string? pointSrsName)
    {
        var envelope = envelopeSrsName is null
            ? string.Empty
            : $"""<gml:boundedBy><gml:Envelope srsName="{envelopeSrsName}"><gml:lowerCorner>21.3 -157.8</gml:lowerCorner><gml:upperCorner>21.3 -157.8</gml:upperCorner></gml:Envelope></gml:boundedBy>""";
        var pointSrs = pointSrsName is null ? string.Empty : $" srsName=\"{pointSrsName}\"";
        var gml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs" xmlns:gml="http://www.opengis.net/gml" xmlns:sf="http://example.com/sf">
              {envelope}
              <gml:featureMember><sf:Site><sf:name>Honolulu</sf:name><sf:geometry><gml:Point{pointSrs}><gml:pos>21.3 -157.8</gml:pos></gml:Point></sf:geometry></sf:Site></gml:featureMember>
            </wfs:FeatureCollection>
            """;
        return new MemoryStream(Encoding.UTF8.GetBytes(gml));
    }
}
