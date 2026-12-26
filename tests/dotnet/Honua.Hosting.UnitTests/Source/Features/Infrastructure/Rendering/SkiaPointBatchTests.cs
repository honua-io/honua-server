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
    public void ForStream_Circles_GrowsOnceAndPreservesPixels()
    {
        var style = new ResolvedCircleStyle { Radius = 3, FillColor = SKColors.Blue.WithAlpha(118) };
        AssertStreamPages((batch, canvas, count) => batch.DrawCircles(canvas, count, style));
    }

    [UnitTest]
    public void ForStream_DefaultPoints_GrowsOnceAndPreservesPixels()
    {
        using var fill = SkiaFeatureDrawing.CreateBatchedCirclePaint(SKColors.Blue.WithAlpha(118), 6);
        AssertStreamPages((batch, canvas, count) => batch.DrawDefaults(canvas, count, fill));
    }

    [UnitTest]
    public void AddGeometry_MultiPoint_DrawsEveryMember()
    {
        // WKB MultiPoint (little-endian) with two points: (20, 30) and (100, 90).
        var wkb = new byte[5 + 4 + 2 * 21];
        wkb[0] = 1;
        BitConverter.TryWriteBytes(wkb.AsSpan(1, 4), 4u);
        BitConverter.TryWriteBytes(wkb.AsSpan(5, 4), 2u);
        WriteWkbPoint(wkb.AsSpan(9, 21), 20d, 30d);
        WriteWkbPoint(wkb.AsSpan(30, 21), 100d, 90d);

        using var bitmap = new SKBitmap(128, 128);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        using var fill = SkiaFeatureDrawing.CreateBatchedCirclePaint(SKColors.Red, 6);
        using var batch = new PointDrawBatch(4, Transform);

        batch.AddGeometry(wkb);
        batch.DrawDefaults(canvas, 1, fill);

        bitmap.GetPixel(20, 30).Alpha.Should().Be(255);
        bitmap.GetPixel(100, 90).Alpha.Should().Be(255);
    }

    private static void WriteWkbPoint(Span<byte> dest, double x, double y)
    {
        dest[0] = 1;
        BitConverter.TryWriteBytes(dest.Slice(1, 4), 1u);
        BitConverter.TryWriteBytes(dest.Slice(5, 8), x);
        BitConverter.TryWriteBytes(dest.Slice(13, 8), y);
    }

    private static void AssertStreamPages(Action<PointDrawBatch, SKCanvas, int> draw)
    {
        const int pageSize = 10_000;
        using var small = new PointDrawBatch(16, Transform);
        using var streamed = PointDrawBatch.ForStream(pageSize, Transform);
        using var full = new PointDrawBatch(pageSize, Transform);
        using var expected = new SKBitmap(256, 256);
        using var actual = new SKBitmap(256, 256);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);

        var initial = streamed.Capacity;
        initial.Should().Be(small.Capacity);
        var expectedCapacity = initial;
        foreach (var count in new[] { 0, 16, initial + 1, pageSize, 2, 0 })
        {
            reference.Clear(SKColors.Transparent);
            canvas.Clear(SKColors.Transparent);
            for (var i = 0; i < count; i++)
            {
                var x = i * 193 % 269 - 4.75;
                var y = i * 19 % 311 - 7.625;
                full.AddPoint(x, y);
                streamed.AddPoint(x, y);
            }

            draw(full, reference, count);
            draw(streamed, canvas, count);
            Assert.Equal(expected.Pixels, actual.Pixels);
            if (count > initial)
            {
                expectedCapacity = full.Capacity;
            }

            streamed.Capacity.Should().Be(expectedCapacity);
        }
    }

    [UnitTheory]
    [InlineData(6, 1)]
    [InlineData(15, 1)]
    [InlineData(16, 1)]
    [InlineData(17, 2)]
    [InlineData(257, 16)]
    public void DrawCircles_ShortFillOnlyPage_SubmitsGroupsOfPoints(int count, int maxOperations)
    {
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(new SKRect(0, 0, 256, 256));
        using var batch = new PointDrawBatch(10_000, Transform);
        for (var i = 0; i < count; i++)
        {
            batch.AddPoint(i % 16 * 10, i / 16 * 10);
        }

        batch.DrawCircles(canvas, count, new ResolvedCircleStyle { Radius = 3, FillColor = SKColors.Green });
        using var picture = recorder.EndRecording();
        picture.ApproximateOperationCount.Should().BeInRange(1, maxOperations);
    }

    [UnitTheory]
    [InlineData(1, 3f, 1f)]
    [InlineData(5, 3f, 1f)]
    [InlineData(6, 3f, 1f)]
    [InlineData(15, 3f, 1f)]
    [InlineData(16, 3f, 1f)]
    [InlineData(17, 3f, 1f)]
    [InlineData(31, 3f, 1f)]
    [InlineData(64, 3f, 1f)]
    [InlineData(65, 3f, 1f)]
    [InlineData(93, 1f, 1f)]
    [InlineData(127, 5.22f, 1f)]
    [InlineData(574, 3f, 1f)]
    [InlineData(130, 8f, 1f)]
    [InlineData(64, 60f, 1f)]
    [InlineData(125, 3f, 2f)]
    [InlineData(1023, 5f, 1f)]
    [InlineData(259, 0.25f, 1f)]
    [InlineData(129, 5.22f, 2f)]
    public void DrawCircles_OverlappingClippedPoints_MatchesIndividualFills(int count, float radius, float scale)
    {
        var style = new ResolvedCircleStyle { Radius = radius, FillColor = SKColors.Blue.WithAlpha(115) };
        using var fill = new SKPaint { Color = style.FillColor, IsAntialias = true };
        using var expected = new SKBitmap(256, 256);
        using var actual = new SKBitmap(256, 256);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);
        reference.Clear(SKColors.Transparent);
        canvas.Clear(SKColors.Transparent);
        reference.Scale(scale);
        canvas.Scale(scale);
        using var batch = new PointDrawBatch(10_000, Transform);
        var points = new SKPoint[count];
        for (var i = 0; i < count; i++)
        {
            var point = i % 32 == 0
                ? new SKPoint(10, 10)
                : new SKPoint(i % 32 * 8.1937f - 0.732f, i / 32 * 7.75f + 0.12345f);
            points[i] = point;
            batch.AddPoint(point.X, point.Y);
            reference.DrawCircle(point, radius, fill);
        }

        batch.DrawCircles(canvas, count, style);
        Assert.Equal(expected.Pixels, actual.Pixels);

        canvas.Clear(SKColors.Transparent);
        PointDrawBatch.DrawProjectedCircles(canvas, points, style);
        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    [UnitTest]
    public void DrawCircles_NonFiniteCoordinates_KeepVisibleNeighbors()
    {
        var style = new ResolvedCircleStyle { Radius = 3, FillColor = SKColors.Blue };
        using var expected = new SKBitmap(128, 128);
        using var actual = new SKBitmap(128, 128);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);
        using var fill = new SKPaint { Color = style.FillColor, IsAntialias = true };
        using var batch = new PointDrawBatch(64, Transform);
        var points = new SKPoint[64];
        reference.Clear(SKColors.Transparent);
        canvas.Clear(SKColors.Transparent);
        for (var i = 0; i < points.Length; i++)
        {
            var point = i switch
            {
                12 => new SKPoint(float.NaN, float.NaN),
                35 => new SKPoint(90, float.PositiveInfinity),
                _ => new SKPoint(i % 8 * 12, i / 8 * 12)
            };
            batch.AddPoint(point.X, point.Y);
            points[i] = point;
            reference.DrawCircle(point, style.Radius, fill);
        }

        batch.DrawCircles(canvas, points.Length, style);
        Assert.Equal(expected.Pixels, actual.Pixels);
        canvas.Clear(SKColors.Transparent);
        PointDrawBatch.DrawProjectedCircles(canvas, points, style);
        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    [UnitTest]
    public void DrawCircles_DensePageWithEmptyPoint_KeepsValidSymbols()
    {
        var style = new ResolvedCircleStyle { Radius = 3, FillColor = SKColors.Blue };
        using var expected = new SKBitmap(64, 64);
        using var actual = new SKBitmap(64, 64);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);
        using var fill = SkiaFeatureDrawing.CreateBatchedCirclePaint(style.FillColor, 6);
        using var batch = new PointDrawBatch(1024, Transform);
        var points = Enumerable.Repeat(new SKPoint(20, 40), 1024).ToArray();
        points[0] = new SKPoint(40, 20);
        points[1] = new SKPoint(float.NaN, float.NaN);
        reference.Clear(SKColors.Transparent);
        canvas.Clear(SKColors.Transparent);
        reference.DrawPoints(SKPointMode.Points, [points[0], points[2]], fill);
        foreach (var point in points)
        {
            batch.AddPoint(point.X, point.Y);
        }

        batch.DrawCircles(canvas, points.Length, style);
        Assert.Equal(expected.Pixels, actual.Pixels);
        reference.Clear(SKColors.Transparent);
        reference.DrawPoints(SKPointMode.Points, [points[0], .. points[2..]], fill);
        canvas.Clear(SKColors.Transparent);
        PointDrawBatch.DrawProjectedCircles(canvas, points, style);
        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    [UnitTest]
    public void DrawCircles_ReusedPage_KeepsOnlyCurrentPointsAndPreservesStrokeOrder()
    {
        var style = new ResolvedCircleStyle { Radius = 3, FillColor = SKColors.Blue, StrokeColor = SKColors.Red };
        using var expected = new SKBitmap(128, 128);
        using var actual = new SKBitmap(128, 128);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);
        using var fill = new SKPaint { Color = style.FillColor, IsAntialias = true };
        using var stroke = new SKPaint { Color = SKColors.Red, Style = SKPaintStyle.Stroke, StrokeWidth = style.StrokeWidth, IsAntialias = true };
        using var batch = new PointDrawBatch(64, Transform);
        reference.Clear(SKColors.Transparent);
        canvas.Clear(SKColors.Transparent);
        for (var i = 0; i < 64; i++)
        {
            batch.AddPoint(20 + i, 30);
            reference.DrawCircle(20 + i, 30, style.Radius, fill);
        }

        for (var i = 0; i < 64; i++)
        {
            reference.DrawCircle(20 + i, 30, style.Radius, stroke);
        }

        batch.DrawCircles(canvas, 64, style);
        Assert.Equal(expected.Pixels, actual.Pixels);
        reference.Clear(SKColors.Transparent);
        canvas.Clear(SKColors.Transparent);
        for (var i = 0; i < 33; i++)
        {
            batch.AddPoint(20 + i, 70);
            reference.DrawCircle(20 + i, 70, style.Radius, fill);
        }

        batch.DrawCircles(canvas, 33, new ResolvedCircleStyle { Radius = 3, FillColor = style.FillColor });
        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    [UnitTest]
    public void RenderDefaultPoints_EmptyPoint_DoesNotEraseOtherFeatures()
    {
        Feature[] visible = [Point(12, 12), Point(24, 20)];
        Feature[] withEmpty = [visible[0], Point(double.NaN, double.NaN), visible[1]];
        using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(SKColors.Blue, 6);
        using var expected = new SKBitmap(32, 32);
        using var actual = new SKBitmap(32, 32);
        using var reference = new SKCanvas(expected);
        using var canvas = new SKCanvas(actual);
        reference.Clear(SKColors.Transparent);
        canvas.Clear(SKColors.Transparent);

        SkiaFeatureDrawing.RenderDefaultPoints(reference, visible, Transform, paint);
        SkiaFeatureDrawing.RenderDefaultPoints(canvas, withEmpty, Transform, paint);
        Assert.Equal(expected.Pixels, actual.Pixels);
    }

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

        bytes.Should().BeLessThan(16 * 1024, "a full page can draw without allocating an 80 KB point array");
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

    [UnitTheory]
    [InlineData(null)]
    [InlineData("#000000")]
    public void RenderCirclePoints_OpaqueDensePage_PreservesCentersAcrossCellDiagonal(string? strokeColor)
    {
        var first = Point(30.01, 30.01);
        var features = Enumerable.Repeat(first, 1023).Append(Point(32.9, 32.9)).ToArray();
        var style = new ResolvedCircleStyle
        {
            Radius = 3,
            FillColor = SKColors.Green,
            StrokeColor = strokeColor is null ? null : SKColor.Parse(strokeColor),
            StrokeWidth = 0
        };
        using var image = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(image);
        canvas.Clear(SKColors.Transparent);

        SkiaFeatureDrawing.RenderCirclePoints(canvas, features, Transform, style);

        image.GetPixel(30, 30).Should().Be(SKColors.Green);
        image.GetPixel(32, 32).Should().Be(SKColors.Green);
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
