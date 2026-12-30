// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class GmlFormatReaderTests
{
    [UnitTest]
    public async Task ReadStreamingAsync_FeatureBoundedByBeforeProperty_PreservesFollowingAttribute()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:app="http://example.com/app">
              <wfs:member>
                <app:Road>
                  <gml:boundedBy>
                    <gml:Envelope srsName="EPSG:4326">
                      <gml:lowerCorner>19.7 -155.1</gml:lowerCorner>
                      <gml:upperCorner>19.7 -155.1</gml:upperCorner>
                    </gml:Envelope>
                  </gml:boundedBy>
                  <app:name>Main St</app:name>
                  <app:geom><gml:Point srsName="EPSG:4326"><gml:pos>-155.1 19.7</gml:pos></gml:Point></app:geom>
                </app:Road>
              </wfs:member>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes.Exists("name").Should().BeTrue();
        feature.Attributes["name"].Should().Be("Main St");
        var point = feature.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-155.1, 1e-9);
        point.Y.Should().BeApproximately(19.7, 1e-9);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_FeatureBoundedByAsLastChild_PreservesFollowingFeature()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:app="http://example.com/app">
              <gml:featureMembers>
                <app:Road>
                  <app:name>First Rd</app:name>
                  <app:geom><gml:Point srsName="EPSG:4326"><gml:pos>-155.1 19.7</gml:pos></gml:Point></app:geom>
                  <gml:boundedBy>
                    <gml:Envelope srsName="EPSG:4326">
                      <gml:lowerCorner>19.7 -155.1</gml:lowerCorner>
                      <gml:upperCorner>19.7 -155.1</gml:upperCorner>
                    </gml:Envelope>
                  </gml:boundedBy>
                </app:Road>
                <app:Road>
                  <app:name>Second Rd</app:name>
                  <app:geom><gml:Point srsName="EPSG:4326"><gml:pos>-157.8 21.3</gml:pos></gml:Point></app:geom>
                </app:Road>
              </gml:featureMembers>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        features.Should().HaveCount(2);
        features[0].Attributes["name"].Should().Be("First Rd");
        features[0].Geometry.Should().BeOfType<Point>().Which.X.Should().BeApproximately(-155.1, 1e-9);
        features[1].Attributes["name"].Should().Be("Second Rd");
        features[1].Geometry.Should().BeOfType<Point>().Which.X.Should().BeApproximately(-157.8, 1e-9);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_BoundedByInsideFeatureMembers_PreservesFirstFeature()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:app="http://example.com/app">
              <gml:featureMembers>
                <gml:boundedBy>
                  <gml:Envelope srsName="EPSG:4326">
                    <gml:lowerCorner>19.7 -155.1</gml:lowerCorner>
                    <gml:upperCorner>19.7 -155.1</gml:upperCorner>
                  </gml:Envelope>
                </gml:boundedBy>
                <app:Road>
                  <app:name>Harbor Rd</app:name>
                  <app:geom><gml:Point srsName="EPSG:4326"><gml:pos>-155.1 19.7</gml:pos></gml:Point></app:geom>
                </app:Road>
              </gml:featureMembers>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes.Exists("name").Should().BeTrue();
        feature.Attributes["name"].Should().Be("Harbor Rd");
        var point = feature.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(-155.1, 1e-9);
        point.Y.Should().BeApproximately(19.7, 1e-9);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_SelfClosingBoundedByBeforeProperty_PreservesFollowingAttribute()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:app="http://example.com/app">
              <wfs:member>
                <app:Road>
                  <gml:boundedBy />
                  <app:name>Canal St</app:name>
                  <app:geom><gml:Point srsName="EPSG:4326"><gml:pos>-155.1 19.7</gml:pos></gml:Point></app:geom>
                </app:Road>
              </wfs:member>
            </wfs:FeatureCollection>
            """;

        var features = await CollectAsync(gml);

        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes.Exists("name").Should().BeTrue();
        feature.Attributes["name"].Should().Be("Canal St");
        feature.Geometry.Should().BeOfType<Point>();
    }
}
