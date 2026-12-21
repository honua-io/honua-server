// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;

namespace Honua.Infrastructure.Rendering;

internal static partial class RasterMapRenderingPipeline
{
    internal sealed record PreparedRasterStyle(RasterStylePlan Plan, FeatureProviderQueryRouter.StyledQuery? Query);

    internal sealed record PreparedCallerStyle(MetadataV2Object Resource, PreparedRasterStyle Style);

    // Relationships need independent checks of the keys on both sides. Otherwise a single
    // batch can resolve the caller's schema and default style before the secured feature read.
    internal static async ValueTask<PreparedCallerStyle?> TryPrepareCallerStyleAsync(
        RasterStyleSources sources, MetadataV2ServiceLayerTriple layer, CancellationToken cancellationToken)
    {
        if (layer.Resource.Relationships.Count != 0 || layer.StorageLayerId is not { } layerId ||
            sources.Router is not { } router || sources.Masks is not FieldMaskSource masks ||
            sources.Catalog is not IRegisteredStylePolicyLookup catalog ||
            TryGetSavedDrawingInfo(layer.Resource, out _))
        {
            return null;
        }

        var lookup = new FieldMaskSource.CallerStyleLookup(masks, layer.Resource, catalog);
        var query = await router.TryPrepareStyledQueryAsync(layer, lookup, cancellationToken).ConfigureAwait(false);
        return query is null || lookup.CallerResource is not { } resource ? null
            : new PreparedCallerStyle(resource, new PreparedRasterStyle(GetRasterStylePlan(query.Style, layerId), query));
    }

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
