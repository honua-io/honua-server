// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FileImport.Services;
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
}
