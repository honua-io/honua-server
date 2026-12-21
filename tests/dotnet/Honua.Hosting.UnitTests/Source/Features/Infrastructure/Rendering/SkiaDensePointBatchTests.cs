// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public class SkiaDensePointBatchTests
{
    [UnitTheory]
    [InlineData(1024, null, 1f)]
    [InlineData(1025, null, 1f)]
    [InlineData(1535, "#B7FF0000", 2f)]
    [InlineData(1536, "#B7FF0000", 1f)]
    public void DrawCircles_DensePages_PreserveClippedCentersAndStrokeOrder(int kept, string? strokeColor, float scale)
    {
        var style = new ResolvedCircleStyle
        {
            Radius = 2.75f,
            FillColor = SKColors.Blue.WithAlpha(138),
            StrokeColor = strokeColor is null ? null : SKColor.Parse(strokeColor),
            StrokeWidth = 2
        };
        using var expected = new SKBitmap((int)(190 * scale), (int)(130 * scale));
        using var actual = new SKBitmap(expected.Info);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);
        reference.Scale(scale);
        canvas.Scale(scale);
        using var batch = new PointDrawBatch(2048, static (x, y) => new SKPoint((float)x, (float)y));
        foreach (var length in new[] { kept, 3 })
        {
            var points = Enumerable.Range(0, length)
                .Select(i => new SKPoint(i % 48 * 4 - 0.25f, i / 48 * 4 + 0.5f)).ToArray();
            DrawReference(reference, points, style);
            canvas.Clear(SKColors.Transparent);
            for (var i = 0; i < 2048; i++)
            {
                var point = points[i % length];
                batch.AddPoint(point.X, point.Y);
            }

            batch.DrawCircles(canvas, 2048, style);
            Assert.Equal(expected.Pixels, actual.Pixels);
        }
    }

    private static void DrawReference(SKCanvas canvas, SKPoint[] points, ResolvedCircleStyle style)
    {
        canvas.Clear(SKColors.Transparent);
        var diameter = style.Radius * 2;
        if (style.StrokeColor is { } color)
        {
            using var stroke = SkiaFeatureDrawing.CreateBatchedCirclePaint(color, diameter + style.StrokeWidth);
            canvas.DrawPoints(SKPointMode.Points, points, stroke);
        }

        using var fill = SkiaFeatureDrawing.CreateBatchedCirclePaint(style.FillColor, diameter);
        canvas.DrawPoints(SKPointMode.Points, points, fill);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("#FF0000")]
    public void DrawCircles_DensePage_AvoidsFullSizeCopy(string? strokeColor)
    {
        var style = new ResolvedCircleStyle
        {
            Radius = 2,
            FillColor = SKColors.Blue,
            StrokeColor = strokeColor is null ? null : SKColor.Parse(strokeColor),
            StrokeWidth = 1
        };
        using var bitmap = new SKBitmap(256, 256);
        using var canvas = new SKCanvas(bitmap);
        using var batch = new PointDrawBatch(10_000, static (x, y) => new SKPoint((float)x, (float)y));
        DrawPage();
        var before = GC.GetAllocatedBytesForCurrentThread();
        DrawPage();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        bytes.Should().BeLessThan(16 * 1024, "a dense page can submit the retained points in bounded groups");

        void DrawPage()
        {
            for (var i = 0; i < 10_000; i++)
            {
                var index = i % 9_411;
                batch.AddPoint(index % 100 * 2, index / 100 * 2);
            }

            batch.DrawCircles(canvas, 10_000, style);
        }
    }
}
