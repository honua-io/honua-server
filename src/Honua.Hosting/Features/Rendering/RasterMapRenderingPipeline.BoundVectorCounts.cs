// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static partial class RasterMapRenderingPipeline
{
    internal sealed class BoundVectorRenderRequest
    {
        public required IFeatureReader FeatureReader { get; init; }
        public required ILayerStyleCatalog StyleCatalog { get; init; }
        public required IReadOnlyList<BoundStyleVectorLayer> Layers { get; init; }
        public required SkiaMapRenderer.RenderExtent RequestExtent { get; init; }
        public required int RequestSrid { get; init; }
        public required int ImageWidth { get; init; }
        public required int ImageHeight { get; init; }
        public required int MaxFeatures { get; init; }
        public required string Format { get; init; }
        public bool Transparent { get; init; }
        public SKColor? BackgroundColor { get; init; }
    }

    private sealed record BoundDrawTarget(
        SKCanvas Canvas,
        Func<double, double, SKPoint> Transform,
        RenderZoom Zoom);

    internal static async Task<(byte[] Data, int[] LayerFeatureCounts)> RenderBoundStyleVectorLayersWithCountsAsync(
        BoundVectorRenderRequest request,
        CancellationToken cancellationToken)
    {
        using var surface = SKSurface.Create(new SKImageInfo(request.ImageWidth, request.ImageHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null)
        {
            throw new InvalidOperationException($"Skia failed to allocate a render surface at {request.ImageWidth}x{request.ImageHeight}.");
        }

        var canvas = surface.Canvas;
        var effectiveTransparent = request.Transparent && string.Equals(request.Format, "png", StringComparison.OrdinalIgnoreCase);
        canvas.Clear(effectiveTransparent ? SKColors.Transparent : request.BackgroundColor ?? SKColors.White);

        var transform = SkiaMapRenderer.BuildTransform(request.RequestExtent, request.ImageWidth, request.ImageHeight);
        var renderZoom = RenderZoom.FromExtent(request.RequestExtent, request.ImageWidth, request.ImageHeight, request.RequestSrid);
        RecordRenderZoom(renderZoom);
        var target = new BoundDrawTarget(canvas, transform, renderZoom);

        var featureCounts = new int[request.Layers.Count];
        for (var i = 0; i < request.Layers.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            featureCounts[i] = await DrawBoundVectorLayerAsync(request, (request.Layers[i], target), cancellationToken)
                .ConfigureAwait(false);
        }

        return (SkiaMapRenderer.EncodeSurface(surface, request.Format), featureCounts);
    }

    private static async Task<int> DrawBoundVectorLayerAsync(
        BoundVectorRenderRequest request,
        (BoundStyleVectorLayer Layer, BoundDrawTarget Target) item,
        CancellationToken cancellationToken)
    {
        var (layer, target) = item;
        if (layer.GeometryType == MetadataV2GeometryType.None)
        {
            return 0;
        }

        var stylePlan = layer.ExplicitMapLibreStyleJson is { } explicitJson
            ? BuildRasterStylePlanFromJson(explicitJson)
            : await GetRasterStylePlanAsync(request.StyleCatalog, layer.LayerId, cancellationToken).ConfigureAwait(false);
        var spatialFilter = CreateBboxSpatialFilter(request.RequestExtent, request.RequestSrid);
        var featureQuery = CreateRasterFeatureQuery(
            stylePlan, spatialFilter, layer.StorageSrid, request.RequestSrid, request.MaxFeatures, temporalFilter: layer.TemporalFilter);

        return await DrawAllLayerFeaturesAsync(
            new RasterLayerDraw
            {
                Canvas = target.Canvas,
                Reader = layer.Reader ?? request.FeatureReader,
                LayerId = layer.LayerId,
                Publication = layer.Publication,
                GeometryType = layer.GeometryType,
                StylePlan = stylePlan,
                Query = featureQuery,
                Extent = request.RequestExtent,
                ImageWidth = request.ImageWidth,
                ImageHeight = request.ImageHeight,
                Transform = target.Transform,
                Zoom = target.Zoom
            },
            cancellationToken).ConfigureAwait(false);
    }
}
