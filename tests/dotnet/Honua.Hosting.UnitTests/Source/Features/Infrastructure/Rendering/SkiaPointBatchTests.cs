// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public class SkiaPointBatchTests
{
    [UnitTest]
    public void RenderDefaultPoints_FullPage_AvoidsPerFeatureCellAllocations()
    {
        var features = Enumerable.Range(0, 10_000).Select(i => Point(i % 100 * 2, i / 100 * 2)).ToArray();
        using var bitmap = new SKBitmap(256, 256);
        using var canvas = new SKCanvas(bitmap);
        using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(SKColors.Blue, 8);

        SkiaFeatureDrawing.RenderDefaultPoints(canvas, features, Transform, paint);
        var before = GC.GetAllocatedBytesForCurrentThread();
        SkiaFeatureDrawing.RenderDefaultPoints(canvas, features, Transform, paint);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        bytes.Should().BeLessThan(128 * 1024, "a full page can draw with a single 80 KB point array");
    }

    [UnitTest]
    public void RenderDefaultPoints_DensePage_KeepsFirstPointInEachCellAcrossCanvasEdges()
    {
        // Cell size 0.8px. Negative and off-canvas points can overlap the visible area.
        Feature[] first = [Point(-0.7, 8), Point(0.1, 8), Point(25.5, 0), Point(25.6, 0), Point(33.5, 3), Point(0, 33.5)];
        Feature[] later = [Point(-0.2, 8), Point(0.6, 8), Point(25.9, 0), Point(33.1, 3), Point(0, 33.2)];
        var dense = first.Concat(later).Concat(Enumerable.Repeat(first[1], 1024)).ToArray();
        using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(new SKColor(40, 110, 210, 100), 6);
        using var expected = new SKBitmap(32, 32);
        using var actual = new SKBitmap(32, 32);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);
        reference.Clear(SKColors.Transparent);
        canvas.Clear(SKColors.Transparent);

        SkiaFeatureDrawing.RenderDefaultPoints(reference, first, Transform, paint);
        SkiaFeatureDrawing.RenderDefaultPoints(canvas, dense, Transform, paint);
        Assert.Equal(expected.Pixels, actual.Pixels);
        canvas.Clear(SKColors.Transparent);
        SkiaFeatureDrawing.RenderDefaultPoints(canvas, dense, Transform, paint);
        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    [UnitTest]
    public void RenderCirclePoints_AtThreshold_UsesRadiusForFillAndStrokeCells()
    {
        var strokeColor = SKColors.Red.WithAlpha(80);
        var style = new ResolvedCircleStyle { Radius = 4, FillColor = SKColors.Green, StrokeColor = strokeColor };
        var first = Point(4, 7);
        var dense = new[] { first, Point(7, 5), Point(8, 6) }.Concat(Enumerable.Repeat(first, 1021)).ToArray();
        using var expected = new SKBitmap(16, 16);
        using var actual = new SKBitmap(16, 16);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);
        reference.Clear(SKColors.Transparent);
        canvas.Clear(SKColors.Transparent);
        using var fill = SkiaFeatureDrawing.CreateBatchedCirclePaint(style.FillColor, 8);
        using var stroke = SkiaFeatureDrawing.CreateBatchedCirclePaint(strokeColor, 9);
        SKPoint[] visible = [new(4, 7), new(8, 6)];
        reference.DrawPoints(SKPointMode.Points, visible, stroke);
        reference.DrawPoints(SKPointMode.Points, visible, fill);

        SkiaFeatureDrawing.RenderCirclePoints(canvas, dense, Transform, style);

        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    private static Feature Point(double x, double y)
        => Feature.Create(1, TestGeometries.WkbPoint(x, y), ImmutableDictionary<string, object?>.Empty);

    private static SKPoint Transform(double x, double y) => new((float)x, (float)y);
}
