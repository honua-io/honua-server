// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Infrastructure.Crs;

// How many values a position has in each geographic, geocentric, projected and compound CRS.
// scripts/geoparquet/generate-crs-dimensions.py writes the embedded table from PROJ proj.db.
public static class CrsDimensionCatalog
{
    private const string ResourceName = "Honua.Core.Features.Infrastructure.Crs.Resources.crs-dimensions.txt";

    private static readonly Lazy<FrozenDictionary<int, int>> _dimensions =
        new(ReadDimensions, LazyThreadSafetyMode.ExecutionAndPublication);

    // Null for an unknown code.
    public static int? GetDimension(int srid)
        => _dimensions.Value.TryGetValue(SpatialReferenceExtensions.NormalizeWebMercatorSrid(srid), out var dimension)
            ? dimension
            : null;

    private static FrozenDictionary<int, int> ReadDimensions()
    {
        using var stream = typeof(CrsDimensionCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded CRS dimension table '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        var dimensions = new Dictionary<int, int>();
        while (reader.ReadLine() is { } line)
        {
            var separator = line.IndexOf(' ', StringComparison.Ordinal);
            var dimension = int.Parse(line.AsSpan(0, separator), CultureInfo.InvariantCulture);
            foreach (var code in CrsCodeRanges.Expand(line[(separator + 1)..]))
            {
                dimensions[code] = dimension;
            }
        }

        return dimensions.ToFrozenDictionary();
    }
}
