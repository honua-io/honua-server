// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.Json;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Infrastructure.Crs;

public static class EpsgAxisOrderCatalog
{
    // Officially northing-first projected EPSG CRSs not covered by the embedded GeoParquet
    // PROJJSON subset (Polish CS92, SWEREF99 TM, DHDN 3-degree Gauss-Kruger zones 2-5).
    private static readonly FrozenSet<int> _additionalNorthingFirstEpsgSrids = new[]
    {
        2180,
        3006,
        31466,
        31467,
        31468,
        31469,
    }.ToFrozenSet();

    private static readonly Lazy<FrozenDictionary<int, AxisOrder>> _catalogEpsgAxisOrders =
        new(BuildCatalogEpsgAxisOrders, LazyThreadSafetyMode.ExecutionAndPublication);

    public static AxisOrder? ResolveOfficialEpsgAxisOrder(int epsgCode)
    {
        if (_catalogEpsgAxisOrders.Value.TryGetValue(epsgCode, out var axisOrder))
        {
            return axisOrder;
        }

        return _additionalNorthingFirstEpsgSrids.Contains(epsgCode)
            ? AxisOrder.NorthEast
            : null;
    }

    private static FrozenDictionary<int, AxisOrder> BuildCatalogEpsgAxisOrders()
    {
        var map = new Dictionary<int, AxisOrder>();
        foreach (var srid in GeoParquetProjJsonCatalog.SupportedSrids)
        {
            if (GeoParquetProjJsonCatalog.TryGetProjJson(srid, out var projJson) &&
                ParseProjJsonAxisOrder(projJson) is { } axisOrder)
            {
                map[srid] = axisOrder;
            }
        }

        return map.ToFrozenDictionary();
    }

    private static AxisOrder? ParseProjJsonAxisOrder(string projJson)
    {
        using var document = JsonDocument.Parse(projJson);
        if (!document.RootElement.TryGetProperty("coordinate_system", out var coordinateSystem) ||
            !coordinateSystem.TryGetProperty("axis", out var axes) ||
            axes.ValueKind != JsonValueKind.Array ||
            axes.GetArrayLength() < 2)
        {
            return null;
        }

        var first = axes[0].TryGetProperty("direction", out var firstDir) ? firstDir.GetString() : null;
        var second = axes[1].TryGetProperty("direction", out var secondDir) ? secondDir.GetString() : null;
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second))
        {
            return null;
        }

        if (IsEastWest(first) && IsNorthSouth(second))
        {
            return AxisOrder.EastNorth;
        }

        if (IsNorthSouth(first) && IsEastWest(second))
        {
            return AxisOrder.NorthEast;
        }

        return null;
    }

    private static bool IsEastWest(string direction)
        => direction.Equals("east", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("west", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("easting", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("westing", StringComparison.OrdinalIgnoreCase);

    private static bool IsNorthSouth(string direction)
        => direction.Equals("north", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("south", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("northing", StringComparison.OrdinalIgnoreCase) ||
           direction.Equals("southing", StringComparison.OrdinalIgnoreCase);
}
