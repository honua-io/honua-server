// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Component", "Styling")]
public class ClassBreakBoundaryTests
{
    private static readonly StyleLayerDescriptor Polygons = new(1, "polygons", MetadataV2GeometryType.Polygon);

    private const string ClassBreaksDrawingInfo = """
        {
          "renderer": {
            "type": "classBreaks",
            "field": "pop",
            "minValue": 1,
            "classBreakInfos": [
              { "classMaxValue": 5, "label": "1 - 5", "symbol": { "type": "esriSFS", "style": "esriSFSSolid", "color": [255, 0, 0, 255] } },
              { "classMaxValue": 10, "label": "6 - 10", "symbol": { "type": "esriSFS", "style": "esriSFSSolid", "color": [0, 0, 255, 255] } }
            ]
          }
        }
        """;

    [UnitTheory]
    [InlineData(1d, "red")]
    [InlineData(5d, "red")]
    [InlineData(5.000001d, "blue")]
    [InlineData(6d, "blue")]
    [InlineData(10d, "blue")]
    public void GeoServicesToMapLibre_ClassBreaks_ValueEqualToAClassMaximumDrawsInThatClass(double value, string expected)
    {
        using var drawingInfo = JsonDocument.Parse(ClassBreaksDrawingInfo);
        string styleJson = GeoServicesToMapLibreConverter.Convert(drawingInfo.RootElement, Polygons);

        var color = EvaluateFillColor(styleJson, value);

        color.Should().Be(expected == "red" ? new SKColor(255, 0, 0) : new SKColor(0, 0, 255));
    }

    [UnitTest]
    public void GeoServicesToMapLibre_FractionalClassMaximum_DrawsTheBoundaryValueInThatClass()
    {
        using var drawingInfo = JsonDocument.Parse(
            ClassBreaksDrawingInfo
                .Replace("\"minValue\": 1,", "\"minValue\": 0,", StringComparison.Ordinal)
                .Replace("\"classMaxValue\": 5,", "\"classMaxValue\": 0.1,", StringComparison.Ordinal));
        string styleJson = GeoServicesToMapLibreConverter.Convert(drawingInfo.RootElement, Polygons);

        EvaluateFillColor(styleJson, 0.1).Should().Be(new SKColor(255, 0, 0), "0.1 must not be narrowed past the stop");
    }

    [UnitTest]
    public void GeoServicesRoundTrip_ClassBreaks_KeepsEveryClassMaximum()
    {
        using var drawingInfo = JsonDocument.Parse(ClassBreaksDrawingInfo);
        string styleJson = GeoServicesToMapLibreConverter.Convert(drawingInfo.RootElement, Polygons);

        var maxima = ReadClassMaxima(MapLibreToGeoServicesConverter.Convert(styleJson, Polygons));

        maxima[0].Should().Be(5d);
    }

    [UnitTest]
    public void MapLibreToGeoServices_StepStop_BecomesTheLargestValueBelowTheStop()
    {
        const string mapLibreJson = """
            {"layers":[{"type":"fill","paint":{"fill-color":["step",["get","pop"],"#ff0000",6,"#0000ff"]}}]}
            """;

        var maxima = ReadClassMaxima(MapLibreToGeoServicesConverter.Convert(mapLibreJson, Polygons));

        maxima[0].Should().BeLessThan(6d, "MapLibre draws 6 in the class that starts at the stop");
        Math.BitIncrement(maxima[0]).Should().Be(6d);
    }

    private const string RangedClassBreaksDrawingInfo = """
        {
          "renderer": {
            "type": "classBreaks",
            "field": "pop",
            "minValue": 0,
            "defaultSymbol": { "type": "esriSFS", "style": "esriSFSSolid", "color": [128, 128, 128, 255] },
            "classBreakInfos": [
              { "classMinValue": 0, "classMaxValue": 100, "symbol": { "type": "esriSFS", "style": "esriSFSSolid", "color": [255, 0, 0, 255] } },
              { "classMinValue": 100, "classMaxValue": 200, "symbol": { "type": "esriSFS", "style": "esriSFSSolid", "color": [0, 0, 255, 255] } },
              { "classMinValue": 300, "classMaxValue": 400, "symbol": { "type": "esriSFS", "style": "esriSFSSolid", "color": [0, 255, 0, 255] } }
            ]
          }
        }
        """;

    [UnitTheory]
    [InlineData(-5d, "grey")]
    [InlineData(0d, "red")]
    [InlineData(50d, "red")]
    [InlineData(100d, "red")]
    [InlineData(150d, "blue")]
    [InlineData(250d, "grey")]
    [InlineData(300d, "grey")]
    [InlineData(350d, "green")]
    [InlineData(400d, "green")]
    [InlineData(450d, "grey")]
    [InlineData(null, "grey")]
    public void GeoServicesToMapLibre_ClassBreaks_ValuesOutsideEveryClassDrawTheDefaultSymbol(double? value, string expected)
    {
        using var drawingInfo = JsonDocument.Parse(RangedClassBreaksDrawingInfo);
        string styleJson = GeoServicesToMapLibreConverter.Convert(drawingInfo.RootElement, Polygons);

        EvaluateFillColor(styleJson, value).Should().Be(expected switch
        {
            "red" => new SKColor(255, 0, 0),
            "blue" => new SKColor(0, 0, 255),
            "green" => new SKColor(0, 255, 0),
            _ => new SKColor(128, 128, 128)
        });
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(11d)]
    public void GeoServicesToMapLibre_ClassBreaksWithoutDefaultSymbol_DrawsNothingForUnclassifiedValues(double? value)
    {
        using var drawingInfo = JsonDocument.Parse(ClassBreaksDrawingInfo);
        string styleJson = GeoServicesToMapLibreConverter.Convert(drawingInfo.RootElement, Polygons);

        EvaluateFillColor(styleJson, value).Alpha.Should().Be(0);
    }

    [UnitTest]
    public void GeoServicesToMapLibre_ClassBreaksWithoutDefaultSymbol_DrawsOutlineForClassifiedValues()
        => EvaluateOutlineLayersFilter(3d).Should().AllSatisfy(result => result.Should().Be(true));

    [UnitTheory]
    [InlineData(0d)]
    [InlineData(11d)]
    [InlineData(null)]
    public void GeoServicesToMapLibre_ClassBreaksWithoutDefaultSymbol_DrawsNoOutlineForUnclassifiedValues(double? value)
        => EvaluateOutlineLayersFilter(value).Should().AllSatisfy(result => result.Should().Be(false));

    private static IReadOnlyList<object?> EvaluateOutlineLayersFilter(double? value)
    {
        using var drawingInfo = JsonDocument.Parse(ClassBreaksDrawingInfo.Replace(
            "\"color\": [255, 0, 0, 255] }",
            "\"color\": [255, 0, 0, 255], \"outline\": { \"type\": \"esriSLS\", \"color\": [0, 0, 0, 255], \"width\": 1 } }",
            StringComparison.Ordinal));
        string styleJson = GeoServicesToMapLibreConverter.Convert(drawingInfo.RootElement, Polygons);

        var layers = StyleTranslator.ParseStyleLayers(styleJson);
        layers.Should().HaveCount(2);
        return
        [
            .. layers.Select(layer => ExpressionEvaluator.Evaluate(
                layer.Filter!.Value, Properties(value), RenderZoom.NotDerivable("class breaks do not depend on zoom")))
        ];
    }

    [UnitTest]
    public void GeoServicesRoundTrip_ClassBreaks_KeepsTheRendererRange()
    {
        using var drawingInfo = JsonDocument.Parse(RangedClassBreaksDrawingInfo);
        string styleJson = GeoServicesToMapLibreConverter.Convert(drawingInfo.RootElement, Polygons);

        using var roundTrip = JsonDocument.Parse(MapLibreToGeoServicesConverter.Convert(styleJson, Polygons));

        var renderer = roundTrip.RootElement.GetProperty("renderer");
        renderer.GetProperty("type").GetString().Should().Be("classBreaks");
        renderer.GetProperty("minValue").GetDouble().Should().Be(0d);
        renderer.GetProperty("classBreakInfos").EnumerateArray().Last().GetProperty("classMaxValue").GetDouble().Should().Be(400d);
    }

    [UnitTest]
    public void MapLibreToGeoServices_ClassBreaksUpperGuardBeforeLaterStop_TrimsUnreachableClasses()
    {
        const string styleJson = """
            {
              "version": 8,
              "layers": [
                {
                  "id": "pop-fill",
                  "type": "fill",
                  "paint": {
                    "fill-color": [
                      "case",
                      ["all", ["has", "pop"], ["==", ["typeof", ["get", "pop"]], "number"], [">=", ["get", "pop"], 0], ["<=", ["get", "pop"], 15]],
                      ["step", ["get", "pop"], "#ff0000", 10, "#00ff00", 20, "#0000ff"],
                      "#808080"
                    ]
                  }
                }
              ]
            }
            """;

        using var converted = JsonDocument.Parse(MapLibreToGeoServicesConverter.Convert(styleJson, Polygons));
        var breaks = converted.RootElement.GetProperty("renderer").GetProperty("classBreakInfos");
        breaks.GetArrayLength().Should().Be(2);
        breaks[0].GetProperty("classMaxValue").GetDouble().Should().BeLessThan(10d);
        breaks[1].GetProperty("classMaxValue").GetDouble().Should().Be(15d);
    }

    private static SKColor EvaluateFillColor(string styleJson, double? value)
    {
        var fill = StyleTranslator.ParseStyleLayers(styleJson).Single(layer => layer.Type == "fill");
        return ExpressionEvaluator.EvaluateColor(
            fill.Paint!["fill-color"],
            Properties(value),
            RenderZoom.NotDerivable("class breaks do not depend on zoom"));
    }

    private static ImmutableDictionary<string, object?> Properties(double? value)
        => value is null
            ? ImmutableDictionary<string, object?>.Empty
            : ImmutableDictionary<string, object?>.Empty.Add("pop", value.Value);

    private static double[] ReadClassMaxima(string drawingInfoJson)
    {
        using var document = JsonDocument.Parse(drawingInfoJson);
        return document.RootElement.GetProperty("renderer").GetProperty("classBreakInfos")
            .EnumerateArray()
            .Select(info => info.GetProperty("classMaxValue").GetDouble())
            .ToArray();
    }
}
