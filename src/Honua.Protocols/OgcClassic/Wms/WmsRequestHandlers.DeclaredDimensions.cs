// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    // A declared dimension is only advertised: the server has one map per layer, the one for the default value.
    // Drawing that map for any other value would show the wrong data without a sign.
    private static (List<string> Warnings, string? Error) ReadDeclaredDimensionValues(IQueryCollection query, WmsLayer[] layers)
    {
        var warnings = new List<string>();
        foreach (var dimension in layers.SelectMany(static layer => OgcClassicDeclaredDimensions.ReadWmsDimensions(layer.Resource)))
        {
            var parameter = DimensionParameter(dimension.Name);
            var requested = GetQueryValue(query, parameter);
            if (string.IsNullOrWhiteSpace(requested))
            {
                // A header holds printable ASCII only, and declared text can hold anything.
                if (dimension.Default is { } defaultValue && $"{dimension.Name}{defaultValue}".All(static c => c is >= ' ' and <= '~'))
                {
                    warnings.Add(BuildWmsDefaultWarning(dimension.Name, defaultValue));
                }
            }
            else if (!IsSameDimensionValue(requested, dimension.Default ?? dimension.Extent) && !AsksForAdvertisedCurrent(requested, dimension))
            {
                return ([], $"No map is available for this {parameter} value.");
            }
        }

        return (warnings, null);
    }

    private static bool AsksForAdvertisedCurrent(string requested, DeclaredWmsDimension dimension)
        => dimension.Current is "1" or "true" && string.Equals(requested.Trim(), "current", StringComparison.OrdinalIgnoreCase);

    private static string DimensionParameter(string dimensionName)
        => dimensionName.ToUpperInvariant() switch
        {
            "TIME" => "TIME",
            "ELEVATION" => "ELEVATION",
            var name => $"DIM_{name}"
        };

    private static bool IsSameDimensionValue(string left, string right)
    {
        var (first, second) = (left.Trim(), right.Trim());
        return string.Equals(first, second, StringComparison.OrdinalIgnoreCase)
               || (decimal.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var firstNumber)
                   && decimal.TryParse(second, NumberStyles.Float, CultureInfo.InvariantCulture, out var secondNumber)
                   && firstNumber == secondNumber)
               || (TryParseInstant(first, out var firstInstant) && TryParseInstant(second, out var secondInstant)
                   && firstInstant == secondInstant);
    }

    private static bool TryParseInstant(string value, out DateTimeOffset instant)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out instant);
}
