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
    private SKPoint[] _points = ArrayPool<SKPoint>.Shared.Rent(Math.Min(capacity, RasterMapRenderingPipeline.MaxFeaturesPerLayer));
    private int _count;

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
        }
    }

    internal void AddPoint(double x, double y) => Add(transform(x, y));

    internal void DrawDefaults(SKCanvas canvas, int sourceCount, SKPaint fill)
    {
        var count = FinishPage(canvas, sourceCount, SkiaFeatureDrawing.PointGeneralizationPixels);
        if (count > 0)
        {
            SkiaFeatureDrawing.DrawPointBatch(canvas, _points, count, fill);
        }
    }

    internal void DrawCircles(SKCanvas canvas, int sourceCount, ResolvedCircleStyle style)
    {
        var count = FinishPage(canvas, sourceCount, Math.Max(SkiaFeatureDrawing.PointGeneralizationPixels, style.Radius));
        if (count == 0)
        {
            return;
        }

        if (sourceCount >= SkiaFeatureDrawing.PointGeneralizationThreshold && (count * 20L) <= (sourceCount * 19L))
        {
            DrawBatchedCircles(canvas, count, style);
        }
        else
        {
            DrawIndividualCircles(canvas, count, style);
        }
    }

    private void DrawBatchedCircles(SKCanvas canvas, int count, ResolvedCircleStyle style)
    {
        var drawable = count == _points.Length ? _points : _points.AsSpan(0, count).ToArray();
        using var fill = SkiaFeatureDrawing.CreateBatchedCirclePaint(style.FillColor, Math.Max(1f, style.Radius * 2f));
        canvas.DrawPoints(SKPointMode.Points, drawable, fill);

        if (style.StrokeColor is { } color && style.StrokeWidth > 0)
        {
            using var stroke = SkiaFeatureDrawing.CreateBatchedCirclePaint(
                color, Math.Max(1f, (style.Radius * 2f) + style.StrokeWidth));
            canvas.DrawPoints(SKPointMode.Points, drawable, stroke);
        }
    }

    private void DrawIndividualCircles(SKCanvas canvas, int count, ResolvedCircleStyle style)
    {
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, Color = style.FillColor, IsAntialias = true };
        SkiaFeatureDrawing.DrawCircleLoop(canvas, _points, count, style.Radius, fill);

        if (style.StrokeColor is { } color && style.StrokeWidth > 0)
        {
            using var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = color,
                StrokeWidth = style.StrokeWidth,
                IsAntialias = true
            };
            SkiaFeatureDrawing.DrawCircleLoop(canvas, _points, count, style.Radius, stroke);
        }
    }

    private void Add(SKPoint point)
    {
        if (_points.Length == _count)
        {
            var larger = ArrayPool<SKPoint>.Shared.Rent(_count * 2);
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
