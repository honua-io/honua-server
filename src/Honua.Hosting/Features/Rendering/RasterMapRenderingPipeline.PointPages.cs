// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static partial class RasterMapRenderingPipeline
{
    private readonly record struct PointPageSource(IRasterPointReader Reader, FeatureQuery Query, ResolvedCircleStyle Style)
    {
        internal int PageSize => Math.Max(1, Query.Limit ?? MaxFeaturesPerLayer);

        internal Task<ImmutableArray<ProjectedPoint>> ReadAsync(int layerId, int offset, CancellationToken token)
            => Reader.QueryProjectedPointsAsync(layerId, Query with { Limit = PageSize, Offset = offset }, token);

        internal async ValueTask DrawPageAsync(
            RasterLayerDraw draw,
            (ImmutableArray<ProjectedPoint> Points, CancellationToken Token) page,
            (Task Read, CancellationTokenSource Abort)? pending)
        {
            try
            {
                RenderProjectedCirclePoints(draw, page.Points, Style);
                page.Token.ThrowIfCancellationRequested();
            }
            catch when (pending.HasValue)
            {
                // The provider must finish returning its connection even if cancellation also faults.
                await pending.Value.Abort.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await pending.Value.Read.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
        }

        internal IDisposable? TryReserveBuffer(RasterRenderCapacityLimiter.Lease? lease, ImmutableArray<ProjectedPoint> first)
        {
            // Only independent, explicitly ordered pages can overlap. Streaming readers reuse a buffer.
            return !first.IsDefaultOrEmpty && first.Length == PageSize && Query.OrderBy is { IsDefaultOrEmpty: false }
                ? lease?.TryReservePointPage(PageSize) : null;
        }
    }

    private static PointPageSource? ResolvePointPages(RasterLayerDraw draw)
    {
        if (draw.Reader is not IRasterPointReader reader ||
            draw.GeometryType != MetadataV2GeometryType.Point ||
            draw.StylePlan.SimpleCircleStyle is not { } style ||
            !draw.Query.ExcludeAttributes ||
            draw.ImageWidth <= 0 || draw.ImageHeight <= 0)
        {
            return null;
        }

        var width = CoordinateTransformer.GetEffectiveWidth(draw.Extent);
        var pixels = Math.Max(SkiaFeatureDrawing.PointGeneralizationPixels, style.Radius);
        var grid = new RasterPointGrid
        {
            OriginX = draw.Extent.MinX,
            OriginY = draw.Extent.MaxY,
            CellWidth = width / draw.ImageWidth * pixels,
            CellHeight = draw.Extent.Height / draw.ImageHeight * pixels
        };
        if (width <= 0 || draw.Extent.Height <= 0 || grid.CellWidth <= 0 || grid.CellHeight <= 0)
        {
            return null;
        }

        var query = draw.Query with
        {
            RasterPointGrid = grid,
            SpatialFilter = draw.Query.SpatialFilter is { SpatialRelationship: SpatialRelationship.Intersects } filter
                ? filter with { SpatialRelationship = SpatialRelationship.EnvelopeIntersects }
                : draw.Query.SpatialFilter
        };
        return new PointPageSource(reader, query, style);
    }

    private static async Task<int> DrawPointPagesAsync(
        RasterLayerDraw draw,
        PointPageSource source,
        CancellationToken cancellationToken)
    {
        var offset = source.Query.Offset ?? 0;
        var started = draw.Trace.Start();
        var points = await source.ReadAsync(draw.LayerId, offset, cancellationToken).ConfigureAwait(false);
        draw.Trace.Record(RasterRenderTrace.Read, started);
        using var buffer = source.TryReserveBuffer(draw.RenderLease, points);
        using var abort = buffer is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var total = 0;
        cancellationToken.ThrowIfCancellationRequested();
        while (!points.IsDefaultOrEmpty)
        {
            var full = points.Length == source.PageSize;
            total += points.Length;
            if (full)
            {
                offset = checked(offset + points.Length);
            }

            var next = full && abort is not null
                ? source.ReadAsync(draw.LayerId, offset, abort.Token) : null;
            await source.DrawPageAsync(draw, (points, cancellationToken), next is null ? null : (next, abort!))
                .ConfigureAwait(false);
            if (!full)
            {
                break;
            }

            points = default;
            started = draw.Trace.Start();
            points = await (next ?? source.ReadAsync(draw.LayerId, offset, cancellationToken)).ConfigureAwait(false);
            draw.Trace.Record(RasterRenderTrace.Read, started);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return total;
    }

    private static void RenderProjectedCirclePoints(
        RasterLayerDraw draw,
        ImmutableArray<ProjectedPoint> points,
        ResolvedCircleStyle circleStyle)
    {
        if (points.IsDefaultOrEmpty || circleStyle.Radius <= 0)
        {
            return;
        }

        var started = draw.Trace.Start();
        var projectedPoints = new SKPoint[points.Length];

        for (var i = 0; i < points.Length; i++)
        {
            projectedPoints[i] = draw.Transform(points[i].X, points[i].Y);
        }

        started = draw.Trace.Record(RasterRenderTrace.Prepare, started);
        DrawProjectedCircles(draw.Canvas, projectedPoints, circleStyle);
        draw.Trace.Record(RasterRenderTrace.Draw, started);
    }

    private static void DrawProjectedCircles(SKCanvas canvas, SKPoint[] projectedPoints, ResolvedCircleStyle circleStyle)
    {
        if (projectedPoints.Length >= SkiaFeatureDrawing.PointGeneralizationThreshold)
        {
            if (circleStyle.StrokeColor.HasValue && circleStyle.StrokeWidth > 0)
            {
                using var strokePaint = SkiaFeatureDrawing.CreateBatchedCirclePaint(
                    circleStyle.StrokeColor.Value,
                    Math.Max(1f, (circleStyle.Radius * 2f) + circleStyle.StrokeWidth));
                SkiaFeatureDrawing.DrawPointBatch(canvas, projectedPoints, projectedPoints.Length, strokePaint);
            }

            using var circlePaint = SkiaFeatureDrawing.CreateBatchedCirclePaint(
                circleStyle.FillColor,
                Math.Max(1f, circleStyle.Radius * 2f));
            SkiaFeatureDrawing.DrawPointBatch(canvas, projectedPoints, projectedPoints.Length, circlePaint);

            return;
        }

        using var fillPaint = new SKPaint
        {
            Style = SKPaintStyle.Fill,
            Color = circleStyle.FillColor,
            IsAntialias = true
        };
        SkiaFeatureDrawing.DrawCircleLoop(canvas, projectedPoints, projectedPoints.Length, circleStyle.Radius, fillPaint);

        if (circleStyle.StrokeColor.HasValue && circleStyle.StrokeWidth > 0)
        {
            using var strokePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = circleStyle.StrokeColor.Value,
                StrokeWidth = circleStyle.StrokeWidth,
                IsAntialias = true
            };
            SkiaFeatureDrawing.DrawCircleLoop(canvas, projectedPoints, projectedPoints.Length, circleStyle.Radius, strokePaint);
        }
    }
}
