// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Infrastructure.Crs;

// The axis order EPSG defines for every geographic CRS and for every projected CRS whose first axis is the
// northing. scripts/geoparquet/generate-epsg-axis-order.py writes the embedded list.
public static class EpsgAxisOrderCatalog
{
    private const string ResourceName = "Honua.Core.Features.Infrastructure.Crs.Resources.epsg-axis-order.txt";
    private const string LatitudeFirst = "latitude-first";
    private const string LongitudeFirst = "longitude-first";
    private const string NorthingFirst = "northing-first";

    private static readonly Lazy<FrozenDictionary<int, string>> _axes =
        new(ReadAxes, LazyThreadSafetyMode.ExecutionAndPublication);

    // Null for a projected CRS that starts with the easting, and for an unknown code.
    public static AxisOrder? ResolveOfficialEpsgAxisOrder(int epsgCode)
        => _axes.Value.GetValueOrDefault(epsgCode) switch
        {
            null => null,
            LongitudeFirst => AxisOrder.EastNorth,
            _ => AxisOrder.NorthEast
        };

    public static AxisOrder ResolveAxisOrder(int epsgCode)
        => ResolveOfficialEpsgAxisOrder(epsgCode) ?? AxisOrder.EastNorth;

    public static bool IsGeographic(int epsgCode)
        => _axes.Value.GetValueOrDefault(epsgCode) is LatitudeFirst or LongitudeFirst;

    private static FrozenDictionary<int, string> ReadAxes()
    {
        using var stream = typeof(EpsgAxisOrderCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded EPSG axis order list '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        var axes = new Dictionary<int, string>();
        while (reader.ReadLine() is { } line)
        {
            var separator = line.IndexOf(' ', StringComparison.Ordinal);
            var order = line[..separator] switch
            {
                LatitudeFirst => LatitudeFirst,
                LongitudeFirst => LongitudeFirst,
                NorthingFirst => NorthingFirst,
                var unknown => throw new InvalidOperationException($"Unknown EPSG axis order '{unknown}'.")
            };
            foreach (var range in line[(separator + 1)..].Split(','))
            {
                var bounds = range.Split('-');
                var first = int.Parse(bounds[0], CultureInfo.InvariantCulture);
                var last = int.Parse(bounds[^1], CultureInfo.InvariantCulture);
                for (var code = first; code <= last; code++)
                {
                    axes[code] = order;
                }
            }
        }

        return axes.ToFrozenDictionary();
    }
}
