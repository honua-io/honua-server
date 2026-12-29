// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Services;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Edit;

public static partial class FeatureEditGate
{
    // A layer with z advertises no z default, so a geometry without z would erase stored elevations.
    public static IReadOnlyList<FeatureEditHookRejection> ValidateGeometryDimensions(
        MetadataV2Object resource,
        FeatureEditBatch batch)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource.Display?.HasZ != true)
        {
            return [];
        }

        return FeatureEditRows.Enumerate(batch)
            .Where(row => row.Feature?.Geometry is { } geometry && IsMissingOrNonFiniteZ(geometry))
            .Select(row => new FeatureEditHookRejection(
                row.Kind,
                row.Index,
                $"Layer '{resource.Metadata.Name}' has z values; the geometry must include z."))
            .ToArray();
    }

    private static bool IsMissingOrNonFiniteZ(byte[] geometry)
        => WkbSridNormalizer.TryGetDeclaredOrdinates(geometry, out var hasZ, out _)
            && (!hasZ || VertexDimensions.HasMissingOrNonFiniteZ(geometry));
}
