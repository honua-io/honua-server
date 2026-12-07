// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Category", "Unit")]
[Trait("Component", "Styling")]
public sealed class PictureMarkerClassBreakTests
{
    private static readonly StyleLayerDescriptor Points = new(1, "points", MetadataV2GeometryType.Point);
    private static readonly RenderZoom NoZoom = RenderZoom.NotDerivable("test");

    private const string ClassBreaksWithDefault = """
        {
          "renderer": {
            "type": "classBreaks",
            "field": "mag",
            "minValue": 0,
            "defaultSymbol": { "type": "esriPMS", "url": "https://example.com/default.png", "width": 16, "height": 16 },
            "classBreakInfos": [
              { "classMinValue": 0,   "classMaxValue": 100, "symbol": { "type": "esriPMS", "url": "https://example.com/low.png",  "width": 16, "height": 16 } },
              { "classMinValue": 150, "classMaxValue": 200, "symbol": { "type": "esriPMS", "url": "https://example.com/high.png", "width": 16, "height": 16 } }
            ]
          }
        }
        """;

    private const string ClassBreaksNoDefault = """
        {
          "renderer": {
            "type": "classBreaks",
            "field": "mag",
            "minValue": 0,
            "classBreakInfos": [
              { "classMinValue": 0,   "classMaxValue": 100, "symbol": { "type": "esriPMS", "url": "https://example.com/low.png",  "width": 16, "height": 16 } },
              { "classMinValue": 150, "classMaxValue": 200, "symbol": { "type": "esriPMS", "url": "https://example.com/high.png", "width": 16, "height": 16 } }
            ]
          }
        }
        """;

    private const string UniqueValueNoDefault = """
        {
          "renderer": {
            "type": "uniqueValue",
            "field1": "kind",
            "uniqueValueInfos": [
              { "value": "A", "symbol": { "type": "esriPMS", "url": "https://example.com/a.png", "width": 16, "height": 16 } },
              { "value": "B", "symbol": { "type": "esriPMS", "url": "https://example.com/b.png", "width": 16, "height": 16 } }
            ]
          }
        }
        """;

    [UnitTheory]
    [InlineData(-5d, "layer-1-pms-2")]
    [InlineData(0d, "layer-1-pms-0")]
    [InlineData(50d, "layer-1-pms-0")]
    [InlineData(100d, "layer-1-pms-0")]
    [InlineData(125d, "layer-1-pms-2")]
    [InlineData(150d, "layer-1-pms-2")]
    [InlineData(175d, "layer-1-pms-1")]
    [InlineData(200d, "layer-1-pms-1")]
    [InlineData(250d, "layer-1-pms-2")]
    [InlineData(null, "layer-1-pms-2")]
    public void PictureMarkerClassBreaks_WithDefault_RoutesOutOfRangeGapAndNullToDefault(double? value, string expectedImage)
    {
        using var doc = JsonDocument.Parse(ClassBreaksWithDefault);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        var layer = StyleTranslator.ParseStyleLayers(styleJson).Single(item => item.Type == "symbol");
        layer.Filter.Should().BeNull();
        var resolved = ExpressionEvaluator.Evaluate(layer.Layout!["icon-image"], Props("mag", value), NoZoom);
        resolved.Should().Be(expectedImage);
    }

    [UnitTheory]
    [InlineData(0d)]
    [InlineData(50d)]
    [InlineData(100d)]
    [InlineData(175d)]
    [InlineData(200d)]
    public void PictureMarkerClassBreaks_WithoutDefault_IncludesClassifiedValues(double value)
    {
        using var doc = JsonDocument.Parse(ClassBreaksNoDefault);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        var layer = StyleTranslator.ParseStyleLayers(styleJson).Single(item => item.Type == "symbol");
        layer.Filter.Should().NotBeNull();
        ExpressionEvaluator.Evaluate(layer.Filter!.Value, Props("mag", value), NoZoom).Should().Be(true);
    }

    [UnitTheory]
    [InlineData(-5d)]
    [InlineData(125d)]
    [InlineData(150d)]
    [InlineData(250d)]
    [InlineData(null)]
    public void PictureMarkerClassBreaks_WithoutDefault_ExcludesOutOfRangeGapAndNull(double? value)
    {
        using var doc = JsonDocument.Parse(ClassBreaksNoDefault);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        var layer = StyleTranslator.ParseStyleLayers(styleJson).Single(item => item.Type == "symbol");
        layer.Filter.Should().NotBeNull();
        ExpressionEvaluator.Evaluate(layer.Filter!.Value, Props("mag", value), NoZoom).Should().Be(false);
    }

    [UnitTest]
    public void PictureMarkerClassBreaks_RoundTrip_PreservesRangeAndDefaultSymbol()
    {
        using var doc = JsonDocument.Parse(ClassBreaksWithDefault);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        using var roundTrip = JsonDocument.Parse(MapLibreToGeoServicesConverter.Convert(styleJson, Points));
        var renderer = roundTrip.RootElement.GetProperty("renderer");
        renderer.GetProperty("type").GetString().Should().Be("classBreaks");
        renderer.GetProperty("minValue").GetDouble().Should().Be(0d);
        renderer.GetProperty("classBreakInfos").EnumerateArray().Last().GetProperty("classMaxValue").GetDouble().Should().Be(200d);
        renderer.GetProperty("defaultSymbol").GetProperty("url").GetString().Should().Be("https://example.com/default.png");
    }

    [UnitTheory]
    [InlineData("A")]
    [InlineData("B")]
    public void PictureMarkerUniqueValue_WithoutDefault_IncludesClassifiedValues(string value)
    {
        using var doc = JsonDocument.Parse(UniqueValueNoDefault);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        var layer = StyleTranslator.ParseStyleLayers(styleJson).Single(item => item.Type == "symbol");
        layer.Filter.Should().NotBeNull();
        ExpressionEvaluator.Evaluate(layer.Filter!.Value, Props("kind", value), NoZoom).Should().Be(true);
    }

    [UnitTheory]
    [InlineData("C")]
    [InlineData(null)]
    public void PictureMarkerUniqueValue_WithoutDefault_ExcludesUnclassifiedValues(string? value)
    {
        using var doc = JsonDocument.Parse(UniqueValueNoDefault);
        string styleJson = GeoServicesToMapLibreConverter.Convert(doc.RootElement, Points);

        var layer = StyleTranslator.ParseStyleLayers(styleJson).Single(item => item.Type == "symbol");
        layer.Filter.Should().NotBeNull();
        ExpressionEvaluator.Evaluate(layer.Filter!.Value, Props("kind", value), NoZoom).Should().Be(false);
        ExpressionEvaluator.Evaluate(layer.Layout!["icon-image"], Props("kind", value), NoZoom).Should().Be(string.Empty);
    }

    private static ImmutableDictionary<string, object?> Props(string field, object? value)
        => value is null
            ? ImmutableDictionary<string, object?>.Empty
            : ImmutableDictionary<string, object?>.Empty.Add(field, value);
}
