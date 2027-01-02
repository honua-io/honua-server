// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoservicesImportService
{
    private static void PopulateRendererMetadata(
        SortedDictionary<string, string> metadata,
        JsonElement drawingInfo,
        JsonElement renderer)
    {
        AddRendererMetadata(metadata, renderer, "field1");
        AddRendererMetadata(metadata, renderer, "field2");
        AddRendererMetadata(metadata, renderer, "field3");
        AddRendererMetadata(metadata, renderer, "normalizationField");
        AddRendererCategoryCounts(metadata, renderer);

        if (HasRendererComplexExpression(renderer))
        {
            metadata["hasComplexExpression"] = "true";
        }

        PopulateLabelingMetadata(metadata, drawingInfo);
    }

    private static void AddRendererCategoryCounts(SortedDictionary<string, string> metadata, JsonElement renderer)
    {
        if (TryGetUniqueValueCount(renderer) is int uniqueValueCount)
        {
            metadata["uniqueValueInfoCount"] = uniqueValueCount.ToString(CultureInfo.InvariantCulture);
        }

        if (TryGetArrayLength(renderer, "classBreakInfos") is int classBreakCount)
        {
            metadata["classBreakInfoCount"] = classBreakCount.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static int? TryGetUniqueValueCount(JsonElement renderer)
    {
        if (TryGetArrayLength(renderer, "uniqueValueInfos") is int infoCount)
        {
            return infoCount;
        }

        if (renderer.TryGetProperty("uniqueValueGroups", out var groups) &&
            groups.ValueKind == JsonValueKind.Array)
        {
            return CountUniqueValueGroupClasses(groups);
        }

        return null;
    }

    private static int CountUniqueValueGroupClasses(JsonElement groups)
    {
        var total = 0;
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind == JsonValueKind.Object &&
                TryGetArrayLength(group, "classes") is int classCount)
            {
                total += classCount;
            }
        }

        return total;
    }

    private static int? TryGetArrayLength(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.GetArrayLength()
            : null;

    private static bool HasRendererComplexExpression(JsonElement renderer)
    {
        if (!string.IsNullOrWhiteSpace(GetOptionalStringProperty(renderer, "valueExpression")) ||
            !string.IsNullOrWhiteSpace(GetOptionalStringProperty(renderer, "rotationExpression")))
        {
            return true;
        }

        return renderer.TryGetProperty("visualVariables", out var visualVariables) &&
               visualVariables.ValueKind == JsonValueKind.Array &&
               HasVisualVariableExpression(visualVariables);
    }

    private static bool HasVisualVariableExpression(JsonElement visualVariables)
    {
        foreach (var variable in visualVariables.EnumerateArray())
        {
            if (variable.ValueKind == JsonValueKind.Object &&
                !string.IsNullOrWhiteSpace(GetOptionalStringProperty(variable, "valueExpression")))
            {
                return true;
            }
        }

        return false;
    }

    private static void PopulateLabelingMetadata(SortedDictionary<string, string> metadata, JsonElement drawingInfo)
    {
        if (!drawingInfo.TryGetProperty("labelingInfo", out var labelingInfo) ||
            labelingInfo.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var index = 0;
        foreach (var labelClass in labelingInfo.EnumerateArray())
        {
            if (labelClass.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            WriteLabelClassMetadata(metadata, labelClass, index);
            index++;
        }
    }

    private static void WriteLabelClassMetadata(SortedDictionary<string, string> metadata, JsonElement labelClass, int index)
    {
        var (expression, engine) = ExtractLabelClassExpression(labelClass);
        var hasExpression = !string.IsNullOrWhiteSpace(expression);
        var hasEngine = !string.IsNullOrWhiteSpace(engine);

        if (hasExpression)
        {
            metadata[$"labelClass.{index}.expression"] = expression!;
        }

        if (hasEngine)
        {
            metadata[$"labelClass.{index}.expressionEngine"] = engine!;
        }

        if (!hasExpression && !hasEngine)
        {
            metadata[$"labelClass.{index}.expression"] = string.Empty;
        }
    }

    private static (string? Expression, string? Engine) ExtractLabelClassExpression(JsonElement labelClass)
    {
        var engine = GetOptionalStringProperty(labelClass, "expressionEngine");
        if (labelClass.TryGetProperty("labelExpressionInfo", out var exprInfo) &&
            exprInfo.ValueKind == JsonValueKind.Object)
        {
            var resolved = ExtractLabelExpressionInfo(exprInfo, engine);
            if (!string.IsNullOrWhiteSpace(resolved.Expression))
            {
                return resolved;
            }

            engine = resolved.Engine;
        }

        var legacyExpression = GetOptionalStringProperty(labelClass, "labelExpression")
            ?? GetOptionalStringProperty(labelClass, "expression");
        return (legacyExpression, engine);
    }

    private static (string? Expression, string? Engine) ExtractLabelExpressionInfo(JsonElement exprInfo, string? engine)
    {
        var resolvedEngine = string.IsNullOrWhiteSpace(engine)
            ? GetOptionalStringProperty(exprInfo, "expressionEngine")
            : engine;

        var arcadeExpression = GetOptionalStringProperty(exprInfo, "expression");
        if (!string.IsNullOrWhiteSpace(arcadeExpression))
        {
            return (arcadeExpression, string.IsNullOrWhiteSpace(resolvedEngine) ? "Arcade" : resolvedEngine);
        }

        var templateValue = GetOptionalStringProperty(exprInfo, "value");
        return (templateValue, resolvedEngine);
    }
}
