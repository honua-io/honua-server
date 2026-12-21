// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    // Accepted enum values mirror the canonical spellings in the live handlers
    // (SpatialAnalyticsRequestHandlers.Clusters/SpatialJoin/Density/BufferAggregate).
    // Comparison is case-insensitive so validator and handler treat the same
    // caller input the same way.
    //
    // Every token set below is built from ProcessValueDomains, which BuiltInProcessCatalog
    // publishes verbatim as ProcessParameterSpec.AllowedValues, so the enforced domain and
    // the advertised choice list cannot drift apart.
    private static readonly HashSet<string> ClusterAlgorithmValues =
        new(ProcessValueDomains.ClusterAlgorithm, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SpatialJoinPredicateValues =
        new(ProcessValueDomains.SpatialJoinPredicate, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> DensityModeValues =
        new(ProcessValueDomains.DensityMode, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> BufferAggregateUnitValues =
        new(ProcessValueDomains.BufferAggregateUnit, StringComparer.OrdinalIgnoreCase);

    // Mirrors AnalyticsFeatureQueryFactory.IsDistanceBasedSpatialRelationship so
    // the validator rejects the same distance-based spatialRel values the
    // handler rejects (the analytics endpoints already overload `distance`).
    private static readonly HashSet<string> RejectedSpatialRelValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "withinDistance", "beyondDistance"
    };

    // Managed analytics counterparts read an inline FeatureCollection
    // and reject bad values at the executor with TransformInputException. These
    // validators mirror the executors' enum / conditional-required / range
    // checks so ValidatePlan rejects plans the executor would terminally fail.
    // The unsuffixed analytics.* ids stay layer-scoped + AnalyticsLimits-aware
    // (PostGIS sync path); these managed ids are FeatureCollection-scoped and
    // have no AnalyticsLimits upper bound (cellSize / eps are CRS units, not
    // meters, so the meter-based caps do not apply).
    private static void ValidateManagedClusterSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        var hasAlgorithm = step.Inputs.TryGetValue("algorithm", out var algorithmRaw)
            && !string.IsNullOrWhiteSpace(algorithmRaw);
        var algorithm = hasAlgorithm ? algorithmRaw!.Trim() : "dbscan";

        if (hasAlgorithm && !ClusterAlgorithmValues.Contains(algorithm))
        {
            AddEnumViolation(step, "algorithm", algorithm, "dbscan, kmeans", violations);
            return;
        }

        var isDbscan = string.Equals(algorithm, "dbscan", StringComparison.OrdinalIgnoreCase);
        var isKMeans = string.Equals(algorithm, "kmeans", StringComparison.OrdinalIgnoreCase)
            || string.Equals(algorithm, "k-means", StringComparison.OrdinalIgnoreCase);

        if (isDbscan)
        {
            RequireConditionalParameter(step, "eps", "algorithm=dbscan", violations);
            RequireConditionalParameter(step, "minPoints", "algorithm=dbscan", violations);
        }
        else if (isKMeans)
        {
            RequireConditionalParameter(step, "k", "algorithm=kmeans", violations);
        }

        // eps / minPoints / k bound checks mirror ManagedClusterExecutor.
        RequirePositiveFiniteDouble(step, "eps", violations);
        RequireIntAtLeast(step, "minPoints", 1, violations);
        RequireIntAtLeast(step, "k", 1, violations);
    }

    private static void ValidateManagedBufferAggregateSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("unit", out var unitRaw)
            && !string.IsNullOrWhiteSpace(unitRaw)
            && !BufferAggregateUnitValues.Contains(unitRaw.Trim()))
        {
            AddEnumViolation(step, "unit", unitRaw, "meters, kilometers, feet, miles", violations);
        }

        // distance must be a finite non-negative number (matches the executor).
        if (step.Inputs.TryGetValue("distance", out var distanceRaw)
            && !string.IsNullOrWhiteSpace(distanceRaw)
            && (!double.TryParse(distanceRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var distance)
                || double.IsNaN(distance) || double.IsInfinity(distance)
                || distance < 0d))
        {
            AddRangeViolationIfNew(step, "distance",
                $"expected non-negative finite number, got '{distanceRaw}'",
                violations);
        }
    }

    private static void ValidateManagedDensitySemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("mode", out var modeRaw)
            && !string.IsNullOrWhiteSpace(modeRaw)
            && !DensityModeValues.Contains(modeRaw.Trim()))
        {
            AddEnumViolation(step, "mode", modeRaw, "hex, square", violations);
        }

        // cellSize must be a finite positive number (CRS units, not meters).
        RequirePositiveFiniteDouble(step, "cellSize", violations);
    }

    private static void ValidateManagedHotSpotSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // The analysis field is mandatory: Gi* needs a numeric attribute to test.
        RequireConditionalParameter(step, "field", "running Hot Spot Analysis", violations);

        // distanceBand is the fixed-distance conceptualization of spatial
        // relationships; it must be a finite positive number in CRS units.
        RequireConditionalParameter(step, "distanceBand", "running Hot Spot Analysis", violations);
        RequirePositiveFiniteDouble(step, "distanceBand", violations);
    }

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

    private static void ValidateSpatialJoinSemantics(
        AnalysisPlanStep step,
        AnalyticsLimits analyticsLimits,
        List<GeoprocessingValidationFailure> violations)
    {
        var hasPredicate = step.Inputs.TryGetValue("predicate", out var predicateRaw)
            && !string.IsNullOrWhiteSpace(predicateRaw);
        var predicate = hasPredicate ? predicateRaw!.Trim() : "intersects";

        if (hasPredicate && !SpatialJoinPredicateValues.Contains(predicate))
        {
            AddEnumViolation(step, "predicate", predicate, "intersects, contains, within, dwithin", violations);
            return;
        }

        if (string.Equals(predicate, "dwithin", StringComparison.OrdinalIgnoreCase))
        {
            RequireConditionalParameter(step, "distance", "predicate=dwithin", violations);
        }

        // DWithin distance — handler rejects <= 0 and > MaxDWithinDistanceMeters.
        RequireDoubleInRange(
            step, "distance",
            minimumExclusive: 0d,
            maximum: analyticsLimits.MaxDWithinDistanceMeters,
            maximumUnit: "meters",
            violations);

        // Self-join guard: handler rejects joinLayerId == layerId because the SQL
        // builder cannot meaningfully self-join. Only fires when both ids parse
        // as ints; non-numeric ids are caught by the LayerId type validator.
        ValidateSpatialJoinJoinLayerId(step, violations);

        // outStatistics JSON syntax (handler parses via TryParseOutStatisticsJson).
        ValidateOutStatistics(step, violations);
    }

    private static void ValidateSpatialJoinJoinLayerId(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue("joinLayerId", out var joinRaw)
            || string.IsNullOrWhiteSpace(joinRaw)
            || !int.TryParse(joinRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var joinId))
        {
            return;
        }

        if (!step.Inputs.TryGetValue("layerId", out var layerRaw)
            || string.IsNullOrWhiteSpace(layerRaw)
            || !int.TryParse(layerRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
        {
            return;
        }

        if (joinId == layerId)
        {
            AddRangeViolationIfNew(step, "joinLayerId",
                "joinLayerId must differ from the target layerId (self-join is not supported)",
                violations);
        }
    }

    private static void ValidateDensitySemantics(
        AnalysisPlanStep step,
        AnalyticsLimits analyticsLimits,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("mode", out var modeRaw)
            && !string.IsNullOrWhiteSpace(modeRaw)
            && !DensityModeValues.Contains(modeRaw.Trim()))
        {
            AddEnumViolation(step, "mode", modeRaw, "hex, square", violations);
        }

        // cellSize — handler enforces Min/MaxDensityCellSizeMeters window (inclusive).
        RequireDoubleInClosedRange(
            step, "cellSize",
            minimum: analyticsLimits.MinDensityCellSizeMeters,
            maximum: analyticsLimits.MaxDensityCellSizeMeters,
            unit: "meters",
            violations);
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

    private static DistanceUnit ResolveBufferDistanceUnit(string unitLabel) => unitLabel.ToLowerInvariant() switch
    {
        "kilometers" or "kilometer" or "km" => DistanceUnit.Kilometers,
        "feet" or "foot" or "ft" => DistanceUnit.Feet,
        "miles" or "mile" or "mi" => DistanceUnit.Miles,
        _ => DistanceUnit.Meters,
    };

    // Mirrors SpatialAnalyticsRequestHandlers.BufferAggregate.ConvertDistanceToMeters
    // so validator caps agree bit-for-bit with the handler's pre-execute check.
    private static double ConvertDistanceToMeters(double distance, DistanceUnit unit) => unit switch
    {
        DistanceUnit.Kilometers => distance * 1000d,
        DistanceUnit.Feet => distance * 0.3048d,
        DistanceUnit.Miles => distance * 1609.344d,
        _ => distance,
    };
}
