// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal sealed record RasterLayerDraw
{
    public required SKCanvas Canvas { get; init; }

    public required IFeatureReader Reader { get; init; }

    public required int LayerId { get; init; }

    // The published layer whose definition filter the read enforces; null only when none was resolved.
    public required MetadataV2Layer? Publication { get; init; }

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

    // Explicit DPI pairs a logical-coordinate transform with a uniform canvas scale.
    public float? CanvasDpiScale { get; init; }
}

internal sealed record LayerFeatureSource
{
    public required IFeatureReader Reader { get; init; }

    public required int LayerId { get; init; }

    public required MetadataV2Layer? Publication { get; init; }

    public required FeatureQuery Query { get; init; }
}

internal static partial class RasterMapRenderingPipeline
{
    // Every server-rendered map reads a layer the same way: the query limit is a page size, and
    // every page is drawn, so a dense layer is never silently cut at the first page.
    internal static async Task<int> DrawAllLayerFeaturesAsync(RasterLayerDraw draw, CancellationToken cancellationToken)
    {
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(draw.Publication);
        var visible = draw.StylePlan.StyleLayers.All(layer => StyleTranslator.ShouldRenderLayer(layer, draw.Zoom));
        if (draw.CanvasDpiScale is null && visible && ResolvePointPages(draw) is { } pages)
        {
            return await DrawPointPagesAsync(draw, pages, cancellationToken).ConfigureAwait(false);
        }

        var source = new LayerFeatureSource
        {
            Reader = draw.Reader,
            LayerId = draw.LayerId,
            Publication = draw.Publication,
            Query = draw.Query
        };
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
        return await DrawBatchesAsync(draw, batches).ConfigureAwait(false);
    }

    private static async Task<int> DrawBatchesAsync(RasterLayerDraw draw, IAsyncEnumerable<ImmutableArray<Feature>> batches)
    {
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

    [RequiresPublishedLayerScope]
    private static async Task<int> DrawStreamedPointsAsync(
        RasterLayerDraw draw,
        IRasterPointBatchReader reader,
        CancellationToken cancellationToken)
    {
        var (query, pageSize) = PointStream(draw.Query);
        using var points = PointDrawBatch.ForStream(pageSize, draw.Transform);
        using var symbols = PointSymbolMargin.Create(draw);
        if (symbols?.WorldBoundaryFilter is { } filter)
        {
            query = query with { SpatialFilter = filter };
        }

        var batch = new RasterPointBatch(pageSize, points.AddGeometry, points.AddPoint) { Margin = symbols?.Margin };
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

    // Only opaque, single-color fills can be drawn independently of the interior batches.
    private sealed class PointSymbolMargin : IDisposable
    {
        private readonly RasterLayerDraw _draw;
        private readonly ResolvedCircleStyle _style;
        private SKPaint? _paint;

        private PointSymbolMargin(RasterLayerDraw draw, ResolvedCircleStyle style, (double Width, double Height) size)
        {
            _draw = draw;
            _style = style;
            Margin = new RasterPointMargin(size.Width, size.Height, Draw);
        }

        internal RasterPointMargin Margin { get; }

        internal SpatialFilter? WorldBoundaryFilter { get; private init; }

        internal static PointSymbolMargin? Create(RasterLayerDraw draw)
        {
            const int maxRadius = 8;
            var extent = draw.Extent;
            var scale = draw.CanvasDpiScale ?? 1f;
            if (draw.IsTile || !float.IsFinite(scale) || scale <= 0 ||
                !draw.Canvas.TotalMatrix.Equals(SKMatrix.CreateScale(scale, scale)) ||
                draw.StylePlan.SimpleCircleStyle is not { StrokeWidth: 0, FillColor.Alpha: byte.MaxValue, Radius: > 0 and <= maxRadius } style ||
                draw.Query.SpatialReferenceSrid != 4326 || draw.Query.OutputSrid is not (4326 or 3857) ||
                !(extent.MinX < extent.MaxX && extent.MinY < extent.MaxY) ||
                draw.Query.SpatialFilter is not
                {
                    IsSimpleEnvelope: true, AllowEnvelopeOnly: true, Srid: 4326,
                    SpatialRelationship: SpatialRelationship.Intersects
                } filter || (draw.Query.OutputSrid == 4326 && !MatchesViewport(filter, extent)))
            {
                return null;
            }

            var deviceRadius = style.Radius * scale;
            var diameter = 2 * Math.Max(style.Radius, deviceRadius);
            if (deviceRadius > maxRadius || draw.ImageWidth < diameter || draw.ImageHeight < diameter)
            {
                return null;
            }

            // Skia scales the drawn circle. The search margin includes one extra device pixel for antialiasing.
            var pixels = deviceRadius + 1d;
            var width = (extent.MaxX - extent.MinX) / draw.ImageWidth * pixels;
            var height = extent.Height / draw.ImageHeight * pixels;
            return draw.Query.OutputSrid == 3857
                ? CreateProjected(draw, style, (width, height))
                : new PointSymbolMargin(draw, style, (width, height));
        }

        private static bool CanProjectViewport(RasterLayerDraw draw)
        {
            var extent = draw.Extent;
            // A world edge rounded to millimetres can lie just outside the projected domain.
            // Leave wider overflows and non-viewport filters on their existing query paths.
            const double roundedLimit = SpatialConstants.WebMercatorExtent + 0.0005;
            return extent.MinX >= -roundedLimit && extent.MaxX <= roundedLimit &&
                   extent.MinY >= -roundedLimit && extent.MaxY <= roundedLimit &&
                   draw.Query.OutputDatumTransformation is null && draw.Query.SpatialFilterDatumTransformation is null;
        }

        private static PointSymbolMargin? CreateProjected(
            RasterLayerDraw draw, ResolvedCircleStyle style, (double Width, double Height) padding)
        {
            if (!CanProjectViewport(draw))
            {
                return null;
            }

            var extent = draw.Extent;
            var original = CoordinateTransformer.TransformExtent(extent, 3857, 4326);
            if (!MatchesViewport(draw.Query.SpatialFilter!.Value, original))
            {
                return null;
            }

            const double latitude = SpatialConstants.WebMercatorMaxLatitude;
            var viewport = new SkiaMapRenderer.RenderExtent(
                Math.Max(-180, original.MinX), Math.Max(-latitude, original.MinY),
                Math.Min(180, original.MaxX), Math.Min(latitude, original.MaxY));
            if (viewport.MinX >= viewport.MaxX || viewport.MinY >= viewport.MaxY)
            {
                return null;
            }

            // Equal pixel margins span different latitude ranges at the north and south edges.
            const double limit = SpatialConstants.WebMercatorExtent;
            var (width, height) = padding;
            var sw = CoordinateTransformer.WebMercatorToLonLat(
                Math.Max(-limit, extent.MinX - width), Math.Max(-limit, extent.MinY - height));
            var ne = CoordinateTransformer.WebMercatorToLonLat(
                Math.Min(limit, extent.MaxX + width), Math.Min(limit, extent.MaxY + height));
            return new PointSymbolMargin(draw, style, (
                Math.Max(viewport.MinX - sw.Lon, ne.Lon - viewport.MaxX),
                Math.Max(viewport.MinY - sw.Lat, ne.Lat - viewport.MaxY)))
            {
                // Rebuild the WKB together with its envelope. The pixel transform keeps the requested extent.
                WorldBoundaryFilter = viewport == original ? null : CreateBboxSpatialFilter(viewport, 4326)
            };
        }

        private static bool MatchesViewport(SpatialFilter filter, SkiaMapRenderer.RenderExtent extent) =>
            Nullable.Equals(filter.EnvelopeMinX, extent.MinX) && Nullable.Equals(filter.EnvelopeMinY, extent.MinY) &&
            Nullable.Equals(filter.EnvelopeMaxX, extent.MaxX) && Nullable.Equals(filter.EnvelopeMaxY, extent.MaxY);

        private void Draw(double x, double y)
        {
            _paint ??= new SKPaint { Style = SKPaintStyle.Fill, Color = _style.FillColor, IsAntialias = true };
            _draw.Canvas.DrawCircle(_draw.Transform(x, y), _style.Radius, _paint);
        }

        public void Dispose() => _paint?.Dispose();
    }

    [RequiresPublishedLayerScope]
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
        var pages = ReadPublishedPagesAsync(source, cancellationToken);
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

    private static IAsyncEnumerable<ImmutableArray<Feature>> ReadPublishedPagesAsync(
        LayerFeatureSource source,
        CancellationToken cancellationToken)
        => LayerDefinitionFilterScope.PushForStream(
            source.Publication,
            () => QueryAllRasterFeaturePagesAsync(source.Reader, source.LayerId, source.Query, cancellationToken));
}
