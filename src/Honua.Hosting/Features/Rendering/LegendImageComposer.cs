// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static class LegendImageComposer
{
    private const float EntryGap = 4f;
    private const float SwatchLabelGap = 6f;
    private const float LabelFontSize = 12f;
    private const float MaxLabelWidth = 320f;
    private const float OuterPadding = 4f;

    internal readonly record struct LegendImageEntry(MapLibreStyleLayer StyleLayer, LegendClass Class);

    internal static bool IsRenderableStyleLayer(MapLibreStyleLayer styleLayer)
        => styleLayer.Type is "fill" or "line" or "circle";

    internal static bool SupportsStylePlan(RasterMapRenderingPipeline.RasterStylePlan stylePlan)
        => stylePlan.StyleLayers.Length == 0 || stylePlan.StyleLayers.Any(IsRenderableStyleLayer);

    internal static byte[] Compose(
        IReadOnlyList<LegendImageEntry> entries,
        MetadataV2GeometryType geometryType,
        int swatchWidth,
        int swatchHeight,
        SKEncodedImageFormat format = SKEncodedImageFormat.Png)
        => ComposeRows(entries.Select(entry => entry.Class.Label).ToArray(), swatchWidth, swatchHeight,
            (canvas, index) => SkiaMapRenderer.DrawLegendSwatch(canvas, entries[index].StyleLayer,
                geometryType, swatchWidth, swatchHeight, entries[index].Class.Properties), format);

    internal static byte[] ComposeSwatches(
        IReadOnlyList<(string Label, byte[] Png)> entries,
        int swatchWidth,
        int swatchHeight)
        => ComposeRows(entries.Select(entry => entry.Label).ToArray(), swatchWidth, swatchHeight,
            (canvas, index) =>
            {
                using var bitmap = SKBitmap.Decode(entries[index].Png)
                    ?? throw new InvalidOperationException("Unable to decode a legend swatch.");
                canvas.DrawBitmap(bitmap, new SKRect(0, 0, swatchWidth, swatchHeight));
            }, SKEncodedImageFormat.Png);

    private static byte[] ComposeRows(
        string[] labels,
        int swatchWidth,
        int swatchHeight,
        Action<SKCanvas, int> drawSwatch,
        SKEncodedImageFormat format)
    {
        using var font = TryCreateLabelFont();
        var dimensions = Measure(labels, swatchWidth, swatchHeight, font);
        var rowHeight = GetRowHeight(swatchHeight, font);

        using var surface = SKSurface.Create(
            new SKImageInfo(dimensions.Width, dimensions.Height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException(
                $"Skia failed to allocate a render surface for the legend at {dimensions.Width}x{dimensions.Height}.");

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        using var textPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };

        for (var i = 0; i < labels.Length; i++)
        {
            var rowTop = OuterPadding + (i * rowHeight);

            canvas.Save();
            canvas.Translate(OuterPadding, rowTop);
            drawSwatch(canvas, i);
            canvas.Restore();

            if (font is null)
            {
                continue;
            }

            var baseline = rowTop + (swatchHeight / 2f) + (font.Size / 2f) - font.Metrics.Descent / 2f;
            canvas.DrawText(
                labels[i],
                OuterPadding + swatchWidth + SwatchLabelGap,
                baseline,
                SKTextAlign.Left,
                font,
                textPaint);
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(format, 100);
        return data?.ToArray()
            ?? throw new InvalidOperationException("Skia failed to encode the legend image.");
    }

    internal static (int Width, int Height) Measure(
        IReadOnlyList<LegendImageEntry> entries,
        int swatchWidth,
        int swatchHeight)
    {
        using var font = TryCreateLabelFont();
        return Measure(entries.Select(entry => entry.Class.Label).ToArray(), swatchWidth, swatchHeight, font);
    }

    private static (int Width, int Height) Measure(
        string[] labels,
        int swatchWidth,
        int swatchHeight,
        SKFont? font)
    {
        var labelWidth = 0f;
        if (font is not null)
        {
            foreach (var label in labels)
            {
                labelWidth = Math.Max(labelWidth, Math.Min(font.MeasureText(label), MaxLabelWidth));
            }
        }

        var rawWidth = Math.Ceiling(
            (OuterPadding * 2) + (double)swatchWidth + (labelWidth > 0 ? SwatchLabelGap + labelWidth : 0));
        var rawHeight = Math.Ceiling(
            (OuterPadding * 2) + ((double)GetRowHeight(swatchHeight, font) * labels.Length));

        return (ToBoundedPixelDimension(rawWidth), ToBoundedPixelDimension(rawHeight));
    }

    private static int ToBoundedPixelDimension(double dimension)
    {
        if (!double.IsFinite(dimension) || dimension > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(dimension), "Legend image dimensions exceed supported bounds.");
        }

        return Math.Max((int)dimension, 1);
    }

    private static float GetRowHeight(int swatchHeight, SKFont? font)
        => Math.Max(swatchHeight, font is null ? 0f : font.Size) + EntryGap;

    private static SKFont? TryCreateLabelFont()
    {
        try
        {
            var typeface = RenderingTypeface.Default;
            return typeface is null ? null : new SKFont(typeface, LabelFontSize);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TypeInitializationException or DllNotFoundException)
        {
            // Missing Lambda font support drops the label and still renders the swatch, which is why this failure returns no font.
            return null;
        }
    }
}
