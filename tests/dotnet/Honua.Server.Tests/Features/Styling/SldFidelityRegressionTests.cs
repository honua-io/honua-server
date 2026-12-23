// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling.Sld;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Category", "Unit")]
[Trait("Component", "Styling")]
public sealed class SldFidelityRegressionTests
{
    [UnitTest]
    public void SldToMapLibre_FilterWithLeadingZeroCode_KeepsLiteralAsString()
    {
        const string xml = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>states</Name><UserStyle><FeatureTypeStyle><Rule><Name>ca</Name>
            <ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>statefp</ogc:PropertyName><ogc:Literal>06</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#ff0000</CssParameter></Fill></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.HasErrors.Should().BeFalse();
        var literal = conversion.Layers.Should().ContainSingle().Subject.Filter!.Value.Items![2];
        literal.Kind.Should().Be(MapLibreExpressionKind.String);
        literal.StringValue.Should().Be("06");
    }

    [UnitTest]
    public void SldToMapLibre_FilterWithCanonicalNumber_StillParsesAsNumber()
    {
        const string xml = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>states</Name><UserStyle><FeatureTypeStyle><Rule><Name>pop</Name>
            <ogc:Filter><ogc:PropertyIsGreaterThan><ogc:PropertyName>rank</ogc:PropertyName><ogc:Literal>6</ogc:Literal></ogc:PropertyIsGreaterThan></ogc:Filter>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#00ff00</CssParameter></Fill></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        var literal = conversion.Layers.Should().ContainSingle().Subject.Filter!.Value.Items![2];
        literal.Kind.Should().Be(MapLibreExpressionKind.Number);
        literal.NumberValue.Should().Be(6d);
    }

    [UnitTest]
    public void SldToMapLibre_StrokeLineJoinMitre_NormalizesToMiterForLineAndPolygonOutline()
    {
        const string xml = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld">
          <NamedLayer><Name>features</Name><UserStyle><FeatureTypeStyle><Rule><Name>styled</Name>
            <LineSymbolizer><Stroke><CssParameter name="stroke">#112233</CssParameter><CssParameter name="stroke-linejoin">mitre</CssParameter><CssParameter name="stroke-linecap">square</CssParameter></Stroke></LineSymbolizer>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#aabbcc</CssParameter></Fill><Stroke><CssParameter name="stroke">#445566</CssParameter><CssParameter name="stroke-linejoin">mitre</CssParameter><CssParameter name="stroke-linecap">round</CssParameter></Stroke></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.HasErrors.Should().BeFalse();
        var line = conversion.Layers.Single(l => l.Type == "line" && l.Paint!["line-color"].StringValue == "#112233");
        line.Layout!["line-join"].StringValue.Should().Be("miter");
        line.Layout["line-cap"].StringValue.Should().Be("square");

        var outline = conversion.Layers.Single(l => l.Type == "line" && l.Paint!["line-color"].StringValue == "#445566");
        outline.Layout!["line-join"].StringValue.Should().Be("miter");
        outline.Layout["line-cap"].StringValue.Should().Be("round");
    }

    [UnitTest]
    public void SldToMapLibre_UnsupportedProperties_EmitDiagnosticsInsteadOfDroppingSilently()
    {
        const string xml = """
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>mixed</Name><UserStyle><FeatureTypeStyle><Rule><Name>rule1</Name>
            <PointSymbolizer><Graphic><Mark><WellKnownName>square</WellKnownName><Fill><CssParameter name="fill">#ff0000</CssParameter></Fill><Stroke><CssParameter name="stroke">#000000</CssParameter></Stroke></Mark><Size>12</Size></Graphic></PointSymbolizer>
            <TextSymbolizer>
              <Label><ogc:PropertyName>name</ogc:PropertyName> - <ogc:PropertyName>code</ogc:PropertyName></Label>
              <Font><CssParameter name="font-family">Open Sans</CssParameter><CssParameter name="font-size">12</CssParameter><CssParameter name="font-style">italic</CssParameter><CssParameter name="font-weight">bold</CssParameter></Font>
            </TextSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.Diagnostics.Select(d => d.Construct)
            .Should().Contain(["Mark.Stroke", "Font.font-style", "Font.font-weight", "TextSymbolizer.Label"]);
    }

    [UnitTest]
    public void MapLibreToSld_RgbaFillColor_ExportsHexAndOpacity()
    {
        var layer = new MapLibreStyleLayer
        {
            Id = "p",
            Type = "fill",
            Paint = new Dictionary<string, MapLibreExpression> { ["fill-color"] = new("rgba(255,0,0,0.5)") }
        };

        var doc = XDocument.Parse(MapLibreToSldConverter.Export([layer], "parcels").SldXml);
        var ns = XNamespace.Get("http://www.opengis.net/sld");
        var cssParams = doc.Descendants(ns + "CssParameter")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Value);

        cssParams["fill"].Should().Be("#ff0000");
        double.Parse(cssParams["fill-opacity"], CultureInfo.InvariantCulture).Should().BeApproximately(0.5d, 0.01d);
    }
}
