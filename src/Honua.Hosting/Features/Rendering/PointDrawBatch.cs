// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using Honua.Core.Features.FeatureStore.Domain;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

// Reuse one screen-space buffer across ordered pages. Wait for the source row count
// before generalizing, since null geometries and a short final page affect the threshold.
internal sealed class PointDrawBatch(int capacity, Func<double, double, SKPoint> transform) : IDisposable
{
    // Below six circles, the setup and copy cost can exceed the savings in native calls.
    private const int MinimumFillGroupSize = 6;
    private const int SmallestPooledGroup = 16;
    private const int DenseGroupSize = 1024;
    private SKPoint[] _points = ArrayPool<SKPoint>.Shared.Rent(Math.Min(capacity, RasterMapRenderingPipeline.MaxFeaturesPerLayer));
    private int _count;

    internal int Capacity => _points.Length;

    private int StreamPageSize { get; init; }

    // The page size is an upper bound. Keep a small buffer during the read
    // and grow directly to a full page when the first group overflows.
    internal static PointDrawBatch ForStream(int pageSize, Func<double, double, SKPoint> transform) =>
        new(SmallestPooledGroup, transform)
        {
            StreamPageSize = Math.Min(pageSize, RasterMapRenderingPipeline.MaxFeaturesPerLayer)
        };

    internal void AddFeatures(IReadOnlyList<Feature> features)
    {
        foreach (var feature in features)
        {
            AddGeometry(feature.Geometry);
        }
    }

    internal void AddGeometry(ReadOnlySpan<byte> geometry)
    {
        if (WkbToSkiaConverter.TryConvertPoint(geometry, transform, out var point))
        {
            Add(point);
            return;
        }

        if (geometry.Length < 5)
        {
            return;
        }

        var result = WkbToSkiaConverter.Convert(geometry.ToArray(), transform);
        try
        {
            if (result.Points is not { Length: > 0 } convertedPoints)
            {
                return;
            }

            foreach (var member in convertedPoints)
            {
                Add(member);
            }
        }
        finally
        {
            result.Path?.Dispose();
        }
    }

    internal void AddPoint(double x, double y) => Add(transform(x, y));

    internal void DrawDefaults(SKCanvas canvas, int sourceCount, SKPaint fill)
    {
        var count = FinishPage(canvas, sourceCount, SkiaFeatureDrawing.PointGeneralizationPixels);
        if (count > 0)
        {
            DrawPoints(canvas, new ArraySegment<SKPoint>(_points, 0, count), fill);
        }
    }

    internal static float CircleCellSize(ResolvedCircleStyle style)
    {
        // Both a retained point and the database centroid can lie near the opposite corner.
        var cellSize = style.FillColor.Alpha == byte.MaxValue && (style.StrokeColor is null || style.StrokeWidth <= 0)
            ? style.Radius / 2f
            : style.Radius;
        return Math.Max(SkiaFeatureDrawing.PointGeneralizationPixels, cellSize);
    }

    internal void DrawCircles(SKCanvas canvas, int sourceCount, ResolvedCircleStyle style)
    {
        var count = FinishPage(canvas, sourceCount, CircleCellSize(style));
        if (count == 0)
        {
            return;
        }

        var points = _points.AsSpan(0, count);
        var dense = sourceCount >= SkiaFeatureDrawing.PointGeneralizationThreshold && (count * 20L) <= (sourceCount * 19L);
        if (!dense && !CanGroupFills(canvas, points, style))
        {
            DrawIndividualCircles(canvas, points, style);
            return;
        }

        if (dense || count == _points.Length || count < SmallestPooledGroup)
        {
            ArraySegment<SKPoint> drawable = count < DenseGroupSize && count != _points.Length
                ? points.ToArray()
                : new ArraySegment<SKPoint>(_points, 0, count);
            DrawBatchedCircles(canvas, drawable, style);
            return;
        }

        DrawFillGroups(canvas, points, style);
    }

    internal static void DrawProjectedCircles(SKCanvas canvas, SKPoint[] points, ResolvedCircleStyle style)
    {
        if (points.Length >= SkiaFeatureDrawing.PointGeneralizationThreshold || CanGroupFills(canvas, points, style))
        {
            var drawable = Array.TrueForAll(points, IsFinite) ? points : Array.FindAll(points, IsFinite);
            if (drawable.Length > 0)
            {
                DrawBatchedCircles(canvas, drawable, style);
            }
        }
        else
        {
            DrawIndividualCircles(canvas, points, style);
        }
    }

    // Round-capped points can rasterize differently for scaled, fractional or large circles.
    private static bool CanGroupFills(SKCanvas canvas, ReadOnlySpan<SKPoint> points, ResolvedCircleStyle style)
        => points.Length >= MinimumFillGroupSize && style.StrokeColor is null
            && style.Radius is >= 1 and <= 8 && float.IsInteger(style.Radius)
            && canvas.TotalMatrix.IsIdentity;

    // One non-finite coordinate (including POINT EMPTY) can discard an entire DrawPoints call.
    private static bool IsFinite(SKPoint point) => float.IsFinite(point.X) && float.IsFinite(point.Y);

    private static void DrawFillGroups(SKCanvas canvas, ReadOnlySpan<SKPoint> points, ResolvedCircleStyle style)
    {
        using var paint = SkiaFeatureDrawing.CreateBatchedCirclePaint(style.FillColor, style.Radius * 2f);
        var groupSize = points.Length >= 32 ? 32 : SmallestPooledGroup;
        var grouped = points.Length - points.Length % groupSize;
        points = OpaqueCirclePainter.TryDraw(canvas, points[..grouped], style) is not null
            ? points[grouped..]
            : DrawFullGroups(points, groupSize, (canvas, paint));
        paint.Style = SKPaintStyle.Fill;
        foreach (var point in points)
        {
            canvas.DrawCircle(point, style.Radius, paint);
        }
    }

    private static void DrawBatchedCircles(SKCanvas canvas, ArraySegment<SKPoint> drawable, ResolvedCircleStyle style)
    {
        if (OpaqueCirclePainter.TryDraw(canvas, drawable, style) is not null)
        {
            return;
        }

        if (style.StrokeColor is { } color && style.StrokeWidth > 0)
        {
            using var stroke = SkiaFeatureDrawing.CreateBatchedCirclePaint(
                color, Math.Max(1f, (style.Radius * 2f) + style.StrokeWidth));
            DrawPoints(canvas, drawable, stroke);
        }

        using var fill = SkiaFeatureDrawing.CreateBatchedCirclePaint(style.FillColor, Math.Max(1f, style.Radius * 2f));
        DrawPoints(canvas, drawable, fill);
    }

    private static void DrawPoints(SKCanvas canvas, ArraySegment<SKPoint> points, SKPaint paint)
    {
        if (points.Array is { } array && points.Count == array.Length)
        {
            canvas.DrawPoints(SKPointMode.Points, array, paint);
            return;
        }

        var tail = DrawFullGroups(points.AsSpan(), DenseGroupSize, (canvas, paint));
        if (!tail.IsEmpty)
        {
            canvas.DrawPoints(SKPointMode.Points, tail.ToArray(), paint);
        }
    }

    // DrawPoints consumes the entire array. Submit only full groups in order,
    // then leave the exact tail to the caller so no stale symbols are drawn.
    private static ReadOnlySpan<SKPoint> DrawFullGroups(
        ReadOnlySpan<SKPoint> points, int size, (SKCanvas Canvas, SKPaint Paint) target)
    {
        if (points.Length < size)
        {
            return points;
        }

        var group = ArrayPool<SKPoint>.Shared.Rent(size);
        try
        {
            while (points.Length >= group.Length)
            {
                points[..group.Length].CopyTo(group);
                target.Canvas.DrawPoints(SKPointMode.Points, group, target.Paint);
                points = points[group.Length..];
            }
        }
        finally
        {
            ArrayPool<SKPoint>.Shared.Return(group);
        }

        return points;
    }

    private static void DrawIndividualCircles(SKCanvas canvas, ReadOnlySpan<SKPoint> points, ResolvedCircleStyle style)
    {
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, Color = style.FillColor, IsAntialias = true };
        var radius = style.Radius;
        Draw(points, fill);

        if (style.StrokeColor is { } color && style.StrokeWidth > 0)
        {
            using var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = color,
                StrokeWidth = style.StrokeWidth,
                IsAntialias = true
            };

            Draw(points, stroke);
        }

        void Draw(ReadOnlySpan<SKPoint> locations, SKPaint paint)
        {
            foreach (var point in locations)
            {
                canvas.DrawCircle(point, radius, paint);
            }
        }
    }

    private void Add(SKPoint point)
    {
        if (!IsFinite(point))
        {
            return;
        }

        if (Capacity == _count)
        {
            var larger = ArrayPool<SKPoint>.Shared.Rent(Math.Max(_count * 2, StreamPageSize));
            _points.CopyTo(larger, 0);
            ArrayPool<SKPoint>.Shared.Return(_points);
            _points = larger;
        }

        _points[_count++] = point;
    }

    private int FinishPage(SKCanvas canvas, int sourceCount, float cellSize)
    {
        var count = _count;
        _count = 0;
        if (count == 0 || sourceCount < SkiaFeatureDrawing.PointGeneralizationThreshold)
        {
            return count;
        }

        using var cells = new PointCellSet(canvas.DeviceClipBounds, cellSize);
        var kept = 0;
        for (var i = 0; i < count; i++)
        {
            var point = _points[i];
            if (cells.Add(point))
            {
                _points[kept++] = point;
            }
        }

        return kept;
    }

    public void Dispose()
    {
        if (_points.Length > 0)
        {
            ArrayPool<SKPoint>.Shared.Return(_points);
            _points = [];
        }
    }
}
