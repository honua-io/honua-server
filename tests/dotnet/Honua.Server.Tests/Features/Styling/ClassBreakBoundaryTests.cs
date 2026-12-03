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
            ClassBreaksDrawingInfo.Replace("\"classMaxValue\": 5,", "\"classMaxValue\": 0.1,", StringComparison.Ordinal));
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

    private static SKColor EvaluateFillColor(string styleJson, double value)
    {
        var fill = StyleTranslator.ParseStyleLayers(styleJson).Single(layer => layer.Type == "fill");
        return ExpressionEvaluator.EvaluateColor(
            fill.Paint!["fill-color"],
            ImmutableDictionary<string, object?>.Empty.Add("pop", value),
            RenderZoom.NotDerivable("class breaks do not depend on zoom"));
    }

    private static double[] ReadClassMaxima(string drawingInfoJson)
    {
        using var document = JsonDocument.Parse(drawingInfoJson);
        return document.RootElement.GetProperty("renderer").GetProperty("classBreakInfos")
            .EnumerateArray()
            .Select(info => info.GetProperty("classMaxValue").GetDouble())
            .ToArray();
    }
}
