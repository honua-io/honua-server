// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;

namespace Honua.Core.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class KmlFormatReaderMalformedXmlTests
{
    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("<name>Smith & Sons</name>", 9)]
    [InlineData("<description>a&nbsp;b</description>", 9)]
    [InlineData("<name>Open<name></Placemark>", 9)]
    public async Task ReadStreamingAsync_MalformedXmlMidDocument_FailsWithLineInsteadOfTruncating(
        string brokenElement,
        int expectedLine)
    {
        var kml = string.Join('\n',
            """<?xml version="1.0" encoding="UTF-8"?>""",
            """<kml xmlns="http://www.opengis.net/kml/2.2"><Document>""",
            "<Placemark><name>First</name><Point><coordinates>-157.8,21.3</coordinates></Point></Placemark>",
            "<Placemark><name>Second</name><Point><coordinates>-157.7,21.4</coordinates></Point></Placemark>",
            "<Placemark><name>Third</name><Point><coordinates>-157.6,21.5</coordinates></Point></Placemark>",
            "<Placemark><name>Fourth</name><Point><coordinates>-157.5,21.6</coordinates></Point></Placemark>",
            "<Placemark><name>Fifth</name><Point><coordinates>-157.4,21.7</coordinates></Point></Placemark>",
            "<Placemark>",
            brokenElement,
            "<Point><coordinates>-157.3,21.8</coordinates></Point></Placemark>",
            "<Placemark><name>Seventh</name><Point><coordinates>-157.2,21.9</coordinates></Point></Placemark>",
            "</Document></kml>");

        var act = () => ReadAllAsync(kml);

        (await act.Should().ThrowAsync<InvalidDataException>())
            .WithMessage($"*line {expectedLine}, position *");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_TruncatedDocument_FailsWithLine()
    {
        const string kml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2"><Document>
            <Placemark><name>First</name><Point><coordinates>-157.8,21.3</coordinates></Point></Placemark>
            <Placemark><name>Sec
            """;

        var act = () => ReadAllAsync(kml);

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*line *, position *");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_MarkupInsideDescription_KeepsThePlacemarkAndItsMarkup()
    {
        const string kml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2"><Document>
            <Placemark><name>First</name><Point><coordinates>-157.8,21.3</coordinates></Point></Placemark>
            <Placemark><name>Second</name><description>Open <b>daily</b> &amp; late<![CDATA[ <i>raw</i>]]></description><Point><coordinates>-157.7,21.4</coordinates></Point></Placemark>
            <Placemark><name>Third</name><Point><coordinates>-157.6,21.5</coordinates></Point></Placemark>
            </Document></kml>
            """;

        var features = await ReadAllAsync(kml);

        features.Select(feature => feature.Attributes["name"]).Should().Equal("First", "Second", "Third");
        features[1].Attributes["description"].Should().Be("Open <b>daily</b> &amp; late &lt;i&gt;raw&lt;/i&gt;");
        features[1].Geometry.Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_MarkupInsideDataValue_KeepsThePlacemark()
    {
        const string kml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2"><Document>
            <Placemark><name>Only</name><ExtendedData><Data name="hours"><value><b>9</b>-5 &amp; weekends</value></Data></ExtendedData><Point><coordinates>-157.8,21.3</coordinates></Point></Placemark>
            </Document></kml>
            """;

        var features = await ReadAllAsync(kml);

        features.Should().ContainSingle().Which.Attributes["hours"].Should().Be("<b>9</b>-5 &amp; weekends");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_PlainTextWithEntities_ReturnsDecodedText()
    {
        const string kml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2"><Document>
            <Placemark><name>Smith &amp; Sons &lt;east&gt;</name><Point><coordinates>-157.8,21.3</coordinates></Point></Placemark>
            </Document></kml>
            """;

        var features = await ReadAllAsync(kml);

        features.Should().ContainSingle().Which.Attributes["name"].Should().Be("Smith & Sons <east>");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_WhitespaceBetweenInlineElements_IsKept()
    {
        const string kml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2"><Document>
            <Placemark><name>City</name><description><b>New</b> <i>York</i></description><Point><coordinates>-74.0,40.7</coordinates></Point></Placemark>
            </Document></kml>
            """;

        var features = await ReadAllAsync(kml);

        features.Should().ContainSingle().Which.Attributes["description"].Should().Be("<b>New</b> <i>York</i>");
    }

    private static async Task<List<IFeature>> ReadAllAsync(string kml)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(kml));
        var features = new List<IFeature>();
        await foreach (var feature in KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }
}
