// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class KmlFormatReaderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_StandaloneModelGeometry_ReportsUnreadableFeature()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>Tower</name>
                  <Model>
                    <Location>
                      <longitude>-157.8</longitude>
                      <latitude>21.3</latitude>
                      <altitude>0</altitude>
                    </Location>
                  </Model>
                </Placemark>
              </Document>
            </kml>
            """);

        var unreadable = features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>().Subject;
        unreadable.Reason.Should().Contain("Model geometry is not supported");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ModelInsideMultiGeometry_ReportsUnreadableFeature()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>Campus</name>
                  <MultiGeometry>
                    <Polygon>
                      <outerBoundaryIs>
                        <LinearRing>
                          <coordinates>-157.8,21.3 -157.7,21.3 -157.7,21.4 -157.8,21.4 -157.8,21.3</coordinates>
                        </LinearRing>
                      </outerBoundaryIs>
                    </Polygon>
                    <Model>
                      <Location>
                        <longitude>-157.75</longitude>
                        <latitude>21.35</latitude>
                      </Location>
                    </Model>
                  </MultiGeometry>
                </Placemark>
              </Document>
            </kml>
            """);

        var unreadable = features.Should().ContainSingle().Which.Should().BeOfType<UnreadableSourceFeature>().Subject;
        unreadable.Reason.Should().Contain("Model geometry is not supported");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ExtendedDataCollidingWithNameOrDescription_PreservesPlacemarkFields()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <name>Station 12</name>
                  <description>Main gauge</description>
                  <ExtendedData>
                    <Data name="name"><value>J. Alvarez</value></Data>
                    <SchemaData schemaUrl="#station">
                      <SimpleData name="description">Operator notes</SimpleData>
                    </SchemaData>
                  </ExtendedData>
                  <Point><coordinates>-157.8,21.3</coordinates></Point>
                </Placemark>
              </Document>
            </kml>
            """);

        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes["name"].Should().Be("Station 12");
        feature.Attributes["description"].Should().Be("Main gauge");
        feature.Attributes["extended_name"].Should().Be("J. Alvarez");
        feature.Attributes["extended_description"].Should().Be("Operator notes");
        feature.Should().BeOfType<KmlExtendedDataCollisionFeature>()
            .Which.RenamedExtendedData.Should().Equal(("name", "extended_name"), ("description", "extended_description"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ExtendedDataBeforePlacemarkName_MovesExtendedDataAndPreservesPlacemarkName()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Document>
                <Placemark>
                  <ExtendedData>
                    <Data name="name"><value>J. Alvarez</value></Data>
                  </ExtendedData>
                  <name>Station 12</name>
                  <Point><coordinates>-157.8,21.3</coordinates></Point>
                </Placemark>
              </Document>
            </kml>
            """);

        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes["name"].Should().Be("Station 12");
        feature.Attributes["extended_name"].Should().Be("J. Alvarez");
        feature.Should().BeOfType<KmlExtendedDataCollisionFeature>()
            .Which.RenamedExtendedData.Should().ContainSingle().Which.Should().Be(("name", "extended_name"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ExtendedDataNamedLikeARenamedField_KeepsBothValues()
    {
        var features = await ReadAllAsync("""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2">
              <Placemark>
                <name>Station 12</name>
                <ExtendedData>
                  <Data name="name"><value>J. Alvarez</value></Data>
                  <Data name="extended_name"><value>Long name</value></Data>
                </ExtendedData>
                <Point><coordinates>-157.8,21.3</coordinates></Point>
              </Placemark>
            </kml>
            """);

        var attributes = features.Should().ContainSingle().Subject.Attributes;
        attributes["name"].Should().Be("Station 12");
        attributes["extended_name"].Should().Be("J. Alvarez");
        attributes["extended_extended_name"].Should().Be("Long name");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadStreamingAsync_ManyExtendedDataFieldsNamedLikeThePlacemarkName_KeepsEveryValue()
    {
        const int repeats = 20_000;
        var data = string.Concat(Enumerable.Range(0, repeats).Select(static i => $"<Data name=\"name\"><value>v{i}</value></Data>"));

        var features = await ReadAllAsync($"""
            <kml xmlns="http://www.opengis.net/kml/2.2"><Placemark>
              <name>A</name><ExtendedData>{data}</ExtendedData>
              <Point><coordinates>1,2</coordinates></Point>
            </Placemark></kml>
            """).WaitAsync(TimeSpan.FromSeconds(60));

        var attributes = features.Should().ContainSingle().Subject.Attributes;
        attributes["extended_name"].Should().Be("v0");
        attributes[$"extended_name_{repeats}"].Should().Be($"v{repeats - 1}");
    }
}
