// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal sealed record RasterLayerDraw
{
    public required SKCanvas Canvas { get; init; }

    public required IFeatureReader Reader { get; init; }

    public required int LayerId { get; init; }

    public required MetadataV2GeometryType GeometryType { get; init; }

    public required RasterMapRenderingPipeline.RasterStylePlan StylePlan { get; init; }

    public required FeatureQuery Query { get; init; }

    public required SkiaMapRenderer.RenderExtent Extent { get; init; }

    public required int ImageWidth { get; init; }

    public required int ImageHeight { get; init; }

    public required Func<double, double, SKPoint> Transform { get; init; }

    public required RenderZoom Zoom { get; init; }

    public RasterRenderTrace Trace { get; init; }

    public RasterRenderCapacityLimiter.Lease? RenderLease { get; init; }

    public bool IsTile { get; init; }

    // The point fast path addresses device pixels, so a canvas drawn in scaled units must skip it.
    public bool DrawsInDevicePixels { get; init; } = true;
}

internal sealed record LayerFeatureSource
{
    public required IFeatureReader Reader { get; init; }

    public required int LayerId { get; init; }

    public required FeatureQuery Query { get; init; }
}

internal static partial class RasterMapRenderingPipeline
{
    // Every server-rendered map reads a layer the same way: the query limit is a page size, and
    // every page is drawn, so a dense layer is never silently cut at the first page.
    internal static async Task<int> DrawAllLayerFeaturesAsync(RasterLayerDraw draw, CancellationToken cancellationToken)
    {
        var visible = draw.StylePlan.StyleLayers.All(layer => StyleTranslator.ShouldRenderLayer(layer, draw.Zoom));
        if (draw.DrawsInDevicePixels && visible)
        {
            var pointCount = await TryRenderPointPagesAsync(draw, cancellationToken).ConfigureAwait(false);
            if (pointCount >= 0)
            {
                return pointCount;
            }
        }

        var source = new LayerFeatureSource { Reader = draw.Reader, LayerId = draw.LayerId, Query = draw.Query };
        // A layer-bound reader can stream the ordered points in one query. Full providers
        // may implement streaming with their own smaller LIMIT/OFFSET queries.
        var hasExplicitOrder = draw.Query.OrderBy is { IsDefaultOrEmpty: false };
        var canStream = draw.GeometryType == MetadataV2GeometryType.Point &&
            draw.StylePlan.StyleLayers.Length <= 1 && draw.Query.ExcludeAttributes &&
            draw.Reader is IStreamingFeatureStore and not IFeatureDataProvider;
        if (canStream && visible && draw.Reader is IRasterPointBatchReader points && CanReadGeometryOnly(draw) &&
            (hasExplicitOrder || (draw.IsTile && points.SupportsImplicitPrimaryKeyOrder)))
        {
            return await DrawStreamedPointsAsync(draw, points, cancellationToken).ConfigureAwait(false);
        }

        var batches = canStream && hasExplicitOrder
            ? StreamPointBatchesAsync(draw, (IStreamingFeatureStore)draw.Reader, cancellationToken)
            : ReadDrawBatchesAsync(source, draw.StylePlan.StyleLayers, cancellationToken);
        var featureCount = 0;
        var started = draw.Trace.Start();
        await foreach (var features in batches.ConfigureAwait(false))
        {
            started = draw.Trace.Record(RasterRenderTrace.Read, started);
            featureCount += features.Length;
            RenderLayerToCanvas(draw.Canvas, features, draw.StylePlan.StyleLayers, draw.Transform, draw.GeometryType, draw.Zoom);
            started = draw.Trace.Record(RasterRenderTrace.Draw, started);
        }

        draw.Trace.Record(RasterRenderTrace.Read, started);
        return featureCount;
    }

    private static async Task<int> TryRenderPointPagesAsync(RasterLayerDraw draw, CancellationToken cancellationToken)
    {
        if (draw.Reader is not IRasterPointReader reader ||
            !TryCreateRasterPointFastPathQuery(
                draw.GeometryType, draw.StylePlan, draw.Query, draw.Extent, draw.ImageWidth, draw.ImageHeight,
                out var query, out var style))
        {
            return -1;
        }

        var pageSize = Math.Max(1, query.Limit ?? MaxFeaturesPerLayer);
        var offset = query.Offset ?? 0;
        Task<ImmutableArray<ProjectedPoint>> ReadAsync(CancellationToken token) =>
            reader.QueryProjectedPointsAsync(draw.LayerId, query with { Limit = pageSize, Offset = offset }, token);

        var started = draw.Trace.Start();
        var points = await ReadAsync(cancellationToken).ConfigureAwait(false);
        draw.Trace.Record(RasterRenderTrace.Read, started);
        if (points.IsDefaultOrEmpty)
        {
            return 0;
        }

        // Only independent, explicitly ordered pages can overlap. A streaming batch owns a
        // reusable buffer, and stays on its separate serial path.
        using var buffer = points.Length == pageSize && query.OrderBy is { IsDefaultOrEmpty: false }
            ? draw.RenderLease?.TryReservePointPage(pageSize) : null;
        using var abort = buffer is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var total = 0;
        while (!points.IsDefaultOrEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = points.Length == pageSize;
            total += points.Length;
            if (full)
            {
                offset = checked(offset + points.Length);
            }

            var next = full && abort is not null ? ReadAsync(abort.Token) : null;
            try
            {
                started = draw.Trace.Start();
                RenderProjectedCirclePoints(draw.Canvas, points, draw.Transform, style);
                draw.Trace.Record(RasterRenderTrace.Draw, started);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch when (next is not null)
            {
                // Let the provider finish returning its connection, even if cancellation also faults.
                await abort!.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }

            if (!full)
            {
                break;
            }

            points = default;
            started = draw.Trace.Start();
            points = await (next ?? ReadAsync(cancellationToken)).ConfigureAwait(false);
            draw.Trace.Record(RasterRenderTrace.Read, started);
        }

        return total;
    }

    // Only default and constant symbols can forgo the synthesized object ID attributes.
    private static bool CanReadGeometryOnly(RasterLayerDraw draw) =>
        (draw.StylePlan.StyleLayers.Length == 0 || draw.StylePlan.SimpleCircleStyle is not null) &&
        !draw.Query.Distinct && !draw.Query.IncludeReadStateToken && draw.Query.SpatialFilter is not { ReturnDistance: true };

    private static (FeatureQuery Query, int PageSize) PointStream(FeatureQuery query)
    {
        // Keep page boundaries for generalization and an explicit offset for the primary-key tie-breaker.
        var pageSize = Math.Max(1, query.Limit ?? MaxFeaturesPerLayer);
        return (query with { Limit = null, Offset = query.Offset ?? 0 }, pageSize);
    }

    private static async Task<int> DrawStreamedPointsAsync(
        RasterLayerDraw draw,
        IRasterPointBatchReader reader,
        CancellationToken cancellationToken)
    {
        var (query, pageSize) = PointStream(draw.Query);
        using var points = new PointDrawBatch(pageSize, draw.Transform);
        var batch = new RasterPointBatch(pageSize, points.AddGeometry, points.AddPoint);
        var featureCount = 0;
        var started = draw.Trace.Start();
        await foreach (var count in reader.StreamRasterPointBatchesAsync(query, batch, cancellationToken).ConfigureAwait(false))
        {
            started = draw.Trace.Record(RasterRenderTrace.Read, started);
            featureCount += count;
            if (draw.StylePlan.SimpleCircleStyle is { } circle)
            {
                points.DrawCircles(draw.Canvas, count, circle);
            }
            else
            {
                var (fill, stroke) = StyleTranslator.CreateDefaultPaints(draw.GeometryType);
                using var fillDisposable = fill;
                using var strokeDisposable = stroke;
                points.DrawDefaults(draw.Canvas, count, fill);
            }
            started = draw.Trace.Record(RasterRenderTrace.Draw, started);
        }

        draw.Trace.Record(RasterRenderTrace.Read, started);
        return featureCount;
    }

    private static async IAsyncEnumerable<ImmutableArray<Feature>> StreamPointBatchesAsync(
        RasterLayerDraw source,
        IStreamingFeatureStore stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (query, pageSize) = PointStream(source.Query);
        if (stream is IRasterGeometryReader geometry && CanReadGeometryOnly(source))
        {
            await foreach (var page in geometry.StreamRasterGeometryBatchesAsync(query, pageSize, cancellationToken).ConfigureAwait(false))
            {
                yield return ApplyRasterFieldMasks(source.Query, page);
            }
            yield break;
        }

        var points = stream.StreamFeaturesAsync(source.LayerId, query, cancellationToken);
        await foreach (var page in points.Chunk(pageSize).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return ApplyRasterFieldMasks(source.Query, ImmutableCollectionsMarshal.AsImmutableArray(page));
        }
    }

    // Each style layer is a pass over the whole layer (a road casing under its centre line), so a
    // multi-pass style gets the layer as one batch: drawing page by page would let a later page's
    // first pass cover an earlier page's last pass. A single-pass style draws page by page.
    internal static async IAsyncEnumerable<ImmutableArray<Feature>> ReadDrawBatchesAsync(
        LayerFeatureSource source,
        MapLibreStyleLayer[] styleLayers,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pages = QueryAllRasterFeaturePagesAsync(source.Reader, source.LayerId, source.Query, cancellationToken);
        if (styleLayers.Length <= 1)
        {
            await foreach (var page in pages.ConfigureAwait(false))
            {
                yield return page;
            }

            yield break;
        }

        var features = ImmutableArray.CreateBuilder<Feature>();
        await foreach (var page in pages.ConfigureAwait(false))
        {
            features.AddRange(page);
        }

        yield return features.ToImmutable();
    }
}
