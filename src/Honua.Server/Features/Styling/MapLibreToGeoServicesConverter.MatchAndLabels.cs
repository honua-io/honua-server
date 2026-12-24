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

    // A match arm is labelled with one value or with an array of values that share its output.
    private static JsonElement[]? ReadMatchLabels(JsonElement labelElement)
    {
        JsonElement[] labels = labelElement.ValueKind == JsonValueKind.Array
            ? [.. labelElement.EnumerateArray()]
            : [labelElement];
        return labels.Length > 0 && labels.All(MapLibreStyleNormalizer.IsMatchLabelScalar) ? labels : null;
    }
}
