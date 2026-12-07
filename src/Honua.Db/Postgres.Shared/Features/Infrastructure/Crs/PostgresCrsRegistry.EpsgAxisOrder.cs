// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.Infrastructure.Crs;

internal sealed partial class PostgresCrsRegistry
{
    // Well-known officially northing-first projected EPSG CRSs that are not present in the
    // embedded GeoParquet PROJJSON subset (DHDN / 3-degree Gauss-Kruger zones 2-5, CS EPSG:4530).
    private static readonly FrozenSet<int> _additionalNorthingFirstEpsgSrids = new[]
    {
        31466,
        31467,
        31468,
        31469,
    }.ToFrozenSet();

    private static readonly Lazy<FrozenDictionary<int, AxisOrder>> _catalogEpsgAxisOrders =
        new(BuildCatalogEpsgAxisOrders, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static AxisOrder? ResolveOfficialEpsgAxisOrder(int epsgCode)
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
}
