// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Infrastructure.Services;

namespace Honua.Server.Features.Mobile.ScopedChangeFeed;

internal sealed class CanonicalScopedChangeAccessEvaluator(LayerReadSecurityResolver securityResolver)
    : IScopedChangeAccessEvaluator
{
    public FeatureQuery? SecuredQuery { get; private set; }

    public async ValueTask<bool> CanReadLayerAsync(int layerId, CancellationToken cancellationToken)
    {
        try
        {
            SecuredQuery = await securityResolver
                .ApplyAsync(layerId, new FeatureQuery(), cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (ResourceAccessDeniedException)
        {
            SecuredQuery = null;
            return false;
        }
    }

    // Row-level security and field masking are enforced at query time via SecuredQuery.
    // Returning true here prevents post-load bypass and keeps RLS-hidden rows mapped to
    // ScopedTombstoneReason.Deleted without exposing row existence.
    public bool CanReadFeature(Feature feature) => true;
}

internal sealed class CanonicalScopedChangeFeatureSource(
    IFeatureReader reader,
    CanonicalScopedChangeAccessEvaluator access) : IScopedChangeFeatureSource
{
    public async ValueTask<Feature?> GetCurrentFeatureAsync(
        int layerId,
        long objectId,
        CancellationToken cancellationToken)
    {
        var securedQuery = access.SecuredQuery
            ?? throw new InvalidOperationException("Layer read security must be resolved before reading features.");
        var query = securedQuery with { ObjectIds = [objectId], Limit = 1 };
        var result = await reader.QueryAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        return result.Items.Length > 0 ? result.Items[0] : (Feature?)null;
    }

    public bool IsWithinBounds(Feature feature, ScopedChangeFeedBounds bounds)
    {
        if (feature.Geometry is not { Length: > 0 } wkb)
        {
            return false;
        }

        try
        {
            var envelope = WkbReaderCache.Get().Read(wkb).EnvelopeInternal;
            return !envelope.IsNull
                   && envelope.MaxX >= bounds.MinX
                   && envelope.MinX <= bounds.MaxX
                   && envelope.MaxY >= bounds.MinY
                   && envelope.MinY <= bounds.MaxY;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
