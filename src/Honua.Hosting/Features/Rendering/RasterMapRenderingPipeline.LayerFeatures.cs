// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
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

        var source = new LayerFeatureSource { Reader = draw.Reader, LayerId = draw.LayerId, Query = draw.Query };
        var featureCount = 0;
        await foreach (var features in ReadDrawBatchesAsync(source, draw.StylePlan.StyleLayers, cancellationToken).ConfigureAwait(false))
        {
            featureCount += features.Length;
            RenderLayerToCanvas(draw.Canvas, features, draw.StylePlan.StyleLayers, draw.Transform, draw.GeometryType, draw.Zoom);
        }

        return featureCount;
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
