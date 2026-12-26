// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Category", "Unit")]
[Trait("Component", "Styling")]
public sealed class StyleFidelityTests
{
    private static readonly StyleLayerDescriptor Points = new(1, "points", MetadataV2GeometryType.Point);
    private static readonly StyleLayerDescriptor Lines = new(2, "lines", MetadataV2GeometryType.LineString);
    private static readonly StyleLayerDescriptor Polygons = new(3, "polygons", MetadataV2GeometryType.Polygon);
    private static readonly RenderZoom NoZoom = RenderZoom.NotDerivable("test");

    private const string PerClassPointUniqueValueJson = """
        {
          "renderer": {
            "type": "uniqueValue",
            "field1": "tier",
            "uniqueValueInfos": [
              { "value": "small", "symbol": { "type": "esriSMS", "color": [255, 0, 0, 255], "size": 6,  "outline": { "type": "esriSLS", "color": [0, 0, 0, 255], "width": 1.5 } } },
              { "value": "large", "symbol": { "type": "esriSMS", "color": [0, 0, 255, 255], "size": 12, "outline": { "type": "esriSLS", "color": [255, 255, 0, 255], "width": 3 } } }
            ],
            "defaultSymbol": { "type": "esriSMS", "color": [128, 128, 128, 255], "size": 9, "outline": { "type": "esriSLS", "color": [64, 64, 64, 255], "width": 0.75 } }
          }
        }
        """;

    private const string LabelingInfoArcadeAndLegacyJson = """
        {
          "renderer": {
            "type": "simple",
            "symbol": { "type": "esriSMS", "color": [255, 0, 0, 255], "size": 6 }
          },
          "transparency": 25,
          "labelingInfo": [
            {
              "labelPlacement": "esriServerPointLabelPlacementAboveRight",
              "labelExpressionInfo": { "expression": "$feature.name" },
              "minScale": 100000,
              "maxScale": 1000,
              "symbol": {
                "type": "esriTS",
                "color": [0, 0, 0, 255],
                "haloColor": [255, 255, 255, 255],
                "haloSize": 1.5,
                "font": { "family": "Open Sans", "size": 12 }
              }
            },
            {
              "labelPlacement": "esriServerLinePlacementAboveAlong",
              "labelExpression": "[code]"
            }
          ]
        }
        """;

    [UnitTest]
    public void PerClassPointSizeAndOutline_UniqueValue_EmitsDataDrivenExpressionsAndRoundTrips()
    {
        using var doc = JsonDocument.Parse(PerClassPointUniqueValueJson);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        var circleLayer = StyleTranslator.ParseStyleLayers(styleJson).Single(item => item.Type == "circle");
        AssertCircleStyle(circleLayer, "small", (4f, 2f));
        AssertCircleStyle(circleLayer, "large", (8f, 4f));
        AssertCircleStyle(circleLayer, "other", (6f, 1f));

        var roundTrip = MapLibreToGeoServicesConverter.ConvertWithDowngrades(styleJson, Points);
        roundTrip.Downgrades.Should().BeEmpty();
        using var rtDoc = JsonDocument.Parse(roundTrip.DrawingInfoJson);
        var renderer = rtDoc.RootElement.GetProperty("renderer");
        var infos = renderer.GetProperty("uniqueValueInfos");
        infos[0].GetProperty("symbol").GetProperty("size").GetDouble().Should().BeApproximately(6d, 0.001d);
        infos[0].GetProperty("symbol").GetProperty("outline").GetProperty("width").GetDouble().Should().BeApproximately(1.5d, 0.001d);
        infos[1].GetProperty("symbol").GetProperty("size").GetDouble().Should().BeApproximately(12d, 0.001d);
        infos[1].GetProperty("symbol").GetProperty("outline").GetProperty("width").GetDouble().Should().BeApproximately(3d, 0.001d);
        renderer.GetProperty("defaultSymbol").GetProperty("size").GetDouble().Should().BeApproximately(9d, 0.001d);
    }

    [UnitTest]
    public void PerClassLineWidth_ClassBreaks_EmitsDataDrivenExpressionAndRoundTrips()
    {
        const string json = """
            {
              "renderer": {
                "type": "classBreaks",
                "field": "flow",
                "minValue": 0,
                "classBreakInfos": [
                  { "classMaxValue": 50,  "symbol": { "type": "esriSLS", "color": [0, 128, 255, 255], "width": 1.5 } },
                  { "classMaxValue": 100, "symbol": { "type": "esriSLS", "color": [0, 0, 255, 255],   "width": 6 } }
                ]
              }
            }
            """;

        using var doc = JsonDocument.Parse(json);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Lines);

        var lineLayer = StyleTranslator.ParseStyleLayers(styleJson).Single(item => item.Type == "line");
        StyleTranslator.ResolveLineStyle(lineLayer, Props("flow", 25d), NoZoom).LineWidth.Should().BeApproximately(2f, 0.01f);
        StyleTranslator.ResolveLineStyle(lineLayer, Props("flow", 75d), NoZoom).LineWidth.Should().BeApproximately(8f, 0.01f);

        var roundTrip = MapLibreToGeoServicesConverter.ConvertWithDowngrades(styleJson, Lines);
        roundTrip.Downgrades.Should().BeEmpty();
        using var rtDoc = JsonDocument.Parse(roundTrip.DrawingInfoJson);
        var breaks = rtDoc.RootElement.GetProperty("renderer").GetProperty("classBreakInfos");
        breaks[0].GetProperty("symbol").GetProperty("width").GetDouble().Should().BeApproximately(1.5d, 0.001d);
        breaks[1].GetProperty("symbol").GetProperty("width").GetDouble().Should().BeApproximately(6d, 0.001d);
    }

    [UnitTest]
    public void PerClassPolygonOutline_UniqueValue_EmitsDataDrivenOutlineAndRoundTrips()
    {
        const string json = """
            {
              "renderer": {
                "type": "uniqueValue",
                "field1": "zone",
                "uniqueValueInfos": [
                  { "value": "A", "symbol": { "type": "esriSFS", "color": [255, 0, 0, 255], "outline": { "type": "esriSLS", "color": [0, 0, 0, 255], "width": 1.5 } } },
                  { "value": "B", "symbol": { "type": "esriSFS", "color": [0, 255, 0, 255], "outline": { "type": "esriSLS", "color": [0, 0, 255, 255], "width": 3 } } }
                ]
              }
            }
            """;

        using var doc = JsonDocument.Parse(json);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Polygons);

        var outlineLayer = StyleTranslator.ParseStyleLayers(styleJson).Single(item => item.Type == "line");
        var outlineA = StyleTranslator.ResolveLineStyle(outlineLayer, Props("zone", "A"), NoZoom);
        var outlineB = StyleTranslator.ResolveLineStyle(outlineLayer, Props("zone", "B"), NoZoom);

        outlineA.LineColor.Should().Be(new SKColor(0, 0, 0, 255));
        outlineA.LineWidth.Should().BeApproximately(2f, 0.01f);
        outlineB.LineColor.Should().Be(new SKColor(0, 0, 255, 255));
        outlineB.LineWidth.Should().BeApproximately(4f, 0.01f);

        var roundTrip = MapLibreToGeoServicesConverter.ConvertWithDowngrades(styleJson, Polygons);
        roundTrip.Downgrades.Should().BeEmpty();
        using var rtDoc = JsonDocument.Parse(roundTrip.DrawingInfoJson);
        var infos = rtDoc.RootElement.GetProperty("renderer").GetProperty("uniqueValueInfos");
        infos[0].GetProperty("symbol").GetProperty("outline").GetProperty("width").GetDouble().Should().BeApproximately(1.5d, 0.001d);
        infos[1].GetProperty("symbol").GetProperty("outline").GetProperty("width").GetDouble().Should().BeApproximately(3d, 0.001d);
        infos[1].GetProperty("symbol").GetProperty("outline").GetProperty("color")[2].GetInt32().Should().Be(255);
    }

    [UnitTest]
    public void MapLibreToGeoServices_UnsupportedPerClassWidthExpression_ReportsDowngrade()
    {
        const string styleJson = """
            {
              "layers": [
                {
                  "id": "roads",
                  "type": "line",
                  "paint": {
                    "line-color": ["match", ["get", "kind"], "primary", "#ff0000", "#00ff00"],
                    "line-width": ["interpolate", ["linear"], ["zoom"], 5, 1, 15, 8]
                  }
                }
              ]
            }
            """;

        var conversion = MapLibreToGeoServicesConverter.ConvertWithDowngrades(styleJson, Lines);
        conversion.Downgrades.Should().ContainSingle(d => d.Code == StyleErrorCodes.DrawingInfoDowngraded
            && d.Guidance.Contains("line-width", StringComparison.Ordinal));
    }

    [UnitTest]
    public void PointsAndPixels_SimpleSymbols_ConvertAt96DpiAndRoundTrip()
    {
        const string pointJson = """
            {
              "renderer": {
                "type": "simple",
                "symbol": {
                  "type": "esriSMS",
                  "color": [10, 20, 30, 255],
                  "size": 12,
                  "outline": { "type": "esriSLS", "color": [255, 255, 255, 255], "width": 1.5 }
                }
              }
            }
            """;

        using var pointDoc = JsonDocument.Parse(pointJson);
        string pointStyle = GeoServicesToMapLibreConverter.Convert(pointDoc.RootElement, Points);
        using var pointStyleDoc = JsonDocument.Parse(pointStyle);
        var paint = pointStyleDoc.RootElement.GetProperty("layers")[0].GetProperty("paint");
        paint.GetProperty("circle-radius").GetDouble().Should().BeApproximately(8d, 0.001d);
        paint.GetProperty("circle-stroke-width").GetDouble().Should().BeApproximately(2d, 0.001d);

        using var pointRt = JsonDocument.Parse(MapLibreToGeoServicesConverter.Convert(pointStyle, Points));
        var rtSymbol = pointRt.RootElement.GetProperty("renderer").GetProperty("symbol");
        rtSymbol.GetProperty("size").GetDouble().Should().BeApproximately(12d, 0.001d);
        rtSymbol.GetProperty("outline").GetProperty("width").GetDouble().Should().BeApproximately(1.5d, 0.001d);
    }

    [UnitTheory]
    [InlineData(MetadataV2GeometryType.LineString, 4d, 3d)]
    [InlineData(MetadataV2GeometryType.MultiLineString, 4d, 3d)]
    [InlineData(MetadataV2GeometryType.LineString, 1d, 0.75d)]
    [InlineData(MetadataV2GeometryType.MultiLineString, 6d, 4.5d)]
    [InlineData(MetadataV2GeometryType.LineString, 0.5d, 0.375d)]
    [InlineData(MetadataV2GeometryType.MultiLineString, 0d, 0d)]
    public void SimpleLineWidth_ConvertsAt96DpiAndRoundTrips(
        MetadataV2GeometryType geometryType,
        double widthPx,
        double expectedWidthPt)
    {
        var layer = new StyleLayerDescriptor(2, "lines", geometryType);
        var styleJson = $$"""
            {
              "layers": [
                {
                  "id": "lines",
                  "type": "line",
                  "paint": {
                    "line-color": "#2D69A5",
                    "line-width": {{widthPx.ToString(CultureInfo.InvariantCulture)}}
                  }
                }
              ]
            }
            """;

        var conversion = MapLibreToGeoServicesConverter.ConvertWithDowngrades(styleJson, layer);
        conversion.Downgrades.Should().BeEmpty();

        using var drawingInfoDoc = JsonDocument.Parse(conversion.DrawingInfoJson);
        var renderer = drawingInfoDoc.RootElement.GetProperty("renderer");
        renderer.GetProperty("type").GetString().Should().Be("simple");

        var symbol = renderer.GetProperty("symbol");
        symbol.GetProperty("type").GetString().Should().Be("esriSLS");
        symbol.GetProperty("width").GetDouble().Should().BeApproximately(expectedWidthPt, 0.001d);

        var roundTripStyle = GeoServicesToMapLibreConverter.Convert(drawingInfoDoc.RootElement, layer);
        using var rtDoc = JsonDocument.Parse(roundTripStyle);
        var rtPaint = rtDoc.RootElement.GetProperty("layers")[0].GetProperty("paint");
        rtPaint.GetProperty("line-width").GetDouble().Should().BeApproximately(widthPx, 0.001d);
    }

    [UnitTheory]
    [InlineData(MetadataV2GeometryType.LineString)]
    [InlineData(MetadataV2GeometryType.MultiLineString)]
    public void SimpleLineWithoutWidth_UsesDefaultWidthAndRoundTrips(MetadataV2GeometryType geometryType)
    {
        var layer = new StyleLayerDescriptor(2, "lines", geometryType);
        const string styleJson = """
            {
              "layers": [
                {
                  "id": "lines",
                  "type": "line",
                  "paint": {
                    "line-color": "#2D69A5"
                  }
                }
              ]
            }
            """;

        var conversion = MapLibreToGeoServicesConverter.ConvertWithDowngrades(styleJson, layer);
        conversion.Downgrades.Should().BeEmpty();

        using var drawingInfoDoc = JsonDocument.Parse(conversion.DrawingInfoJson);
        var symbol = drawingInfoDoc.RootElement.GetProperty("renderer").GetProperty("symbol");
        symbol.GetProperty("type").GetString().Should().Be("esriSLS");
        symbol.GetProperty("width").GetDouble().Should().BeApproximately(StyleDefaults.DefaultLineWidthPoints, 0.001d);

        var roundTripStyle = GeoServicesToMapLibreConverter.Convert(drawingInfoDoc.RootElement, layer);
        using var rtDoc = JsonDocument.Parse(roundTripStyle);
        var rtPaint = rtDoc.RootElement.GetProperty("layers")[0].GetProperty("paint");
        rtPaint.GetProperty("line-width").GetDouble().Should().BeApproximately(StyleDefaults.DefaultLineWidth, 0.001d);
    }

    [UnitTest]
    public void SimplePoint_PreservesOutlineWidthWithoutLineWidthFallback()
    {
        const string pointWithOutline = """
            {
              "layers": [
                {
                  "id": "pts",
                  "type": "circle",
                  "paint": {
                    "circle-color": "#0A141E",
                    "circle-radius": 8,
                    "circle-stroke-color": "#FFFFFF",
                    "circle-stroke-width": 2,
                    "line-width": 12
                  }
                }
              ]
            }
            """;
        using var pointDoc = JsonDocument.Parse(MapLibreToGeoServicesConverter.Convert(pointWithOutline, Points));
        var symbol = pointDoc.RootElement.GetProperty("renderer").GetProperty("symbol");
        symbol.GetProperty("type").GetString().Should().Be("esriSMS");
        symbol.GetProperty("size").GetDouble().Should().BeApproximately(12d, 0.001d);
        symbol.GetProperty("outline").GetProperty("width").GetDouble().Should().BeApproximately(1.5d, 0.001d);

        const string pointWithoutOutline = """
            {
              "layers": [
                { "id": "pts", "type": "circle", "paint": { "circle-color": "#0A141E", "circle-radius": 4 } }
              ]
            }
            """;
        using var noOutlineDoc = JsonDocument.Parse(MapLibreToGeoServicesConverter.Convert(pointWithoutOutline, Points));
        noOutlineDoc.RootElement.GetProperty("renderer").GetProperty("symbol").GetProperty("outline").ValueKind
            .Should().Be(JsonValueKind.Null);
    }

    [UnitTest]
    public void SimplePolygon_PreservesOutlineWidthOrNullOutline()
    {
        const string polygonWithOutline = """
            {
              "layers": [
                { "id": "poly-fill", "type": "fill", "source": "s", "source-layer": "parcels", "paint": { "fill-color": "#2D69A5" } },
                { "id": "poly-outline", "type": "line", "source": "s", "source-layer": "parcels", "paint": { "line-color": "#1A4D80", "line-width": 4 } }
              ]
            }
            """;
        using var polyDoc = JsonDocument.Parse(MapLibreToGeoServicesConverter.Convert(polygonWithOutline, Polygons));
        var symbol = polyDoc.RootElement.GetProperty("renderer").GetProperty("symbol");
        symbol.GetProperty("type").GetString().Should().Be("esriSFS");
        symbol.GetProperty("outline").GetProperty("width").GetDouble().Should().BeApproximately(3d, 0.001d);

        const string polygonWithoutOutline = """
            {
              "layers": [
                { "id": "poly-fill", "type": "fill", "source": "s", "source-layer": "parcels", "paint": { "fill-color": "#2D69A5" } }
              ]
            }
            """;
        using var noOutlineDoc = JsonDocument.Parse(MapLibreToGeoServicesConverter.Convert(polygonWithoutOutline, Polygons));
        noOutlineDoc.RootElement.GetProperty("renderer").GetProperty("symbol").GetProperty("outline").ValueKind
            .Should().Be(JsonValueKind.Null);
    }

    [UnitTest]
    public void LabelingInfo_ArcadeAndLegacyFieldExpressions_EmitNormalizedSymbolLayers()
    {
        using var doc = JsonDocument.Parse(LabelingInfoArcadeAndLegacyJson);
        var conversion = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        conversion.Unsupported.Should().BeEmpty();
        using var styleDoc = JsonDocument.Parse(conversion.MapLibreStyleJson);
        var layers = styleDoc.RootElement.GetProperty("layers").EnumerateArray().ToArray();
        layers.Should().HaveCount(3);

        AssertPrimaryLabelLayer(layers[1]);
        layers[2].GetProperty("layout").GetProperty("symbol-placement").GetString().Should().Be("line");
        layers[2].GetProperty("layout").GetProperty("text-field").EnumerateArray()
            .Select(item => item.GetString()).Should().Equal("get", "code");

        MapLibreStyleNormalizer.TryNormalize(styleDoc.RootElement, Points, out _, out var error).Should().BeTrue(error);
    }

    [UnitTest]
    public void LabelingInfo_ComplexExpressionAndWhereFilter_EmitClearDiagnostics()
    {
        const string json = """
            {
              "renderer": {
                "type": "simple",
                "symbol": { "type": "esriSMS", "color": [255, 0, 0, 255], "size": 6 }
              },
              "labelingInfo": [
                { "labelExpressionInfo": { "expression": "$feature.a + ' / ' + $feature.b" } },
                { "labelExpressionInfo": { "expression": "$feature.name" }, "where": "pop > 1000" }
              ]
            }
            """;

        using var doc = JsonDocument.Parse(json);
        var conversion = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        conversion.Unsupported.Should().HaveCount(2);
        conversion.Unsupported.Should().AllSatisfy(entry =>
        {
            entry.Code.Should().Be(StyleErrorCodes.SymbolTypeUnsupported);
            entry.SymbolizerType.Should().Be("labelingInfo");
        });
        using var styleDoc = JsonDocument.Parse(conversion.MapLibreStyleJson);
        styleDoc.RootElement.GetProperty("layers").GetArrayLength().Should().Be(2);
    }

    private static void AssertCircleStyle(MapLibreStyleLayer layer, string tier, (float Radius, float Stroke) expected)
    {
        var resolved = StyleTranslator.ResolveCircleStyle(layer, Props("tier", tier), NoZoom);
        resolved.Radius.Should().BeApproximately(expected.Radius, 0.01f);
        resolved.StrokeWidth.Should().BeApproximately(expected.Stroke, 0.01f);
    }

    private static void AssertPrimaryLabelLayer(JsonElement labelLayer)
    {
        labelLayer.GetProperty("type").GetString().Should().Be("symbol");
        var layout = labelLayer.GetProperty("layout");
        var paint = labelLayer.GetProperty("paint");
        layout.GetProperty("text-field").EnumerateArray().Select(item => item.GetString()).Should().Equal("get", "name");
        layout.GetProperty("text-anchor").GetString().Should().Be("bottom-left");
        layout.GetProperty("text-size").GetDouble().Should().BeApproximately(16d, 0.001d);
        layout.GetProperty("text-font")[0].GetString().Should().Be("Open Sans");
        paint.GetProperty("text-color").GetString().Should().Be("rgba(0,0,0,1)");
        paint.GetProperty("text-halo-width").GetDouble().Should().BeApproximately(2d, 0.001d);
        paint.GetProperty("text-opacity").GetDouble().Should().BeApproximately(0.75d, 0.001d);
        labelLayer.TryGetProperty("minzoom", out _).Should().BeTrue();
        labelLayer.TryGetProperty("maxzoom", out _).Should().BeTrue();
    }

    private static ImmutableDictionary<string, object?> Props(string field, object? value)
        => value is null
            ? ImmutableDictionary<string, object?>.Empty
            : ImmutableDictionary<string, object?>.Empty.Add(field, value);
}
