// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static class SkiaFeatureDrawing
{
    internal const float PointGeneralizationPixels = 0.8f;
    internal const int PointGeneralizationThreshold = 1024;
    internal const float MaxDashSegments = 10_000f;

    internal static void RenderDefaultPoints(
        SKCanvas canvas,
        IReadOnlyList<Feature> features,
        Func<double, double, SKPoint> transform,
        SKPaint fill)
    {
        if (features.Count == 0)
        {
            return;
        }

        using var points = new PointDrawBatch(features.Count, transform);
        points.AddFeatures(features);
        points.DrawDefaults(canvas, features.Count, fill);
    }

    internal static bool TryRenderBatchedStyleLayer(
        SKCanvas canvas,
        IReadOnlyList<Feature> features,
        MapLibreStyleLayer styleLayer,
        Func<double, double, SKPoint> transform,
        RenderZoom zoom)
    {
        if (!string.Equals(styleLayer.Type, "circle", StringComparison.Ordinal) ||
            styleLayer.Filter is not null ||
            StyleTranslator.CollectReferencedFields([styleLayer]).Length != 0)
        {
            return false;
        }

        var circleStyle = StyleTranslator.ResolveCircleStyle(styleLayer, ImmutableDictionary<string, object?>.Empty, zoom);
        RenderCirclePoints(canvas, features, transform, circleStyle);
        return true;
    }

    internal static void RenderCirclePoints(
        SKCanvas canvas,
        IReadOnlyList<Feature> features,
        Func<double, double, SKPoint> transform,
        ResolvedCircleStyle circleStyle)
    {
        if (features.Count == 0 || circleStyle.Radius <= 0)
        {
            return;
        }

        using var points = new PointDrawBatch(features.Count, transform);
        points.AddFeatures(features);
        points.DrawCircles(canvas, features.Count, circleStyle);
    }

    internal static void RenderStyledFeature(
        SKCanvas canvas,
        Feature feature,
        MapLibreStyleLayer styleLayer,
        Func<double, double, SKPoint> transform,
        RenderZoom zoom)
    {
        var result = WkbToSkiaConverter.Convert(feature.Geometry!, transform);
        try
        {
            switch (styleLayer.Type)
            {
                case "fill":
                    {
                        var fillStyle = StyleTranslator.ResolveFillStyle(styleLayer, feature.Attributes, zoom);
                        using var fillPaint = new SKPaint
                        {
                            Style = SKPaintStyle.Fill,
                            Color = fillStyle.FillColor,
                            IsAntialias = fillStyle.Antialias
                        };

                        if (result.Path != null)
                        {
                            canvas.DrawPath(result.Path, fillPaint);
                        }

                        if (fillStyle.OutlineColor.HasValue && result.Path != null)
                        {
                            using var outlinePaint = new SKPaint
                            {
                                Style = SKPaintStyle.Stroke,
                                Color = fillStyle.OutlineColor.Value,
                                StrokeWidth = fillStyle.OutlineWidth,
                                IsAntialias = fillStyle.Antialias
                            };
                            canvas.DrawPath(result.Path, outlinePaint);
                        }

                        break;
                    }
                case "line":
                    {
                        var lineStyle = StyleTranslator.ResolveLineStyle(styleLayer, feature.Attributes, zoom);
                        using var linePaint = new SKPaint
                        {
                            Style = SKPaintStyle.Stroke,
                            Color = lineStyle.LineColor,
                            StrokeWidth = lineStyle.LineWidth,
                            StrokeCap = lineStyle.LineCap,
                            StrokeJoin = lineStyle.LineJoin,
                            IsAntialias = true
                        };

                        DrawLineFeature(canvas, new LineDrawRequest { Path = result.Path, Style = lineStyle, Paint = linePaint });

                        break;
                    }
                case "circle":
                    {
                        var circleStyle = StyleTranslator.ResolveCircleStyle(styleLayer, feature.Attributes, zoom);
                        using var circlePaint = new SKPaint
                        {
                            Style = SKPaintStyle.Fill,
                            Color = circleStyle.FillColor,
                            IsAntialias = true
                        };

                        if (result.Points != null)
                        {
                            foreach (var point in result.Points)
                            {
                                canvas.DrawCircle(point, circleStyle.Radius, circlePaint);
                            }

                            if (circleStyle.StrokeColor.HasValue && circleStyle.StrokeWidth > 0)
                            {
                                using var strokePaint = new SKPaint
                                {
                                    Style = SKPaintStyle.Stroke,
                                    Color = circleStyle.StrokeColor.Value,
                                    StrokeWidth = circleStyle.StrokeWidth,
                                    IsAntialias = true
                                };
                                foreach (var point in result.Points)
                                {
                                    canvas.DrawCircle(point, circleStyle.Radius, strokePaint);
                                }
                            }
                        }

                        break;
                    }
                case "symbol" when result.Points != null && StyleTranslator.IsIconLayer(styleLayer):
                    SymbolMarkerShapes.Draw(
                        canvas,
                        result.Points,
                        StyleTranslator.ResolveIconMarker(styleLayer, feature.Attributes, zoom));
                    break;
            }
        }
        finally
        {
            result.Path?.Dispose();
        }
    }

    internal static void RenderConversionResult(
        SKCanvas canvas,
        WkbToSkiaConverter.GeometryConversionResult result,
        SKPaint fill,
        SKPaint? stroke)
    {
        try
        {
            if (result.IsPoint && result.Points != null)
            {
                canvas.DrawPoints(SKPointMode.Points, result.Points, fill);
            }
            else if (result.Path != null)
            {
                canvas.DrawPath(result.Path, fill);
                if (stroke != null)
                {
                    canvas.DrawPath(result.Path, stroke);
                }
            }
        }
        finally
        {
            result.Path?.Dispose();
        }
    }

    internal static SKPaint CreateBatchedCirclePaint(SKColor color, float diameter)
        => new()
        {
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round,
            StrokeWidth = diameter,
            Color = color,
            IsAntialias = true
        };

    internal static float[] NormalizeDashArray(float[] dashArray)
    {
        if (dashArray.Length % 2 == 0)
        {
            return dashArray;
        }

        var doubled = new float[dashArray.Length * 2];
        Array.Copy(dashArray, 0, doubled, 0, dashArray.Length);
        Array.Copy(dashArray, 0, doubled, dashArray.Length, dashArray.Length);
        return doubled;
    }

    private readonly record struct LineDrawRequest
    {
        public required SKPath? Path { get; init; }
        public required ResolvedLineStyle Style { get; init; }
        public required SKPaint Paint { get; init; }
    }

    private static void DrawLineFeature(SKCanvas canvas, LineDrawRequest request)
    {
        if (request.Path is null)
        {
            return;
        }

        if (request.Style.DashArray is not { Length: > 0 })
        {
            canvas.DrawPath(request.Path, request.Paint);
            return;
        }

        var normalizedDash = NormalizeDashArray(request.Style.DashArray);
        if (!ShouldApplyDash(request.Path, normalizedDash))
        {
            canvas.DrawPath(request.Path, request.Paint);
            return;
        }

        using var dashEffect = SKPathEffect.CreateDash(normalizedDash, 0);
        request.Paint.PathEffect = dashEffect;
        canvas.DrawPath(request.Path, request.Paint);
    }

    internal static bool ShouldApplyDash(SKPath path, float[] dashArray)
    {
        var period = SumDashPeriod(dashArray);
        if (period <= 0f || !float.IsFinite(period))
        {
            return false;
        }

        var maxLength = period * MaxDashSegments;
        return !float.IsFinite(maxLength) || PathLengthWithinLimit(path, maxLength);
    }

    private static float SumDashPeriod(float[] dashArray)
    {
        var period = 0f;
        foreach (var interval in dashArray)
        {
            if (!float.IsFinite(interval) || interval < 0f)
            {
                return 0f;
            }

            period += interval;
        }

        return period;
    }

    private static bool PathLengthWithinLimit(SKPath path, float maxLength)
    {
        var totalLength = 0f;
        var current = default(SKPoint);
        var contourStart = default(SKPoint);
        Span<SKPoint> points = stackalloc SKPoint[4];
        using var iterator = path.CreateRawIterator();
        SKPathVerb verb;
        while ((verb = iterator.Next(points)) != SKPathVerb.Done)
        {
            (var step, current, contourStart) = StepPathLength(verb, points, current, contourStart);
            totalLength += step;
            if (totalLength > maxLength || !float.IsFinite(totalLength))
            {
                return false;
            }
        }

        return true;
    }

    private static (float Length, SKPoint Current, SKPoint ContourStart) StepPathLength(
        SKPathVerb verb,
        ReadOnlySpan<SKPoint> points,
        SKPoint current,
        SKPoint contourStart)
        => verb switch
        {
            SKPathVerb.Move => (0f, points[0], points[0]),
            SKPathVerb.Line => (ManhattanDistance(current, points[1]), points[1], contourStart),
            SKPathVerb.Quad or SKPathVerb.Conic => (
                ManhattanDistance(current, points[1]) + ManhattanDistance(points[1], points[2]),
                points[2],
                contourStart),
            SKPathVerb.Cubic => (
                ManhattanDistance(current, points[1])
                + ManhattanDistance(points[1], points[2])
                + ManhattanDistance(points[2], points[3]),
                points[3],
                contourStart),
            SKPathVerb.Close => (ManhattanDistance(current, contourStart), contourStart, contourStart),
            _ => (0f, current, contourStart),
        };

    private static float ManhattanDistance(SKPoint start, SKPoint end)
        => MathF.Abs(end.X - start.X) + MathF.Abs(end.Y - start.Y);
}
