// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Infrastructure.Crs;

// Authoritative linear-unit-to-metre factors for every EPSG projected CRS (plus Web Mercator aliases).
// scripts/geoparquet/generate-epsg-linear-units.py writes the embedded table from PROJ proj.db.
public static class EpsgLinearUnitCatalog
{
    private const string ResourceName = "Honua.Core.Features.Infrastructure.Crs.Resources.epsg-linear-units.txt";
    private const int EpsgMetre = 9001;
    private const int EpsgFoot = 9002;
    private const int EpsgUsSurveyFoot = 9003;

    private static readonly Lazy<FrozenDictionary<int, double>> _factors =
        new(ReadFactors, LazyThreadSafetyMode.ExecutionAndPublication);

    public static double? GetLinearUnitToMeters(int srid)
    {
        var normalized = SpatialReferenceExtensions.NormalizeWebMercatorSrid(srid);
        return _factors.Value.TryGetValue(normalized, out var metersPerUnit)
            ? metersPerUnit
            : null;
    }

    private static FrozenDictionary<int, double> ReadFactors()
    {
        using var stream = typeof(EpsgLinearUnitCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded EPSG linear-unit table '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        var factors = new Dictionary<int, double>();
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            AddEntry(factors, line);
        }

        return factors.ToFrozenDictionary();
    }

    private static void AddEntry(Dictionary<int, double> factors, string line)
    {
        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3)
        {
            throw new InvalidOperationException($"Malformed EPSG linear-unit entry '{line}'.");
        }

        var uomCode = int.Parse(parts[0], CultureInfo.InvariantCulture);
        var factor = uomCode switch
        {
            EpsgMetre => 1d,
            EpsgFoot => CrsLinearUnitFactor.InternationalFootMeters,
            EpsgUsSurveyFoot => CrsLinearUnitFactor.UsSurveyFootMeters,
            _ => double.Parse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture)
        };

        foreach (var range in parts[2].Split(','))
        {
            var bounds = range.Split('-');
            var first = int.Parse(bounds[0], CultureInfo.InvariantCulture);
            var last = int.Parse(bounds[^1], CultureInfo.InvariantCulture);
            for (var code = first; code <= last; code++)
            {
                factors[code] = factor;
            }
        }
    }
}
