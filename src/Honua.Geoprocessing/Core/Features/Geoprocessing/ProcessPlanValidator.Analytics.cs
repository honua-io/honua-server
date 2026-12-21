// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;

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

    private static void ValidateClusterSemantics(
        AnalysisPlanStep step,
        AnalyticsLimits analyticsLimits,
        List<GeoprocessingValidationFailure> violations)
    {
        // algorithm must be one of the canonical values; empty defaults to dbscan.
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

        // Cluster eps — handler rejects <= MinEps (0) and > MaxDbscanEpsMeters.
        RequireDoubleInRange(
            step, "eps",
            minimumExclusive: ClusterQuery.MinEps,
            maximum: analyticsLimits.MaxDbscanEpsMeters,
            maximumUnit: "meters",
            violations);

        // minPoints — handler rejects < MinMinPoints (1). No upper bound.
        RequireIntAtLeast(step, "minPoints", ClusterQuery.MinMinPoints, violations);

        // k — handler rejects < MinK (1) or > MaxKMeansK.
        RequireIntInRange(step, "k", ClusterQuery.MinK, analyticsLimits.MaxKMeansK, violations);

        // outStatistics JSON syntax (handler parses via TryParseOutStatisticsJson).
        ValidateOutStatistics(step, violations);

        // Cluster handler rejects outStatistics unless returnHullPerCluster=true:
        // per-feature output cannot carry GROUP BY aggregates. Mirror here so the
        // validator does not admit plans the handler will 400.
        var hasOutStatistics = step.Inputs.TryGetValue("outStatistics", out var clusterStats)
            && !string.IsNullOrWhiteSpace(clusterStats);
        var returnHull = step.Inputs.TryGetValue("returnHullPerCluster", out var hullRaw)
            && !string.IsNullOrWhiteSpace(hullRaw)
            && bool.TryParse(hullRaw, out var parsedHull)
            && parsedHull;
        if (hasOutStatistics && !returnHull)
        {
            AddRangeViolationIfNew(step, "outStatistics",
                "outStatistics requires returnHullPerCluster=true; per-feature cluster assignments cannot carry aggregate statistics",
                violations);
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

    private static void ValidateBufferAggregateSemantics(
        AnalysisPlanStep step,
        AnalyticsLimits analyticsLimits,
        List<GeoprocessingValidationFailure> violations)
    {
        var hasUnit = step.Inputs.TryGetValue("unit", out var unitRaw)
            && !string.IsNullOrWhiteSpace(unitRaw);
        var unitLabel = hasUnit ? unitRaw!.Trim() : "meters";

        if (hasUnit && !BufferAggregateUnitValues.Contains(unitLabel))
        {
            AddEnumViolation(step, "unit", unitLabel, "meters, kilometers, feet, miles", violations);
            return;
        }

        // Buffer distance — handler accepts >= 0 (non-negative) and enforces the
        // MaxBufferDistanceMeters cap after unit conversion so non-meter units
        // cannot bypass the limit.
        if (!step.Inputs.TryGetValue("distance", out var distanceRaw)
            || string.IsNullOrWhiteSpace(distanceRaw))
        {
            return;
        }

        if (!double.TryParse(distanceRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var distance)
            || double.IsNaN(distance) || double.IsInfinity(distance)
            || distance < BufferAggregateQuery.MinDistanceMeters)
        {
            AddRangeViolationIfNew(step, "distance",
                $"expected non-negative number ≥ {BufferAggregateQuery.MinDistanceMeters.ToString(CultureInfo.InvariantCulture)}, got '{distanceRaw}'",
                violations);
            return;
        }

        var unit = ResolveBufferDistanceUnit(unitLabel);
        var distanceInMeters = ConvertDistanceToMeters(distance, unit);
        if (distanceInMeters > analyticsLimits.MaxBufferDistanceMeters)
        {
            AddRangeViolationIfNew(step, "distance",
                $"distance must not exceed {analyticsLimits.MaxBufferDistanceMeters.ToString(CultureInfo.InvariantCulture)} meters (in the supplied unit), got '{distanceRaw}'",
                violations);
        }

        // outStatistics JSON syntax (handler parses via TryParseOutStatisticsJson).
        ValidateOutStatistics(step, violations);

        // Buffer-aggregate handler rejects outStatistics unless dissolve=true:
        // per-feature output cannot carry GROUP BY aggregates. Mirror here so
        // the validator does not admit plans the handler will 400.
        var hasOutStatistics = step.Inputs.TryGetValue("outStatistics", out var bufferStats)
            && !string.IsNullOrWhiteSpace(bufferStats);
        // dissolve defaults to true; unparseable strings keep the default so
        // the type validator's INVALID_PARAMETER_VALUE for the bad flag is the
        // only error surfaced (no spurious cross-field violation here).
        var dissolve = true;
        if (step.Inputs.TryGetValue("dissolve", out var dissolveRaw)
            && !string.IsNullOrWhiteSpace(dissolveRaw)
            && bool.TryParse(dissolveRaw, out var parsedDissolve))
        {
            dissolve = parsedDissolve;
        }
        if (hasOutStatistics && !dissolve)
        {
            AddRangeViolationIfNew(step, "outStatistics",
                "outStatistics requires dissolve=true; per-feature buffers cannot carry aggregate statistics",
                violations);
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
