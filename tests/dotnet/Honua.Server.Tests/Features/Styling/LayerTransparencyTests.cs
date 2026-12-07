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

[Trait("Component", "Styling")]
public sealed class LayerTransparencyTests
{
    private static readonly RenderZoom AnyZoom = RenderZoom.NotDerivable("transparency does not depend on zoom");

    [UnitTest]
    public void GeoServicesToMapLibre_HalfTransparentPolygon_DrawsFillAndOutlineAtHalfOpacity()
    {
        var layers = Convert(MetadataV2GeometryType.Polygon, """
            {
              "transparency": 50,
              "renderer": { "type": "simple", "symbol": {
                "type": "esriSFS", "style": "esriSFSSolid", "color": [255, 0, 0, 255],
                "outline": { "type": "esriSLS", "style": "esriSLSSolid", "color": [0, 0, 0, 255], "width": 1 } } }
            }
            """);

        var fill = StyleTranslator.ResolveFillStyle(layers.Single(layer => layer.Type == "fill"), ImmutableDictionary<string, object?>.Empty, AnyZoom);
        var outline = StyleTranslator.ResolveLineStyle(layers.Single(layer => layer.Type == "line"), ImmutableDictionary<string, object?>.Empty, AnyZoom);

        ((int)fill.FillColor.Alpha).Should().BeInRange(127, 128);
        outline.LineOpacity.Should().BeApproximately(0.5f, 1e-6f);
    }

    [UnitTest]
    public void GeoServicesToMapLibre_TransparencyOnClassifiedPoints_FadesFillAndStroke()
    {
        var layers = Convert(MetadataV2GeometryType.Point, """
            {
              "transparency": 25,
              "renderer": { "type": "uniqueValue", "field1": "kind",
                "uniqueValueInfos": [ { "value": "a", "symbol": { "type": "esriSMS", "color": [255, 0, 0, 255], "size": 8,
                  "outline": { "color": [0, 0, 0, 255], "width": 1 } } } ] }
            }
            """);

        var paint = layers.Single().Paint!;
        ExpressionEvaluator.EvaluateFloat(paint["circle-opacity"], ImmutableDictionary<string, object?>.Empty, AnyZoom)
            .Should().BeApproximately(0.75f, 1e-6f);
        ExpressionEvaluator.EvaluateFloat(paint["circle-stroke-opacity"], ImmutableDictionary<string, object?>.Empty, AnyZoom)
            .Should().BeApproximately(0.75f, 1e-6f);
    }

    [UnitTest]
    public void GeoServicesToMapLibre_NullFillWithTransparency_StaysInvisible()
    {
        var layers = Convert(MetadataV2GeometryType.Polygon, """
            { "transparency": 40, "renderer": { "type": "simple", "symbol": { "type": "esriSFS", "style": "esriSFSNull", "color": [0, 0, 0, 255] } } }
            """);

        var fill = StyleTranslator.ResolveFillStyle(layers.Single(layer => layer.Type == "fill"), ImmutableDictionary<string, object?>.Empty, AnyZoom);

        fill.FillColor.Alpha.Should().Be(0);
    }

    [UnitTest]
    public void GeoServicesToMapLibre_NoTransparency_LeavesOpacityUnset()
    {
        var layers = Convert(MetadataV2GeometryType.LineString, """
            { "transparency": 0, "renderer": { "type": "simple", "symbol": { "type": "esriSLS", "color": [0, 0, 255, 255], "width": 2 } } }
            """);

        layers.Single().Paint!.Should().NotContainKey("line-opacity");
    }

    private static MapLibreStyleLayer[] Convert(MetadataV2GeometryType geometryType, string drawingInfoJson)
    {
        using var drawingInfo = JsonDocument.Parse(drawingInfoJson);
        string styleJson = GeoServicesToMapLibreConverter.Convert(drawingInfo.RootElement, new StyleLayerDescriptor(1, "layer", geometryType));
        return StyleTranslator.ParseStyleLayers(styleJson);
    }
}
