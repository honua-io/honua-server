// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public class SymbolLayerRenderingTests
{
    private const int Size = 64;
    private const int Center = Size / 2;

    [UnitTest]
    public void RenderLayerToCanvas_WellKnownSquareMark_DrawsTheSquareInItsColor()
    {
        using var bitmap = RenderPoint(
            """[{"id":"m","type":"symbol","layout":{"icon-image":"honua-mark-square","icon-size":1},"paint":{"icon-color":"#00ff00"}}]""");

        bitmap.GetPixel(Center, Center).Should().Be(SKColors.Lime);
        bitmap.GetPixel(Center + 6, Center + 6).Should().Be(SKColors.Lime, "a 16 px square covers its corners, a circle would not");
    }

    [UnitTheory]
    [InlineData("honua-mark-triangle")]
    [InlineData("honua-mark-star")]
    [InlineData("honua-mark-cross")]
    [InlineData("honua-mark-x")]
    public void RenderLayerToCanvas_WellKnownMarks_DrawAtTheFeature(string iconImage)
    {
        using var bitmap = RenderPoint(
            $$$"""[{"id":"m","type":"symbol","layout":{"icon-image":"{{{iconImage}}}","icon-size":1},"paint":{"icon-color":"#00ff00"}}]""");

        bitmap.GetPixel(Center, Center).Green.Should().BeGreaterThan(200);
    }

    [UnitTheory]
    [InlineData("https://example.test/pin.png")]
    [InlineData("layer-7-picture-0")]
    public void RenderLayerToCanvas_GraphicTheRendererCannotDraw_DrawsAVisibleDefaultMarker(string iconImage)
    {
        using var bitmap = RenderPoint(
            $$$"""[{"id":"g","type":"symbol","layout":{"icon-image":"{{{iconImage}}}"}}]""");

        bitmap.GetPixel(Center, Center).Alpha.Should().Be(255);
    }

    [UnitTest]
    public void RenderLayerToCanvas_LabelOnlyStyle_StillDrawsThePoint()
    {
        using var bitmap = RenderPoint(
            """[{"id":"l","type":"symbol","layout":{"text-field":["get","name"]}}]""");

        bitmap.GetPixel(Center, Center).Alpha.Should().Be(255);
    }

    [UnitTheory]
    [InlineData("""[{"id":"l","type":"symbol","layout":{"text-field":"x","visibility":"none"}}]""")]
    [InlineData("""[{"id":"l","type":"symbol","minzoom":14,"layout":{"text-field":"x"}}]""")]
    [InlineData("""[{"id":"l","type":"symbol","filter":["==",["get","kind"],"park"],"layout":{"text-field":"x"}}]""")]
    public void RenderLayerToCanvas_LabelOnlyStyleThatLabelsNothing_DrawsNoDefaultMarker(string styleJson)
    {
        using var bitmap = RenderPoint(styleJson);

        bitmap.GetPixel(Center, Center).Alpha.Should().Be(0, "the label layer is hidden, out of zoom or filters the feature out");
    }

    [UnitTest]
    public void RenderLayerToCanvas_TransparentGraphic_DrawsNoDefaultMarker()
    {
        using var bitmap = RenderPoint(
            """[{"id":"s","type":"symbol","layout":{"icon-image":"https://example.test/pin.png"},"paint":{"icon-opacity":0}}]""");

        bitmap.GetPixel(Center, Center).Alpha.Should().Be(0, "the author made the graphic fully transparent");
    }

    private static SKBitmap RenderPoint(string styleJson)
    {
        var styleLayers = StyleTranslator.ParseStyleLayers(styleJson);
        var bitmap = new SKBitmap(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        var point = Feature.Create(1, TestGeometries.WkbPoint(Center, Center), ImmutableDictionary<string, object?>.Empty);

        RasterMapRenderingPipeline.RenderLayerToCanvas(
            canvas,
            [point],
            styleLayers,
            static (x, y) => new SKPoint((float)x, (float)y),
            MetadataV2GeometryType.Point,
            RenderZoom.At(10));

        canvas.Flush();
        return bitmap;
    }
}
