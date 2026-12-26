// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Ai.Protocols.Mcp.MapTools;

internal static class McpBboxCrsWarnings
{
    public static List<string> Build(
        IReadOnlyList<double>? bbox,
        int? bboxSrid,
        MetadataV2Object resource)
    {
        if (bbox is null || bbox.Count != 4)
        {
            return [];
        }

        var (minX, minY, maxX, maxY) = (bbox[0], bbox[1], bbox[2], bbox[3]);
        var srid = bboxSrid ?? 4326;
        var warnings = new List<string>();

        if (IsGeographicSrid(srid)
            && (Math.Abs(minX) > 180d || Math.Abs(maxX) > 180d
                || Math.Abs(minY) > 90d || Math.Abs(maxY) > 90d))
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "bbox ordinates [{0},{1},{2},{3}] exceed the valid geographic range (±180 lon / ±90 lat) for the "
                + "geographic bboxSrid={4}; the bbox may be in the wrong CRS (likely a projected CRS such as Web "
                + "Mercator/3857) and would then match 0 features. Pass the matching bboxSrid or reproject the bbox to lon/lat.",
                minX, minY, maxX, maxY, srid));
        }

        var spatial = resource.Spatial;
        var layerSrid = spatial?.SpatialReference?.ResolveSrid();
        if (spatial?.Bbox is { } extent && layerSrid == srid
            && (maxX < extent.West || minX > extent.East || maxY < extent.South || minY > extent.North))
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "bbox [{0},{1},{2},{3}] falls entirely outside the layer's known extent "
                + "[{4},{5},{6},{7}] (both in SRID {8}); it will match no features. Check the bbox CRS and values.",
                minX, minY, maxX, maxY, extent.West, extent.South, extent.East, extent.North, srid));
        }

        return warnings;
    }

    private static bool IsGeographicSrid(int srid)
        => srid > 0 && SpatialReference.Create(srid).IsGeographic;
}
