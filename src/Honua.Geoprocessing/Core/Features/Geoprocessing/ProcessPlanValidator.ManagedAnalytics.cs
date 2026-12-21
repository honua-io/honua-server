// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    // Managed spatial-join (analytics.spatial-join-managed) allow-lists mirror the
    // ManagedSpatialJoinExecutor body so the validator rejects the same predicate /
    // statistic spellings the executor refuses at runtime. Distinct from the
    // PostGIS-protocol analytics.spatial-join (which also has 'contains') because
    // this managed join has no 'dwithin'/distance support.
    private static readonly HashSet<string> ManagedSpatialJoinPredicateValues =
        new(ProcessValueDomains.ManagedSpatialJoinPredicate, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ManagedSpatialJoinStatValues =
        new(ProcessValueDomains.ManagedSpatialJoinStat, StringComparer.OrdinalIgnoreCase);

    // analytics.spatial-join-managed reads two inline FeatureCollection data URIs
    // (input target + join reference), an optional predicate, and a 'statistics'
    // spec of semicolon-separated 'field:stat' pairs. input/join are declared-
    // required Text (the base validator enforces presence); here we mirror the
    // executor's predicate enum and the statistic spec shape so plans accepted at
    // validation are also accepted by the executor.
    private static void ValidateManagedSpatialJoinSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("predicate", out var predicateRaw)
            && !string.IsNullOrWhiteSpace(predicateRaw)
            && !ManagedSpatialJoinPredicateValues.Contains(predicateRaw.Trim()))
        {
            AddEnumViolation(step, "predicate", predicateRaw, "intersects, contains, within", violations);
        }

        if (!step.Inputs.TryGetValue("statistics", out var statsRaw)
            || string.IsNullOrWhiteSpace(statsRaw))
        {
            return;
        }

        foreach (var token in statsRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = token.Split(':', StringSplitOptions.TrimEntries);
            var statName = parts.Length >= 2 ? parts[1] : parts[0];
            var field = parts.Length >= 2 ? parts[0] : string.Empty;

            if (!ManagedSpatialJoinStatValues.Contains(statName))
            {
                AddRangeViolationIfNew(step, "statistics",
                    $"unsupported statistic '{statName}' in '{token}' (allowed: count, sum, mean, min, max)", violations);
                return;
            }

            // Every stat except count summarizes a numeric join field, so the
            // 'field:stat' form is required; the executor throws otherwise.
            if (!string.Equals(statName, "count", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(field))
            {
                AddRangeViolationIfNew(step, "statistics",
                    $"statistic '{statName}' requires a join field, e.g. 'fieldName:{statName}'", violations);
                return;
            }
        }
    }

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
}
