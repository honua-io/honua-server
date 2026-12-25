// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    // The server has one map per layer, the one for the default value of each declared dimension.
    private static (string[] Warnings, WmsParameterFault? Fault) ReadDeclaredDimensionValues(IQueryCollection query, WmsLayer[] layers)
    {
        var warnings = new List<string>();
        foreach (var dimension in layers.SelectMany(static layer => OgcClassicDeclaredDimensions.ReadWmsDimensions(layer.Resource)))
        {
            var parameter = DimensionParameter(dimension.Name);
            var requested = GetQueryValue(query, parameter);
            if (string.IsNullOrWhiteSpace(requested))
            {
                if (dimension.Default is not { } defaultValue)
                {
                    return ([], new("MissingDimensionValue", $"{parameter} is required, because the layer declares no default for it."));
                }

                warnings.Add(BuildWmsDefaultWarning(parameter, defaultValue, dimension.Units));
            }
            else if (!IsSameDimensionValue(requested, dimension.Default ?? dimension.Extent) && !AsksForAdvertisedCurrent(requested, dimension))
            {
                if (dimension is not { NearestValue: true, Default: { } nearestValue } || !CanBeRounded(requested, dimension))
                {
                    return ([], new("InvalidDimensionValue", $"No map is available for this {parameter} value."));
                }

                warnings.Add(BuildWmsNearestWarning(parameter, nearestValue, dimension.Units));
            }
        }

        // A header holds printable ASCII only, and declared text can hold anything.
        return ([.. warnings.Where(static warning => warning.All(static c => c is >= ' ' and <= '~')).Distinct(StringComparer.Ordinal)], null);
    }

    // Only a number or an instant has a nearest value. A list or a range has one for each of its values.
    private static bool CanBeRounded(string requested, DeclaredWmsDimension dimension)
    {
        // A range may end with a resolution, which is not a value.
        string[] values = [.. requested.Split(',').SelectMany(static item => item.Split('/').Take(2))];
        return (values.Length == 1 || dimension.MultipleValues)
               && Array.TrueForAll(values, value => IsNumber(value) || ReadInstant(value) is not null || AsksForAdvertisedCurrent(value, dimension));
    }

    private static bool IsNumber(string value)
        => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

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
               || (ReadInstant(first) is { } firstInstant && firstInstant == ReadInstant(second));
    }

    private static DateTimeOffset? ReadInstant(string value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant) ? instant : null;
}
