// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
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

    // The point fast path addresses device pixels, so a canvas drawn in scaled units must skip it.
    public bool DrawsInDevicePixels { get; init; } = true;
}

internal static partial class RasterMapRenderingPipeline
{
    // Every server-rendered map reads a layer the same way: the query limit is a page size, and
    // every page is drawn, so a dense layer is never silently cut at the first page.
    internal static async Task<int> DrawAllLayerFeaturesAsync(RasterLayerDraw draw, CancellationToken cancellationToken)
    {
        if (draw.DrawsInDevicePixels && draw.StylePlan.StyleLayers.All(layer => StyleTranslator.ShouldRenderLayer(layer, draw.Zoom)))
        {
            var pointCount = await TryRenderAllRasterPointPagesAsync(
                draw.Canvas,
                draw.Reader,
                draw.LayerId,
                draw.GeometryType,
                draw.StylePlan,
                draw.Query,
                draw.Extent,
                draw.ImageWidth,
                draw.ImageHeight,
                draw.Transform,
                cancellationToken).ConfigureAwait(false);
            if (pointCount >= 0)
            {
                return pointCount;
            }
        }

        return draw.StylePlan.StyleLayers.Length > 1
            ? await DrawAfterReadingAllPagesAsync(draw, cancellationToken).ConfigureAwait(false)
            : await DrawEachPageAsync(draw, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> DrawEachPageAsync(RasterLayerDraw draw, CancellationToken cancellationToken)
    {
        var featureCount = 0;
        await foreach (var features in QueryAllRasterFeaturePagesAsync(draw.Reader, draw.LayerId, draw.Query, cancellationToken)
                           .ConfigureAwait(false))
        {
            featureCount += features.Length;
            RenderLayerToCanvas(draw.Canvas, features, draw.StylePlan.StyleLayers, draw.Transform, draw.GeometryType, draw.Zoom);
        }

        return featureCount;
    }

    // Each style layer is a pass over the whole layer (a road casing under its centre line), so a
    // multi-pass style draws once every page is read; drawing page by page would let a later page's
    // first pass cover an earlier page's last pass.
    private static async Task<int> DrawAfterReadingAllPagesAsync(RasterLayerDraw draw, CancellationToken cancellationToken)
    {
        var features = ImmutableArray.CreateBuilder<Feature>();
        await foreach (var page in QueryAllRasterFeaturePagesAsync(draw.Reader, draw.LayerId, draw.Query, cancellationToken)
                           .ConfigureAwait(false))
        {
            features.AddRange(page);
        }

        RenderLayerToCanvas(draw.Canvas, features.ToImmutable(), draw.StylePlan.StyleLayers, draw.Transform, draw.GeometryType, draw.Zoom);
        return features.Count;
    }
}
