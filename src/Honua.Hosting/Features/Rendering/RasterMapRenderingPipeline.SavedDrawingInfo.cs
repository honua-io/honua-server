// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Infrastructure.Rendering;

// The style services a server-rendered layer draws from: the catalog style and, when a converter
// is registered, the layer's saved drawingInfo. Hosts whose data source has no style catalog draw
// the default symbols.
internal readonly record struct RasterStyleSources(
    ILayerStyleCatalog? Catalog,
    IGeoServicesStyleConverter? Converter,
    FeatureProviderQueryRouter? Router = null)
{
    public IFieldMaskSource? Masks { get; init; }

    public ILogger? Logger { get; init; }
}

internal static partial class RasterMapRenderingPipeline
{
    private const string SavedDrawingInfoExtensionKey = "geoservices:drawingInfo";
    private const string LegacyDrawingInfoExtensionKey = "drawingInfo";
    private static readonly RasterStyleCache<CachedSavedStyle> _savedDrawingInfoStyleCache =
        new(static cached => (long)cached.Key.DrawingInfoJson.Length + cached.Key.LayerName.Length +
            (cached.Style?.MapLibreStyleJson.Length ?? 0));

    // A layer's saved presentation (the Console "Layer presentation" override, stored as the
    // resource's geoservices:drawingInfo extension) is the drawingInfo FeatureServer/MapServer
    // metadata advertise, so server-rendered images and legends draw it too. Without an override,
    // or when the saved renderer converts to nothing renderable, the catalog style applies, and a
    // host without a style catalog draws the default symbols.
    internal static async Task<RasterStylePlan> GetRasterStylePlanAsync(
        RasterStyleSources styleSources,
        MetadataV2Object resource,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        if (ResolveSavedStylePlan(resource, storageLayerId, styleSources) is { } saved)
        {
            return saved;
        }

        if (styleSources.Catalog is not { } styleCatalog)
        {
            return BuildRasterStylePlanFromJson(mapLibreStyleJson: null, styleSources.Logger);
        }

        return await GetRasterStylePlanAsync(styleCatalog, storageLayerId, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static RasterStylePlan? ResolveSavedStylePlan(
        MetadataV2Object resource,
        int storageLayerId,
        RasterStyleSources styleSources)
        => styleSources.Converter is null
            ? null
            : ResolveSavedDrawingInfoStyle(
                resource, storageLayerId, new SavedDrawingInfoContext(styleSources.Converter, styleSources.Logger))?.Plan;

    internal static RasterStylePlan? ResolveSavedStylePlan(
        MetadataV2Object resource,
        int storageLayerId,
        IGeoServicesStyleConverter? converter)
        => converter is null
            ? null
            : ResolveSavedDrawingInfoStyle(resource, storageLayerId, new SavedDrawingInfoContext(converter, null))?.Plan;

    internal static bool IsSavedDrawingInfoKey(string key)
        => key is SavedDrawingInfoExtensionKey or LegacyDrawingInfoExtensionKey;

    internal static bool TryGetSavedDrawingInfo(MetadataV2Object resource, out JsonElement drawingInfo)
    {
        if (resource.Extensions is { } extensions
            && (extensions.TryGetValue(SavedDrawingInfoExtensionKey, out drawingInfo)
                || extensions.TryGetValue(LegacyDrawingInfoExtensionKey, out drawingInfo))
            && drawingInfo.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        drawingInfo = default;
        return false;
    }

    // The MapLibre JSON a saved drawingInfo converts to, for renderers that take a style document.
    internal static string? ResolveSavedDrawingInfoMapLibreStyle(
        MetadataV2Object resource,
        int storageLayerId,
        IGeoServicesStyleConverter styleConverter)
        => ResolveSavedDrawingInfoStyle(
            resource, storageLayerId, new SavedDrawingInfoContext(styleConverter, null))?.MapLibreStyleJson;

    private static ConvertedSavedStyle? ResolveSavedDrawingInfoStyle(
        MetadataV2Object resource,
        int storageLayerId,
        SavedDrawingInfoContext context)
    {
        if (!TryGetSavedDrawingInfo(resource, out var drawingInfo))
        {
            return null;
        }

        // Conversion depends on the geometry type and layer name as well as the document.
        var key = new SavedStyleKey(
            storageLayerId,
            resource.ReadGeometryType(),
            resource.Metadata.Name,
            drawingInfo.GetRawText());
        if (_savedDrawingInfoStyleCache.Find(storageLayerId) is { } cached && cached.Key == key)
        {
            return cached.Style;
        }

        var converted = ConvertSavedDrawingInfo(drawingInfo, key, context);
        _savedDrawingInfoStyleCache.Store(storageLayerId, converted);
        return converted.Style;
    }

    private static CachedSavedStyle ConvertSavedDrawingInfo(
        JsonElement drawingInfo,
        SavedStyleKey key,
        SavedDrawingInfoContext context)
    {
        try
        {
            var conversion = context.Converter.Convert(drawingInfo, key.StorageLayerId, key.LayerName, key.GeometryType);
            var plan = BuildRasterStylePlanFromJson(conversion.MapLibreStyleJson, context.Logger);
            return new CachedSavedStyle(key, StyleTranslator.HasDrawableLayer(plan.StyleLayers)
                ? new ConvertedSavedStyle(conversion.MapLibreStyleJson, plan)
                : null);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // The admin endpoint stores any JSON object; one the converter cannot handle must not
            // fail every render of the layer, so it logs a warning and falls back to the catalog style.
            RasterMapRenderingPipelineLog.SavedDrawingInfoConversionFailed(
                context.Logger ?? NullLogger.Instance,
                key.StorageLayerId,
                key.LayerName,
                ex);
            return new CachedSavedStyle(key, null);
        }
    }

    private readonly record struct SavedDrawingInfoContext(IGeoServicesStyleConverter Converter, ILogger? Logger);

    private readonly record struct SavedStyleKey(
        int StorageLayerId,
        MetadataV2GeometryType GeometryType,
        string LayerName,
        string DrawingInfoJson);

    private sealed record ConvertedSavedStyle(string MapLibreStyleJson, RasterStylePlan Plan);

    private sealed record CachedSavedStyle(SavedStyleKey Key, ConvertedSavedStyle? Style);
}
