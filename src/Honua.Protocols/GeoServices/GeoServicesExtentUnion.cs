// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.GeoServices;

// Srid is the spatial reference the union is stated in; FallbackSrid applies to a resource that declares none.
internal readonly record struct ExtentUnionTarget(int Srid, int FallbackSrid, ICoordinateTransformService TransformService);

internal readonly record struct ExtentUnion
{
    internal required (double MinX, double MinY, double MaxX, double MaxY)? Extent { get; init; }

    // False when a bbox could not be projected and was left out, possibly for a passing reason.
    internal required bool IsComplete { get; init; }
}

internal static class GeoServicesExtentUnion
{
    // A bbox that cannot be projected is left out rather than added under a spatial reference it is not in.
    internal static async Task<ExtentUnion> ResolveAsync(
        IEnumerable<MetadataV2Object> resources,
        ExtentUnionTarget target,
        CancellationToken cancellationToken)
    {
        (double MinX, double MinY, double MaxX, double MaxY)? union = null;
        var isComplete = true;
        foreach (var resource in resources)
        {
            if (resource.ReadBbox() is not { } bbox)
            {
                continue;
            }

            var projected = await target.TransformService.TransformExtentAsync(
                bbox.West,
                bbox.South,
                bbox.East,
                bbox.North,
                resource.ReadSrid() ?? target.FallbackSrid,
                target.Srid,
                cancellationToken).ConfigureAwait(false);
            if (projected is not { } extent)
            {
                isComplete = false;
                continue;
            }

            union = union is { } current
                ? (Math.Min(current.MinX, extent.MinX),
                    Math.Min(current.MinY, extent.MinY),
                    Math.Max(current.MaxX, extent.MaxX),
                    Math.Max(current.MaxY, extent.MaxY))
                : extent;
        }

        return new ExtentUnion { Extent = union, IsComplete = isComplete };
    }
}
