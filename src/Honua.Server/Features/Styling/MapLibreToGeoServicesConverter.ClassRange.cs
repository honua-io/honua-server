// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreToGeoServicesConverter
{
    private readonly record struct ClassRangeBound(string Comparison, double Value);

    // A classBreaks guard bounds the field to [minValue, last classMaxValue]: [">=", ["get", f], n] and ["<=", ["get", f], n].
    private static ClassRangeBound? ParseClassRangeBound(JsonElement term, string field)
    {
        if (term.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var items = term.EnumerateArray().ToArray();
        if (items.Length != 3
            || items[0].ValueKind != JsonValueKind.String
            || items[0].GetString() is not (">=" or "<=")
            || !TryParseGetExpression(items[1], out var boundField)
            || !string.Equals(boundField, field, StringComparison.Ordinal)
            || !StyleParsingHelpers.TryGetDouble(items[2], out var bound))
        {
            return null;
        }

        return new ClassRangeBound(items[0].GetString()!, bound);
    }

    // Restores the renderer range a classBreaks case guard carries, which the step stops alone cannot express.
    private static void ApplyClassRange(Dictionary<string, object?> drawingInfo, JsonElement colorExpression)
    {
        if (colorExpression.ValueKind != JsonValueKind.Array
            || colorExpression.GetArrayLength() != 4
            || colorExpression[0].ValueKind != JsonValueKind.String
            || colorExpression[0].GetString() != "case"
            || colorExpression[1].ValueKind != JsonValueKind.Array
            || drawingInfo["renderer"] is not Dictionary<string, object?> renderer
            || renderer["classBreakInfos"] is not List<Dictionary<string, object?>> { Count: > 0 } classBreakInfos)
        {
            return;
        }

        var field = renderer["field"] as string ?? string.Empty;
        foreach (var term in colorExpression[1].EnumerateArray().Skip(3))
        {
            switch (ParseClassRangeBound(term, field))
            {
                case { Comparison: ">=" } lower:
                    renderer["minValue"] = lower.Value;
                    break;
                case { } upper:
                    ApplyUpperClassBound(classBreakInfos, upper.Value);
                    break;
            }
        }
    }

    private static void ApplyUpperClassBound(List<Dictionary<string, object?>> classBreakInfos, double upperValue)
    {
        while (classBreakInfos.Count > 1
            && classBreakInfos[^2]["classMaxValue"] is double previousMax
            && previousMax >= upperValue)
        {
            classBreakInfos.RemoveAt(classBreakInfos.Count - 1);
        }

        classBreakInfos[^1]["classMaxValue"] = upperValue;
        classBreakInfos[^1]["label"] = FormatClassLabel(upperValue);
    }
}
