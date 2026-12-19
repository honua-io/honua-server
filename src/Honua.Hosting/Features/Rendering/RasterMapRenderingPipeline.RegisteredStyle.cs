// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Infrastructure.Rendering;

internal static partial class RasterMapRenderingPipeline
{
    internal readonly record struct PreparedRasterStyle(RasterStylePlan Plan, FeatureProviderQueryRouter.StyledQuery? Query);

    internal static async ValueTask<PreparedRasterStyle> PrepareRasterStyleAsync(
        RasterStyleSources sources, MetadataV2ServiceLayerTriple layer, CancellationToken cancellationToken)
    {
        var layerId = layer.StorageLayerId
            ?? throw new ArgumentException("The render layer must have a storage layer id.", nameof(layer));
        if (sources.Router is { } router &&
            sources.Catalog is IRegisteredLayerStyleLookup lookup &&
            (sources.Converter is null || !TryGetSavedDrawingInfo(layer.Resource, out _)))
        {
            var query = await router.TryPrepareStyledQueryAsync(layer, lookup, cancellationToken).ConfigureAwait(false);
            if (query is not null)
            {
                return new PreparedRasterStyle(GetRasterStylePlan(query.Style, layerId), query);
            }
        }

        var fallback = await GetRasterStylePlanAsync(sources, layer.Resource, layerId, cancellationToken).ConfigureAwait(false);
        return new PreparedRasterStyle(fallback, null);
    }
}
