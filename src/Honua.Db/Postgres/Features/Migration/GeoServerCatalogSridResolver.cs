// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.Migration;

internal static class GeoServerCatalogSridResolver
{
    internal static int ResolveWorkspaceSrid(
        IReadOnlyList<GeoServerLayerInfo> layers,
        string workspaceName,
        int? requestedTargetSrid)
    {
        if (requestedTargetSrid.HasValue)
        {
            return SpatialReferenceExtensions.NormalizeWebMercatorSrid(requestedTargetSrid.Value);
        }

        foreach (var layer in layers)
        {
            if (!string.Equals(layer.WorkspaceName, workspaceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if ((ResolveSrid(layer.SRS) ?? ResolveSrid(layer.NativeBoundingBox?.CRS)) is { } srid)
            {
                return srid;
            }
        }

        return 4326;
    }

    internal static int ResolveLayerGroupSrid(
        GeoServerLayerGroupInfo layerGroup,
        IReadOnlyList<GeoServerLayerInfo> layers,
        int? requestedTargetSrid)
    {
        if (requestedTargetSrid.HasValue)
        {
            return SpatialReferenceExtensions.NormalizeWebMercatorSrid(requestedTargetSrid.Value);
        }

        if (ResolveSrid(layerGroup.Bounds?.CRS) is { } boundsSrid)
        {
            return boundsSrid;
        }

        foreach (var entry in layerGroup.Layers)
        {
            var memberWorkspace = string.IsNullOrWhiteSpace(entry.WorkspaceName)
                ? layerGroup.WorkspaceName
                : entry.WorkspaceName;
            var match = layers.FirstOrDefault(layer =>
                string.Equals(layer.Name, entry.Name, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(memberWorkspace) ||
                 string.Equals(layer.WorkspaceName, memberWorkspace, StringComparison.OrdinalIgnoreCase)));
            if (match is not null &&
                (ResolveSrid(match.SRS) ?? ResolveSrid(match.NativeBoundingBox?.CRS)) is { } memberSrid)
            {
                return memberSrid;
            }
        }

        return 4326;
    }

    internal static int? ResolveSrid(string? srs)
    {
        if (string.IsNullOrWhiteSpace(srs))
        {
            return null;
        }

        var separatorIndex = srs.LastIndexOf(':');
        var candidate = separatorIndex >= 0 ? srs[(separatorIndex + 1)..] : srs;
        return int.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var srid) && srid > 0
            ? SpatialReferenceExtensions.NormalizeWebMercatorSrid(srid)
            : null;
    }
}
