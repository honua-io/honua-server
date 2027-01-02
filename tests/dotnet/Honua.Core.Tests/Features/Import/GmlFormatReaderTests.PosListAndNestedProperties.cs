// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class GmlFormatReaderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_EvenLengthPosListWithoutSrsDimensionOrCrs_ReportsUnreadableGeometry()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs/2.0"
              xmlns:gml="http://www.opengis.net/gml/3.2"
              xmlns:sf="http://example.com/sf">
              <wfs:member>
                <sf:Track>
                  <sf:geom>
                    <gml:LineString>
                      <gml:posList>10 20 5 11 21 6</gml:posList>
                    </gml:LineString>
                  </sf:geom>
                </sf:Track>
              </wfs:member>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_EvenLengthPosListWithoutSrsDimensionWith3DCrs_Parses3DVertices()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs/2.0"
              xmlns:gml="http://www.opengis.net/gml/3.2"
              xmlns:sf="http://example.com/sf">
              <wfs:member>
                <sf:Track>
                  <sf:geom>
                    <gml:LineString srsName="EPSG:4979">
                      <gml:posList>10 20 5 11 21 6</gml:posList>
                    </gml:LineString>
                  </sf:geom>
                </sf:Track>
              </wfs:member>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var line = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<LineString>().Subject;
        line.NumPoints.Should().Be(2);
        line.Coordinates.Select(static c => (c.X, c.Y, c.Z)).Should().Equal((10d, 20d, 5d), (11d, 21d, 6d));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_NestedPropertyElements_PreservesChildStructureAsJson()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection
              xmlns:wfs="http://www.opengis.net/wfs/2.0"
              xmlns:gml="http://www.opengis.net/gml/3.2"
              xmlns:app="http://example.com/app">
              <wfs:member>
                <app:Parcel>
                  <app:address>
                    <app:street>Main St</app:street>
                    <app:city>Hilo</app:city>
                  </app:address>
                  <app:geom>
                    <gml:Point srsName="EPSG:4326"><gml:pos>-155.09 19.72</gml:pos></gml:Point>
                  </app:geom>
                </app:Parcel>
              </wfs:member>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var feature = features.Should().ContainSingle().Subject;
        var address = feature.Attributes["address"].Should().BeOfType<JsonElement>().Subject;
        address.GetProperty("street").GetString().Should().Be("Main St");
        address.GetProperty("city").GetString().Should().Be("Hilo");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("EPSG:4939")]
    [InlineData("EPSG:6697")]
    [InlineData("EPSG:7423")]
    public async Task ReadStreamingAsync_EvenLengthPosListInAnyThreeDimensionalCrs_ReadsHeights(string srsName)
    {
        var features = await CollectAsync(SingleGeometryFeature(
            $"""<gml:LineString srsName="{srsName}"><gml:posList>10 20 5 11 21 6</gml:posList></gml:LineString>"""));

        features.Should().ContainSingle().Which.Geometry.Coordinates.Select(static c => c.Z).Should().Equal(5d, 6d);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_EvenLengthPosListInACrsOfUnknownDimension_ReportsUnreadableGeometry()
    {
        var features = await CollectAsync(SingleGeometryFeature(
            """<gml:LineString srsName="EPSG:998997"><gml:posList>10 20 5 11 21 6</gml:posList></gml:LineString>"""));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(4326, 3)]
    [InlineData(4979, 2)]
    public async Task ReadStreamingAsync_EvenLengthPosListWithoutSrsName_TakesTheDimensionOfTheStatedCrs(
        int statedSrid, int expectedPoints)
    {
        var gml = SingleGeometryFeature("<gml:LineString><gml:posList>10 20 5 11 21 6</gml:posList></gml:LineString>");

        var features = await CollectAsync(gml, new GmlReadOptions(ImportLimits.Default, statedSrid));

        var line = features.Should().ContainSingle().Which.Geometry.Should().BeOfType<LineString>().Subject;
        line.NumPoints.Should().Be(expectedPoints);
        line.Coordinate.X.Should().Be(10);
        line.SRID.Should().BeLessThanOrEqualTo(0);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""<gml:MultiSurface><gml:surfaceMember href="#p1"/></gml:MultiSurface>""")]
    [InlineData("<gml:MultiSurface></gml:MultiSurface>")]
    [InlineData("<gml:MultiCurve></gml:MultiCurve>")]
    [InlineData("<gml:MultiPoint></gml:MultiPoint>")]
    [InlineData("<gml:MultiGeometry></gml:MultiGeometry>")]
    [InlineData("<gml:MultiGeometry/>")]
    public async Task ReadStreamingAsync_MultiGeometryWithoutMembers_FailsOnlyItsOwnFeature(string geometry)
    {
        var gml = $"""
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:sf="http://example.com/sf">
              <wfs:member><sf:Parcel><sf:geometry>{geometry}</sf:geometry></sf:Parcel></wfs:member>
              <wfs:member><sf:Parcel>{geometry}</sf:Parcel></wfs:member>
              <wfs:member><sf:Parcel><sf:name>B</sf:name><sf:geometry><gml:Point srsName="EPSG:3857"><gml:pos>1 2</gml:pos></gml:Point></sf:geometry></sf:Parcel></wfs:member>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().HaveCount(3);
        features.Take(2).Should().AllBeOfType<UnreadableSourceFeature>();
        features[2].Attributes["name"].Should().Be("B");
        features[2].Geometry.Should().BeOfType<Point>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_LoneValueInsideGmlElements_StaysText()
    {
        var feature = (await CollectAsync(FeatureWithProperty(
            "<sf:when><gml:TimeInstant><gml:timePosition>2020-01-01</gml:timePosition></gml:TimeInstant></sf:when>")))
            .Should().ContainSingle().Subject;

        feature.Attributes["when"].Should().Be("2020-01-01");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_SeveralValuesInsideAGmlElement_KeepTheirNames()
    {
        var feature = (await CollectAsync(FeatureWithProperty(
            "<sf:when><gml:TimePeriod><gml:beginPosition>2020</gml:beginPosition><gml:endPosition>2021</gml:endPosition></gml:TimePeriod></sf:when>")))
            .Should().ContainSingle().Subject;

        var period = feature.Attributes["when"].Should().BeOfType<JsonElement>().Subject.GetProperty("TimePeriod");
        period.GetProperty("beginPosition").GetString().Should().Be("2020");
        period.GetProperty("endPosition").GetString().Should().Be("2021");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_PropertyNestedTooDeeplyForJson_FailsOnlyItsOwnFeature()
    {
        const int levels = 40;
        var nested = string.Concat(Enumerable.Repeat("<sf:a>1</sf:a><sf:a>", levels)) + "1"
            + string.Concat(Enumerable.Repeat("</sf:a>", levels));

        var features = await CollectAsync(FeatureWithProperty($"<sf:deep>{nested}</sf:deep>"));

        features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>();
    }

    private static string FeatureWithProperty(string property) => $"""
        <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:sf="http://example.com/sf">
          <wfs:member><sf:Parcel>{property}</sf:Parcel></wfs:member>
        </wfs:FeatureCollection>
        """;

    private static async Task<List<NetTopologySuite.Features.IFeature>> CollectAsync(string gml, GmlReadOptions options)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gml));
        var features = new List<NetTopologySuite.Features.IFeature>();
        await foreach (var feature in GmlFormatReader.ReadStreamingAsync(stream, options, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }
}
