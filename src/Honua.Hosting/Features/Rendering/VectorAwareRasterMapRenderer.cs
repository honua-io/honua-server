// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

// The vector fallback skips formats Skia cannot encode, preserving the raster renderer's result rather than returning mislabeled bytes.
internal sealed class VectorAwareRasterMapRenderer : IRasterMapRenderer
{
    private readonly IRasterMapRenderer _inner;
    private readonly IServiceProvider _services;
    private readonly ILogger<VectorAwareRasterMapRenderer> _logger;

    public VectorAwareRasterMapRenderer(
        IRasterMapRenderer inner,
        IServiceProvider services,
        ILogger<VectorAwareRasterMapRenderer> logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<RasterResult> RenderCollectionMapAsync(
        int layerId,
        MapRenderRequest request,
        CancellationToken cancellationToken = default)
    {
        var rasterResult = await _inner.RenderCollectionMapAsync(layerId, request, cancellationToken).ConfigureAwait(false);
        if (rasterResult.Data.Length > 0)
        {
            return ApplyBackgroundOptions(rasterResult, request);
        }

        return await TryRenderStyledVectorAsync(
            new[] { layerId },
            request,
            explicitStyleId: null,
            fallback: rasterResult,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<RasterResult> RenderDatasetMapAsync(
        int[] layerIds,
        MapRenderRequest request,
        CancellationToken cancellationToken = default)
    {
        var rasterResult = await _inner.RenderDatasetMapAsync(layerIds, request, cancellationToken).ConfigureAwait(false);
        if (rasterResult.Data.Length == 0)
        {
            return await TryRenderStyledVectorAsync(
                layerIds,
                request,
                explicitStyleId: null,
                fallback: rasterResult,
                cancellationToken).ConfigureAwait(false);
        }

        if (request.Format is not (RasterFormat.PNG or RasterFormat.JPEG))
        {
            return rasterResult;
        }

        // The raster renderer composes every raster layer into one image, so the vector
        // layers of a mixed dataset are drawn over it rather than interleaved by request order.
        var vectorOverlay = await TryRenderStyledVectorAsync(
            layerIds,
            request with { Format = RasterFormat.PNG, Transparent = true },
            explicitStyleId: null,
            fallback: rasterResult with { Data = [] },
            cancellationToken).ConfigureAwait(false);
        return vectorOverlay.Data.Length > 0
            ? DrawVectorsOverRaster(rasterResult, vectorOverlay.Data, request) with
            {
                LayerFeatureCounts = vectorOverlay.LayerFeatureCounts,
                HasRasterCoverage = true
            }
            : ApplyBackgroundOptions(rasterResult, request) with { HasRasterCoverage = true };
    }

    public async Task<RasterResult> RenderStyledMapAsync(
        int layerId,
        string styleId,
        MapRenderRequest request,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var layer = snapshot is null ? null : ResolveLayer(snapshot, layerId, request);
        if (layer is not null &&
            HasGeometry(layer.Resource))
        {
            var styleJson = await ResolveExplicitStyleJsonAsync(styleId, cancellationToken).ConfigureAwait(false);
            var rendered = await RenderStyledVectorLayersAsync(
                new[] { layer },
                request,
                styleJson,
                cancellationToken).ConfigureAwait(false);
            if (rendered.HasValue)
            {
                return rendered.Value;
            }
        }

        // Raster coverage (or a format the Skia path cannot encode): defer to the raster
        // renderer, which reports an honest NotSupported for styled raster output.
        return await _inner.RenderStyledMapAsync(layerId, styleId, request, cancellationToken).ConfigureAwait(false);
    }

    private static RasterResult ApplyBackgroundOptions(RasterResult result, MapRenderRequest request)
    {
        if (request.Transparent ||
            request.Format is not (RasterFormat.PNG or RasterFormat.JPEG))
        {
            return result;
        }

        using var source = SKBitmap.Decode(result.Data);
        if (source is null)
        {
            return result;
        }

        using var surface = SKSurface.Create(
            new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null)
        {
            return result;
        }

        surface.Canvas.Clear(
            RasterMapRenderingPipeline.ResolveBackgroundColor(request.BackgroundColor) ?? SKColors.White);
        surface.Canvas.DrawBitmap(source, 0, 0);

        using var image = surface.Snapshot();
        using var data = image.Encode(
            request.Format == RasterFormat.JPEG ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png,
            request.Quality ?? 100);
        return result with { Data = data.ToArray() };
    }

    private static RasterResult DrawVectorsOverRaster(RasterResult raster, byte[] vectorPng, MapRenderRequest request)
    {
        using var source = SKBitmap.Decode(raster.Data);
        using var overlay = SKBitmap.Decode(vectorPng);
        if (source is null || overlay is null)
        {
            return ApplyBackgroundOptions(raster, request);
        }

        using var composed = new SKBitmap(
            new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(composed))
        {
            canvas.Clear(request.Transparent && request.Format == RasterFormat.PNG
                ? SKColors.Transparent
                : RasterMapRenderingPipeline.ResolveBackgroundColor(request.BackgroundColor) ?? SKColors.White);
            canvas.DrawBitmap(source, 0, 0);
            canvas.DrawBitmap(overlay, new SKRect(0, 0, source.Width, source.Height));
        }

        using var image = SKImage.FromBitmap(composed);
        using var data = image.Encode(
            request.Format == RasterFormat.JPEG ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png,
            request.Quality ?? 100);
        return raster with { Data = data.ToArray() };
    }

    private async Task<RasterResult> TryRenderStyledVectorAsync(
        int[] layerIds,
        MapRenderRequest request,
        string? explicitStyleId,
        RasterResult fallback,
        CancellationToken cancellationToken)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return fallback;
        }

        var geometryLayers = ResolveLayers(snapshot, layerIds, request)
            .Where(static layer => HasGeometry(layer.Resource))
            .ToList();

        if (geometryLayers.Count == 0)
        {
            return fallback;
        }

        var styleJson = explicitStyleId is null
            ? null
            : await ResolveExplicitStyleJsonAsync(explicitStyleId, cancellationToken).ConfigureAwait(false);

        var rendered = await RenderStyledVectorLayersAsync(geometryLayers, request, styleJson, cancellationToken)
            .ConfigureAwait(false);
        return rendered ?? fallback;
    }

    private async Task<RasterResult?> RenderStyledVectorLayersAsync(
        IReadOnlyList<VectorMapLayer> geometryLayers,
        MapRenderRequest request,
        string? explicitStyleJson,
        CancellationToken cancellationToken)
    {
        if (!TryResolveSkiaFormat(request.Format, out var format))
        {
            // TIFF / non-Skia formats stay on the raster path so returned bytes always
            // match the requested content type. Signal no vector render.
            return null;
        }

        if (request.BoundingBox is not { Length: 4 })
        {
            return null;
        }

        var featureReader = _services.GetService<IFeatureReader>();
        var styleCatalog = _services.GetService<ILayerStyleCatalog>();
        var styleConverter = _services.GetService<IGeoServicesStyleConverter>();
        if (featureReader is null || styleCatalog is null)
        {
            return null;
        }

        var requestSrid = request.Crs ?? request.BoundingBoxCrs ?? DefaultSrid;
        var extent = new SkiaMapRenderer.RenderExtent(
            request.BoundingBox[0],
            request.BoundingBox[1],
            request.BoundingBox[2],
            request.BoundingBox[3]);

        var layers = new List<RasterMapRenderingPipeline.BoundStyleVectorLayer>(geometryLayers.Count);
        var layerSlots = new List<int>(geometryLayers.Count);
        var allCounts = new int[geometryLayers.Count];
        for (var i = 0; i < geometryLayers.Count; i++)
        {
            var layer = geometryLayers[i];
            var (layerId, resource, source) = layer;
            var geometryType = ResolveGeometryType(resource);
            var storageSrid = resource.ReadSrid() ?? requestSrid;
            var temporalFilter = request.TemporalFiltersByResourceId is not null &&
                request.TemporalFiltersByResourceId.TryGetValue(resource.Metadata.Id, out var resolvedTemporalFilter)
                    ? resolvedTemporalFilter
                    : (TemporalFilter?)null;
            var styleChoice = ResolveLayerStyleJson(layer, (request, explicitStyleJson, styleConverter));
            if (styleChoice is null)
            {
                continue;
            }

            layerSlots.Add(i);
            layers.Add(new RasterMapRenderingPipeline.BoundStyleVectorLayer(
                layerId,
                geometryType,
                storageSrid,
                styleChoice.StyleJson,
                temporalFilter)
            {
                Reader = await LayerFeatureReaders.ResolveSourceAsync(_services, source, cancellationToken).ConfigureAwait(false),
                Publication = source?.Publication
            });
        }

        byte[] imageBytes;
        int[] drawnCounts;
        try
        {
            (imageBytes, drawnCounts) = await RasterMapRenderingPipeline.RenderBoundStyleVectorLayersWithCountsAsync(
                new RasterMapRenderingPipeline.BoundVectorRenderRequest
                {
                    FeatureReader = featureReader,
                    StyleCatalog = styleCatalog,
                    Layers = layers,
                    RequestExtent = extent,
                    RequestSrid = requestSrid,
                    ImageWidth = request.Width,
                    ImageHeight = request.Height,
                    MaxFeatures = RasterMapRenderingPipeline.MaxFeaturesPerLayer,
                    Format = format,
                    Transparent = request.Transparent,
                    BackgroundColor = RasterMapRenderingPipeline.ResolveBackgroundColor(request.BackgroundColor)
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException &&
                                   RasterRenderingUnavailableException.IsNativeLoadFailure(ex))
        {
            // The native SkiaSharp rasterizer could not be initialized on this runtime
            // image (missing libSkiaSharp / fontconfig / freetype, or a wrong-arch native
            // asset). Log the real cause for operators and translate it into a typed
            // capability failure so callers (e.g. the MCP honua_render_map tool) surface an
            // actionable failed_precondition instead of a generic internal error.
            RasterMapRenderingPipelineLog.RenderingRuntimeUnavailable(
                _logger, layers.Count, request.Width, request.Height, ex);
            throw new RasterRenderingUnavailableException(ex);
        }

        for (var i = 0; i < layerSlots.Count; i++)
        {
            allCounts[layerSlots[i]] = drawnCounts[i];
        }

        return new RasterResult
        {
            Data = imageBytes,
            ContentType = request.Format.ToContentType(),
            Width = request.Width,
            Height = request.Height,
            Srid = requestSrid,
            LayerFeatureCounts = allCounts,
            HasRasterCoverage = false
        };
    }

    private async Task<string?> ResolveExplicitStyleJsonAsync(string styleId, CancellationToken cancellationToken)
    {
        var styleProjection = _services.GetService<IOgcStyleProjection>();
        if (styleProjection is null || string.IsNullOrWhiteSpace(styleId))
        {
            // No projection registered (or no style requested): render with the layer's
            // bound style resolved from the catalog.
            return null;
        }

        try
        {
            var stylesheet = await styleProjection
                .GetStylesheetAsync(styleId, OgcStyleEncoding.GlStyle, cancellationToken)
                .ConfigureAwait(false);
            return stylesheet?.Content;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RasterMapRenderingPipelineLog.StyleResolutionFailed(_logger, styleId, ex);
            return null;
        }
    }

    private async Task<MetadataV2GraphSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var graphProvider = _services.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return null;
        }

        return await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }

    private const int DefaultSrid = 4326;

    // Storage layer ids can collide, so resolution uses the canonical resource identity first and the storage index only as a fallback.
    private static VectorMapLayer? ResolveLayer(
        MetadataV2GraphSnapshot snapshot,
        int layerId,
        MapRenderRequest request)
    {
        foreach (var entry in request.ResolvedLayers ?? [])
        {
            if (entry.LayerId == layerId && ResolveLayer(snapshot, entry) is { } resolved)
            {
                return resolved;
            }
        }

        return snapshot.Index.ResourcesByStorageLayerId.TryGetValue(layerId, out var byLayer)
            ? new VectorMapLayer(layerId, byLayer, null)
            : null;
    }

    // Several published layers of one storage layer may be drawn on one map, so the resolved layers, not their ids, are the drawing list.
    private static IEnumerable<VectorMapLayer> ResolveLayers(
        MetadataV2GraphSnapshot snapshot,
        int[] layerIds,
        MapRenderRequest request)
        => request.ResolvedLayers is { Count: > 0 } resolvedLayers
            ? resolvedLayers.Select(layer => ResolveLayer(snapshot, layer)).OfType<VectorMapLayer>()
            : layerIds.Select(layerId => ResolveLayer(snapshot, layerId, request)).OfType<VectorMapLayer>();

    private static VectorMapLayer? ResolveLayer(MetadataV2GraphSnapshot snapshot, ResolvedMapLayer layer)
        => snapshot.Index.ResourcesById.TryGetValue(layer.ResourceId, out var resource)
            ? new VectorMapLayer(layer.LayerId, resource, layer.Source)
            : null;

    private sealed record VectorMapLayer(int LayerId, MetadataV2Object Resource, MetadataV2ServiceLayerTriple? Source);

    private sealed class LayerStyleChoice
    {
        public string? StyleJson { get; init; }
    }

    private static LayerStyleChoice? ResolveLayerStyleJson(
        VectorMapLayer layer,
        (MapRenderRequest Request, string? ExplicitStyleJson, IGeoServicesStyleConverter? StyleConverter) context)
    {
        var layerStyleJson = context.ExplicitStyleJson;
        if (layerStyleJson is null &&
            context.Request.AppliedStyleJsonByLayerId is { } appliedStyles &&
            appliedStyles.TryGetValue(layer.LayerId, out var appliedStyleJson))
        {
            if (StyleTranslator.ParseStyleLayers(appliedStyleJson).Length == 0)
            {
                return null;
            }

            layerStyleJson = appliedStyleJson;
        }

        if (layerStyleJson is null && context.StyleConverter is not null)
        {
            layerStyleJson = RasterMapRenderingPipeline.ResolveSavedDrawingInfoMapLibreStyle(
                layer.Resource, layer.LayerId, context.StyleConverter);
        }

        return new LayerStyleChoice { StyleJson = layerStyleJson };
    }

    private static bool HasGeometry(MetadataV2Object resource)
        => resource.ReadGeometryType() != MetadataV2GeometryType.None ||
           resource.FindPrimaryGeometryField() is not null;

    private static MetadataV2GeometryType ResolveGeometryType(MetadataV2Object resource)
    {
        var geometryType = resource.ReadGeometryType();
        // A layer that surfaces geometry only through its schema (no typed Spatial slot)
        // still renders; default to Polygon so the shared default-paint path draws a
        // filled+stroked footprint rather than the point fast-path.
        return geometryType == MetadataV2GeometryType.None
            ? MetadataV2GeometryType.Polygon
            : geometryType;
    }

    private static bool TryResolveSkiaFormat(RasterFormat format, out string skiaFormat)
    {
        switch (format)
        {
            case RasterFormat.PNG:
                skiaFormat = "png";
                return true;
            case RasterFormat.JPEG:
                skiaFormat = "jpeg";
                return true;
            default:
                skiaFormat = string.Empty;
                return false;
        }
    }

}

public static class VectorAwareRasterMapRendererServiceCollectionExtensions
{
    public static IServiceCollection AddVectorAwareRasterMapRendering(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var innerDescriptor = services.LastOrDefault(d => d.ServiceType == typeof(IRasterMapRenderer));
        if (innerDescriptor is null)
        {
            return services;
        }

        services.Remove(innerDescriptor);

        services.Add(ServiceDescriptor.Describe(
            typeof(IRasterMapRenderer),
            sp =>
            {
                var inner = (IRasterMapRenderer)InstantiateInner(innerDescriptor, sp);
                return new VectorAwareRasterMapRenderer(
                    inner,
                    sp,
                    sp.GetRequiredService<ILogger<VectorAwareRasterMapRenderer>>());
            },
            innerDescriptor.Lifetime));

        return services;
    }

    private static object InstantiateInner(ServiceDescriptor descriptor, IServiceProvider sp)
    {
        if (descriptor.ImplementationInstance is not null)
        {
            return descriptor.ImplementationInstance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return descriptor.ImplementationFactory(sp);
        }

        if (descriptor.ImplementationType is not null)
        {
            return ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType);
        }

        throw new InvalidOperationException("Unable to resolve the inner IRasterMapRenderer implementation.");
    }
}
