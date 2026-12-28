// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Domain;
using Honua.Server.Features.Styling;
using Honua.Server.Features.Styling.Sld;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Category", "Unit")]
[Trait("Component", "Styling")]
[Trait("Feature", "StyleConversion")]
public sealed class StyleConversionRuleCoverageTests
{
    [UnitTheory]
    [InlineData("{}")]
    [InlineData("""{"renderer":{"type":"simple"}}""")]
    public void GeoServicesToMapLibre_IncompleteRendererPayload_EmitsIncompleteDiagnostic(string drawingInfoJson)
    {
        var layer = new StyleLayerDescriptor(1, "points", MetadataV2GeometryType.Point);
        using var doc = JsonDocument.Parse(drawingInfoJson);

        var result = GeoServicesToMapLibreConverter.Convert(doc.RootElement, layer);

        result.Unsupported.Should().Contain(u => u.Code == StyleErrorCodes.RendererPayloadIncomplete);
    }

    [UnitTest]
    public void GeoServicesToMapLibre_PictureMarkerMixedOffsets_EmitsPartialAndServerFallbackDiagnostics()
    {
        var layer = new StyleLayerDescriptor(1, "points", MetadataV2GeometryType.Point);
        const string drawingInfoJson = """
        {
          "renderer": {
            "type": "uniqueValue",
            "field1": "kind",
            "uniqueValueInfos": [
              { "value": "a", "symbol": { "type": "esriPMS", "url": "https://example.test/a.png", "width": 16, "height": 16, "xoffset": 4 } },
              { "value": "b", "symbol": { "type": "esriPMS", "url": "https://example.test/b.png", "width": 16, "height": 16, "xoffset": -4 } }
            ]
          }
        }
        """;
        using var doc = JsonDocument.Parse(drawingInfoJson);

        var result = GeoServicesToMapLibreConverter.Convert(doc.RootElement, layer);

        result.Unsupported.Select(static u => u.Code).Should().Contain([
            StyleErrorCodes.PictureMarkerPartial,
            StyleErrorCodes.PictureMarkerServerFallback
        ]);
    }

    [UnitTest]
    public void GeoServicesToMapLibre_UnsupportedPictureFillSymbol_EmitsSymbolUnsupported()
    {
        var layer = new StyleLayerDescriptor(1, "polygons", MetadataV2GeometryType.Polygon);
        const string drawingInfoJson = """
        {
          "renderer": {
            "type": "simple",
            "symbol": { "type": "esriPFS", "url": "https://example.test/hatch.png", "width": 8, "height": 8 }
          }
        }
        """;
        using var doc = JsonDocument.Parse(drawingInfoJson);

        var result = GeoServicesToMapLibreConverter.Convert(doc.RootElement, layer);

        result.Unsupported.Should().Contain(u =>
            u.Code == StyleErrorCodes.SymbolTypeUnsupported && u.SymbolizerType == "esriPFS");
    }

    [UnitTheory]
    [InlineData("esriSLSDot", new[] { 1d, 2d })]
    [InlineData("esriSLSDashDot", new[] { 4d, 2d, 1d, 2d })]
    [InlineData("esriSLSDashDotDot", new[] { 4d, 2d, 1d, 2d, 1d, 2d })]
    public void LineDashStyles_RoundTripBetweenGeoServicesAndMapLibre(string lineStyle, double[] expectedDash)
    {
        var layer = new StyleLayerDescriptor(1, "roads", MetadataV2GeometryType.LineString);
        var drawingInfoJson = $$"""
        {
          "renderer": {
            "type": "simple",
            "symbol": { "type": "esriSLS", "style": "{{lineStyle}}", "color": [10, 20, 30, 255], "width": 2 }
          }
        }
        """;
        using var doc = JsonDocument.Parse(drawingInfoJson);

        var mapLibre = GeoServicesToMapLibreConverter.Convert(doc.RootElement, layer);
        using var styleDoc = JsonDocument.Parse(mapLibre.MapLibreStyleJson);
        var lineLayer = styleDoc.RootElement.GetProperty("layers").EnumerateArray().Single(l => l.GetProperty("type").GetString() == "line");
        var actualDash = lineLayer.GetProperty("paint").GetProperty("line-dasharray").EnumerateArray().Select(static e => e.GetDouble()).ToArray();
        actualDash.Should().Equal(expectedDash);

        var roundTripped = MapLibreToGeoServicesConverter.Convert(mapLibre.MapLibreStyleJson, layer);
        using var rtDoc = JsonDocument.Parse(roundTripped);
        rtDoc.RootElement.GetProperty("renderer").GetProperty("symbol").GetProperty("style").GetString().Should().Be(lineStyle);
    }

    [UnitTheory]
    [InlineData("esriServerPointLabelPlacementAboveLeft", "bottom-right")]
    [InlineData("esriServerPointLabelPlacementBelowCenter", "top")]
    [InlineData("esriServerPointLabelPlacementBelowLeft", "top-right")]
    [InlineData("esriServerPointLabelPlacementBelowRight", "top-left")]
    [InlineData("esriServerPointLabelPlacementCenterCenter", "center")]
    [InlineData("esriServerPointLabelPlacementCenterLeft", "right")]
    [InlineData("esriServerPointLabelPlacementCenterRight", "left")]
    public void GeoServicesLabeling_AllPointPlacements_MapToExpectedTextAnchor(string placement, string expectedAnchor)
    {
        var layer = new StyleLayerDescriptor(1, "places", MetadataV2GeometryType.Point);
        var drawingInfoJson = $$"""
        {
          "renderer": { "type": "simple", "symbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [0, 0, 0, 255], "size": 6 } },
          "labelingInfo": [
            {
              "labelPlacement": "{{placement}}",
              "labelExpressionInfo": { "expression": "$feature.name" },
              "symbol": { "type": "esriTS", "color": [0, 0, 0, 255], "font": { "size": 10 } }
            }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(drawingInfoJson);

        var result = GeoServicesToMapLibreConverter.Convert(doc.RootElement, layer);
        using var styleDoc = JsonDocument.Parse(result.MapLibreStyleJson);
        var labelLayer = styleDoc.RootElement.GetProperty("layers").EnumerateArray().Single(l => l.GetProperty("type").GetString() == "symbol");

        labelLayer.GetProperty("layout").GetProperty("text-anchor").GetString().Should().Be(expectedAnchor);
    }

    [UnitTheory]
    [InlineData("PropertyIsLessThan", "<")]
    [InlineData("PropertyIsLessThanOrEqualTo", "<=")]
    [InlineData("PropertyIsGreaterThanOrEqualTo", ">=")]
    public void SldFilterComparisonOperators_WithValueReference_ConvertToExpectedMapLibreOperator(
        string sldOperator, string expectedMapLibreOp)
    {
        var xml = $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <StyledLayerDescriptor version="1.1.0"
          xmlns="http://www.opengis.net/sld"
          xmlns:se="http://www.opengis.net/se"
          xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><se:Name>roads</se:Name><UserStyle><se:FeatureTypeStyle><se:Rule>
            <ogc:Filter>
              <ogc:{sldOperator}>
                <ogc:ValueReference>lanes</ogc:ValueReference>
                <ogc:Literal>4</ogc:Literal>
              </ogc:{sldOperator}>
            </ogc:Filter>
            <se:LineSymbolizer>
              <se:Stroke>
                <se:SvgParameter name="stroke">#333333</se:SvgParameter>
                <se:SvgParameter name="stroke-linejoin">bevel</se:SvgParameter>
              </se:Stroke>
            </se:LineSymbolizer>
          </se:Rule></se:FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.HasErrors.Should().BeFalse();
        var layer = conversion.Layers.Single();
        layer.Filter.Should().NotBeNull();
        layer.Filter!.Value.Items![0].StringValue.Should().Be(expectedMapLibreOp);
        layer.Layout!["line-join"].StringValue.Should().Be("bevel");
    }

    [UnitTheory]
    [InlineData("PropertyIsNull", "<ogc:PropertyIsNull><ogc:PropertyName>tag</ogc:PropertyName></ogc:PropertyIsNull>")]
    [InlineData("FeatureId", "<ogc:FeatureId fid=\"f.1\"/>")]
    [InlineData("GmlObjectId", "<ogc:GmlObjectId id=\"g.1\"/>")]
    [InlineData("Intersects", "<ogc:Intersects><ogc:PropertyName>geom</ogc:PropertyName></ogc:Intersects>")]
    [InlineData("Disjoint", "<ogc:Disjoint><ogc:PropertyName>geom</ogc:PropertyName></ogc:Disjoint>")]
    [InlineData("Touches", "<ogc:Touches><ogc:PropertyName>geom</ogc:PropertyName></ogc:Touches>")]
    [InlineData("Crosses", "<ogc:Crosses><ogc:PropertyName>geom</ogc:PropertyName></ogc:Crosses>")]
    [InlineData("Overlaps", "<ogc:Overlaps><ogc:PropertyName>geom</ogc:PropertyName></ogc:Overlaps>")]
    [InlineData("DWithin", "<ogc:DWithin><ogc:PropertyName>geom</ogc:PropertyName></ogc:DWithin>")]
    public void SldUnsupportedFilterPredicates_RecordDiagnosticAndOmitRule(string expectedElement, string filterXml)
    {
        var xml = $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <StyledLayerDescriptor version="1.0.0"
          xmlns="http://www.opengis.net/sld"
          xmlns:ogc="http://www.opengis.net/ogc">
          <NamedLayer><Name>parcels</Name><UserStyle><FeatureTypeStyle><Rule>
            <ogc:Filter>{filterXml}</ogc:Filter>
            <PolygonSymbolizer><Fill><CssParameter name="fill">#00aa00</CssParameter></Fill></PolygonSymbolizer>
          </Rule></FeatureTypeStyle></UserStyle></NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.Diagnostics.Should().Contain(d => d.Construct == expectedElement);
        conversion.Layers.Should().BeEmpty();
    }

    [UnitTest]
    public void SldUnsupportedTopLevelConstructs_RecordUserLayerTransformationAndRasterDiagnostics()
    {
        const string xml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld">
          <UserLayer><Name>inline</Name></UserLayer>
          <NamedLayer>
            <Name>dem</Name>
            <UserStyle>
              <FeatureTypeStyle>
                <Transformation />
                <Rule>
                  <RasterSymbolizer><Opacity>1.0</Opacity></RasterSymbolizer>
                </Rule>
              </FeatureTypeStyle>
            </UserStyle>
          </NamedLayer>
        </StyledLayerDescriptor>
        """;

        var conversion = SldToMapLibreConverter.Convert(SldParser.Parse(xml));

        conversion.Diagnostics.Select(static d => d.Construct).Should().Contain([
            "UserLayer",
            "Transformation",
            "RasterSymbolizer"
        ]);
    }
}
