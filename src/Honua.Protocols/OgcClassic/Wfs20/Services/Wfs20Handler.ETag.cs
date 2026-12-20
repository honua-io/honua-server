// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private readonly record struct SingleFeatureETagSource(
        MetadataV2Object Resource,
        FeatureQuery Query,
        Feature Snapshot);

    private readonly record struct PagedETagTarget(
        MetadataV2Object Resource,
        FeatureQuery Query,
        string? ResourceId);

    private static void TryApplyPagedSingleFeatureETag(
        HttpContext context,
        PagedETagTarget target,
        PagedGetFeatureResult pagedResult)
    {
        if (string.IsNullOrWhiteSpace(target.ResourceId) ||
            pagedResult.ReturnedCount != 1 ||
            pagedResult.SingleFeature is not { } pagedSingle)
        {
            return;
        }

        TrySetSingleFeatureETag(context, new SingleFeatureETagSource(target.Resource, target.Query, pagedSingle));
    }

    private static void TrySetSingleFeatureETag(
        HttpContext context,
        SingleFeatureETagSource source)
    {
        var query = source.Query;
        if (!query.ObjectIds.HasValue || query.ObjectIds.Value.Length != 1)
        {
            return;
        }

        if (query.OutFields is { IsDefaultOrEmpty: false })
        {
            return;
        }

        var storageSrid = source.Resource.ReadSrid() ?? query.SpatialReferenceSrid;
        if (query.OutputSrid.HasValue && storageSrid.HasValue && query.OutputSrid != storageSrid)
        {
            return;
        }

        // Hash the exact storage-SRID snapshot serialized in this response; never re-read.
        context.Response.Headers.ETag = FeatureVersionToken.Compute(
            source.Snapshot,
            source.Resource.HiddenSchemaFieldNames());
    }
}
