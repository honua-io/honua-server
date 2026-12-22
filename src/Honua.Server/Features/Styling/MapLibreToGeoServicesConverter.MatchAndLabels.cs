// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Styling.Domain;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreToGeoServicesConverter
{
    private static List<UnsupportedSymbolizerInfo> CollectInitialDowngrades(JsonElement layersElement)
    {
        var downgrades = new List<UnsupportedSymbolizerInfo>();
        var hasTextLayer = layersElement.EnumerateArray().Any(candidate =>
            candidate.ValueKind == JsonValueKind.Object
            && TryGetLayerType(candidate, out var type)
            && string.Equals(type, "symbol", StringComparison.OrdinalIgnoreCase)
            && TryGetLayerLayout(candidate, out var layout)
            && layout.TryGetProperty("text-field", out var textField)
            && textField.ValueKind != JsonValueKind.Null);
        if (hasTextLayer)
        {
            downgrades.Add(Downgrade(
                "Text label layers are not converted to GeoServices labelingInfo; GeoServices clients render without labels."));
        }

        return downgrades;
    }

    private static bool TryAppendMatchStops(JsonElement labelElement, StyleColor color, List<MatchStop> stops)
    {
        if (labelElement.ValueKind == JsonValueKind.Array)
        {
            if (labelElement.GetArrayLength() == 0)
            {
                return false;
            }

            foreach (var entry in labelElement.EnumerateArray())
            {
                if (!IsMatchLabelScalar(entry))
                {
                    return false;
                }

                stops.Add(new MatchStop(ConvertValue(entry), color));
            }

            return true;
        }

        if (!IsMatchLabelScalar(labelElement))
        {
            return false;
        }

        stops.Add(new MatchStop(ConvertValue(labelElement), color));
        return true;
    }

    private static bool IsMatchLabelScalar(JsonElement element)
        => element.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;
}
