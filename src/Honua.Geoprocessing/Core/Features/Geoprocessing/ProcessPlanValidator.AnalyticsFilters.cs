// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Serialization;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    // Mirrors SpatialAnalyticsRequestHandlers.TryParseStatisticType so the
    // validator rejects the same statisticType values the handler would reject.
    private static readonly HashSet<string> StatisticTypeValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "count", "sum", "min", "max", "avg", "stddev", "var"
    };

    // Mirrors AnalyticsFeatureQueryFactory.IsDistanceBasedSpatialRelationship so
    // the validator rejects the same distance-based spatialRel values the
    // handler rejects (the analytics endpoints already overload `distance`).
    private static readonly HashSet<string> RejectedSpatialRelValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "withinDistance", "beyondDistance"
    };

    // Validates the structured Text inputs every analytics handler honors via
    // AnalyticsFeatureQueryFactory. Each parser is dependency-free so the
    // validator can apply the same rejections the handler would apply at
    // execution time, without needing IFilterExpressionService or layer metadata.
    private static void ApplySharedAnalyticsFilterSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateObjectIds(step, violations);

        // AnalyticsFeatureQueryFactory only inspects spatialRel inside its
        // geometry branch: if no `geometry` input is supplied, spatialRel is
        // never consulted and distance-based variants do not fail the request.
        // Gate the validator on the same signal so plans without geometry are
        // not rejected here for a value the handler would ignore.
        if (step.Inputs.TryGetValue("geometry", out var geometryRaw)
            && !string.IsNullOrWhiteSpace(geometryRaw))
        {
            ValidateSpatialRel(step, violations);
        }
    }

    // Mirrors AnalyticsFeatureQueryFactory.TryParseObjectIds — comma-separated
    // longs with empty entries skipped. Catches non-numeric inputs the handler
    // would 400 on, before they reach the SQL builder.
    private static void ValidateObjectIds(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue("objectIds", out var raw)
            || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Any(part => !long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
        {
            AddRangeViolationIfNew(step, "objectIds",
                $"expected comma-separated integer feature identifiers, got '{raw}'",
                violations);
        }
    }

    // Mirrors AnalyticsFeatureQueryFactory.IsDistanceBasedSpatialRelationship —
    // distance-based spatialRel values would collide with the operation-specific
    // `distance` parameter, so the handler 400s and the validator must too.
    private static void ValidateSpatialRel(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue("spatialRel", out var raw)
            || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (RejectedSpatialRelValues.Contains(raw.Trim()))
        {
            AddRangeViolationIfNew(step, "spatialRel",
                $"distance-based spatial relationships (withinDistance / beyondDistance) are not supported; use the operation-specific 'distance' parameter or apply the predicate via the 'where' clause instead, got '{raw}'",
                violations);
        }
    }

    // Mirrors SpatialAnalyticsRequestHandlers.TryParseOutStatisticsJson — accepts
    // either a JSON array or a single object that the handler wraps into an
    // array, and enforces statisticType ∈ supported set + non-empty field names.
    private static void ValidateOutStatistics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue("outStatistics", out var raw)
            || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var fieldPath = $"steps[{step.StepId}].inputs.outStatistics";
        if (violations.Any(v => v.FieldPath == fieldPath))
        {
            return;
        }

        if (!TryValidateOutStatisticsJson(raw, out var error))
        {
            AddRangeViolationIfNew(step, "outStatistics", error, violations);
        }
    }

    private static bool TryValidateOutStatisticsJson(string raw, out string error)
    {
        error = "";
        // The handler wraps a single JSON object into a single-element array
        // before parsing, so the validator must accept the same shape.
        var json = raw.TrimStart().StartsWith('[') ? raw : $"[{raw}]";

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
            {
                error = "outStatistics must be a JSON array";
                return false;
            }

            foreach (var element in root.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    error = "each outStatistics entry must be a JSON object";
                    return false;
                }

                // Each field must be a JSON string — JsonElement.GetString()
                // throws InvalidOperationException for numeric/boolean/object
                // tokens, so syntactically valid JSON with the wrong value kind
                // would otherwise escape as an unhandled exception (500) rather
                // than surface as INVALID_PARAMETER_VALUE.
                var statisticTypeProp = JsonElementHelpers.ReadStringProperty(element, "statisticType");
                var onFieldProp = JsonElementHelpers.ReadStringProperty(element, "onStatisticField");
                var outFieldNameProp = JsonElementHelpers.ReadStringProperty(element, "outStatisticFieldName");
                var statisticType = statisticTypeProp.Value;
                var onField = onFieldProp.Value;
                var outFieldName = outFieldNameProp.Value;
                if (!statisticTypeProp.IsValid || !onFieldProp.IsValid || !outFieldNameProp.IsValid)
                {
                    error = "each outStatistics entry requires statisticType, onStatisticField, and outStatisticFieldName";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(statisticType)
                    || string.IsNullOrWhiteSpace(onField)
                    || string.IsNullOrWhiteSpace(outFieldName))
                {
                    error = "each outStatistics entry requires statisticType, onStatisticField, and outStatisticFieldName";
                    return false;
                }

                if (!StatisticTypeValues.Contains(statisticType))
                {
                    error = $"unsupported statisticType '{statisticType}' (allowed: count, sum, min, max, avg, stddev, var)";
                    return false;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            error = "outStatistics is not valid JSON.";
            return false;
        }
    }
}
