// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    internal readonly record struct LegendLayerDescriptor(
        MetadataV2Object Resource,
        int StorageLayerId,
        string DisplayName);

    private readonly record struct LegendPrefetchContext(
        HttpContext HttpContext,
        RasterStyleSources StyleSources,
        ILogger? Logger);

    internal static Task<(int Width, int Height)?> ResolveLegendDimensionForCapabilitiesAsync(
        HttpContext context,
        LegendLayerDescriptor layer,
        CancellationToken cancellationToken)
    {
        var styleCatalog = context.RequestServices.GetService<ILayerStyleCatalog>();
        if (styleCatalog is null)
        {
            return Task.FromResult<(int Width, int Height)?>(null);
        }

        var prefetch = new LegendPrefetchContext(
            context,
            new RasterStyleSources(styleCatalog, context.RequestServices.GetService<IGeoServicesStyleConverter>()),
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory));
        return ResolveLegendDimensionSafeAsync(prefetch, layer, cancellationToken);
    }

    private static async Task<Dictionary<int, (int Width, int Height)>> PrefetchLegendDimensionsAsync(
        HttpContext context,
        IReadOnlyList<WmsLayer> layers,
        CancellationToken cancellationToken)
    {
        var styleCatalog = context.RequestServices.GetService<ILayerStyleCatalog>();
        if (styleCatalog is null || layers.Count == 0)
        {
            return [];
        }

        var candidates = layers
            .Where(static layer => !OgcClassicRasterSupport.IsRasterResource(layer.Resource) && OgcClassicRasterSupport.ResourceHasGeometry(layer.Resource))
            .ToArray();
        if (candidates.Length == 0)
        {
            return [];
        }

        var prefetch = CreateLegendPrefetchContext(context, styleCatalog);
        var resolved = await RequestFanOut.SelectAsync(
            candidates,
            (layer, layerCancellation) => ResolveLegendDimensionSafeAsync(
                prefetch,
                new LegendLayerDescriptor(layer.Resource, layer.StorageLayerId, GetWmsLayerDisplayName(layer)),
                layerCancellation),
            cancellationToken).ConfigureAwait(false);

        return CollectLegendDimensions(candidates, resolved);
    }

    private static LegendPrefetchContext CreateLegendPrefetchContext(HttpContext context, ILayerStyleCatalog styleCatalog)
        => new(
            context,
            new RasterStyleSources(styleCatalog, context.RequestServices.GetService<IGeoServicesStyleConverter>()),
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory));

    private static Dictionary<int, (int Width, int Height)> CollectLegendDimensions(
        WmsLayer[] candidates,
        (int Width, int Height)?[] resolved)
    {
        var dimensions = new Dictionary<int, (int Width, int Height)>();
        for (var i = 0; i < candidates.Length; i++)
        {
            if (resolved[i] is { } size)
            {
                dimensions[candidates[i].StorageLayerId] = size;
            }
        }

        return dimensions;
    }

    private static async Task<(int Width, int Height)?> ResolveLegendDimensionSafeAsync(
        LegendPrefetchContext prefetch,
        LegendLayerDescriptor layer,
        CancellationToken cancellationToken)
    {
        try
        {
            var plan = await GetRasterStylePlanAsync(
                prefetch.StyleSources, layer.Resource, layer.StorageLayerId, cancellationToken).ConfigureAwait(false);
            if (!SupportsLegend(plan))
            {
                return null;
            }

            var withheld = await ResolveLegendWithheldFieldsAsync(
                prefetch.HttpContext, layer.Resource, cancellationToken).ConfigureAwait(false);
            var (entries, _) = BuildLegendEntries(
                plan,
                layer.DisplayName,
                RenderZoom.NotDerivable("the GetLegendGraphic request supplied no SCALE"),
                withheld);
            return LegendImageComposer.Measure(entries, DefaultLegendSwatchWidth, DefaultLegendSwatchHeight);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (prefetch.Logger is not null)
            {
                OgcClassicLog.LegendSkipped(prefetch.Logger, layer.StorageLayerId, layer.DisplayName, ex);
            }

            CapabilitiesBuildDegradation.Mark();
            return null;
        }
    }
}
