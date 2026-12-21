// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    // enrichment.enrich allow-lists mirror the EnrichmentJobExecutor body
    // so the validator rejects the same method/predicate/aggregate spellings the
    // executor refuses at runtime.
    private static readonly HashSet<string> EnrichmentMethodValues =
        new(ProcessValueDomains.EnrichmentMethod, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> EnrichmentDistanceMethodValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "within-distance", "within_distance", "dwithin"
    };

    // The nearest spellings EnrichmentJobExecutor.BuildPlan maps onto its nearest branch,
    // which carries attributes but computes no aggregates.
    private static readonly HashSet<string> EnrichmentNearestMethodValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "nearest-neighbor", "nearest_neighbor", "nearest"
    };

    // Enrichment owns its raw-'predicate' allow-list rather than borrowing the
    // PostGIS analytics.spatial-join set: the two happen to agree today, but they are
    // different contracts, and a change on the spatial-join side must not silently
    // widen or narrow what enrichment accepts. These four values are exactly what
    // EnrichmentJobExecutor.ParsePredicate maps and what the catalog advertises for
    // this parameter, so validation accepts precisely what execution runs. Note the
    // deliberately similar SpatialFilterPredicateValues elsewhere in this file is the
    // transform.spatial-filter set (intersects/within only) and is NOT applicable
    // here.
    private static readonly HashSet<string> EnrichmentPredicateValues =
        new(ProcessValueDomains.EnrichmentPredicate, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> EnrichmentAggregateStatValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "count", "sum", "mean", "avg", "average", "min", "max", "stddev", "std"
    };

    // enrichment.enrich resolves the enrichment dataset at execution, so
    // dataset-dependent defaults (default predicate) cannot be validated here.
    // This mirrors the executor's submit-time-checkable rules: exactly one source
    // (layerId XOR input), the method/predicate enums, the conditional distance
    // when the caller explicitly requests within-distance, and the 'aggregates'
    // field:stat grammar shared with the statistics tool pack.
    private static void ValidateEnrichmentSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        var hasLayerId = step.Inputs.TryGetValue("layerId", out var layerIdRaw)
            && !string.IsNullOrWhiteSpace(layerIdRaw);
        var hasInline = step.Inputs.TryGetValue("input", out var inputRaw)
            && !string.IsNullOrWhiteSpace(inputRaw);
        if (hasLayerId == hasInline)
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = hasLayerId ? "INVALID_PARAMETER_VALUE" : "MISSING_REQUIRED_PARAMETER",
                Message = $"Step '{step.StepId}' must supply EXACTLY ONE source for process '{step.ProcessId}': "
                    + "'layerId' (registered source layer) or 'input' (staged FeatureCollection data URI).",
                FieldPath = $"steps[{step.StepId}].inputs.layerId"
            });
        }

        // 'where'/'bbox' window the source.honua-layer read and are documented in the
        // catalog as layer-source-only. EnrichmentJobExecutor's inline branch parses the
        // staged FeatureCollection verbatim and applies neither, so accepting the
        // combination silently enriched every staged feature — an over-broad result the
        // caller never asked for. Refuse it at submission instead.
        if (hasInline)
        {
            RejectLayerOnlySourceFilter(step, "where", violations);
            RejectLayerOnlySourceFilter(step, "bbox", violations);
        }
        else if (step.Inputs.TryGetValue("bbox", out var bboxRaw) && !string.IsNullOrWhiteSpace(bboxRaw))
        {
            // Without this, a malformed bbox cleared the generic text-type check, queued a
            // job, and only failed deep inside the provider read as a generic source-read
            // error instead of an actionable parameter violation.
            ValidateBboxSyntax(step, bboxRaw, violations);
        }

        var hasMethod = step.Inputs.TryGetValue("method", out var methodRaw)
            && !string.IsNullOrWhiteSpace(methodRaw);
        if (hasMethod && !EnrichmentMethodValues.Contains(methodRaw!.Trim()))
        {
            AddEnumViolation(step, "method", methodRaw!,
                "intersects, point-in-polygon, within, within-distance, nearest-neighbor", violations);
        }

        // Only validate 'predicate' when it can actually take effect. EnrichmentJobExecutor's
        // BuildPlan reads it solely in its `case ""` branch — i.e. when 'method' is absent — so
        // 'method' genuinely takes precedence, as the published contract says and as the
        // wantsDistance computation below already assumes. Validating it unconditionally rejected
        // plans the executor would have run happily, and made an async submission fail where the
        // equivalent synchronous POST /api/enrich request succeeded.
        if (!hasMethod
            && step.Inputs.TryGetValue("predicate", out var predicateRaw)
            && !string.IsNullOrWhiteSpace(predicateRaw)
            && !EnrichmentPredicateValues.Contains(predicateRaw.Trim()))
        {
            AddEnumViolation(step, "predicate", predicateRaw, "intersects, contains, within, dwithin", violations);
        }

        var wantsDistance =
            (hasMethod && EnrichmentDistanceMethodValues.Contains(methodRaw!.Trim()))
            || (!hasMethod
                && step.Inputs.TryGetValue("predicate", out var effectivePredicate)
                && string.Equals(effectivePredicate?.Trim(), "dwithin", StringComparison.OrdinalIgnoreCase));
        if (wantsDistance)
        {
            RequireConditionalParameter(step, "distance", "method=within-distance", violations);
        }

        if (step.Inputs.TryGetValue("distance", out var distanceRaw)
            && !string.IsNullOrWhiteSpace(distanceRaw)
            && (!double.TryParse(distanceRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var distance)
                || !double.IsFinite(distance)
                || distance <= 0))
        {
            AddRangeViolationIfNew(step, "distance", "expected a finite positive number (CRS units)", violations);
        }

        if (step.Inputs.TryGetValue("maxCarriedMatchValues", out var budgetRaw)
            && !string.IsNullOrWhiteSpace(budgetRaw)
            && (!long.TryParse(budgetRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var budget)
                || budget < 0))
        {
            AddRangeViolationIfNew(step, "maxCarriedMatchValues", "expected a non-negative integer", violations);
        }

        if (step.Inputs.TryGetValue("maxInputFeatures", out var maxInputRaw)
            && !string.IsNullOrWhiteSpace(maxInputRaw)
            && (!int.TryParse(maxInputRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxInput)
                || maxInput <= 0))
        {
            AddRangeViolationIfNew(step, "maxInputFeatures", "expected a positive integer", violations);
        }

        if (!step.Inputs.TryGetValue("aggregates", out var aggregatesRaw)
            || string.IsNullOrWhiteSpace(aggregatesRaw))
        {
            return;
        }

        // The catalog advertises 'aggregates' as "join methods only", and the executor's
        // nearest branch returns straight after AnnotateNearest without ever consulting
        // plan.Stats — so this combination would succeed while silently omitting every
        // requested statistic. Aggregates summarise a MATCH SET; nearest-neighbor produces a
        // single closest feature per target and has no set to summarise, so there is nothing
        // meaningful to compute here. Refuse at submission rather than queue a job whose
        // output cannot carry what the request asked for.
        if (hasMethod && EnrichmentNearestMethodValues.Contains(methodRaw!.Trim()))
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "INVALID_PARAMETER_VALUE",
                Message = $"Step '{step.StepId}' supplies 'aggregates' with method='{methodRaw!.Trim()}' for process "
                    + $"'{step.ProcessId}': aggregates are computed over the matched dataset features and are "
                    + "supported on the join methods only (intersects, point-in-polygon, within, within-distance). "
                    + "The nearest-neighbor method annotates each target with its single closest dataset feature "
                    + "(NEAR_DIST) and has no match set to aggregate — remove 'aggregates', or use a join method.",
                FieldPath = $"steps[{step.StepId}].inputs.aggregates"
            });
            return;
        }

        foreach (var token in aggregatesRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = token.Split(':', StringSplitOptions.TrimEntries);
            var statName = parts.Length >= 2 ? parts[1] : parts[0];
            var field = parts.Length >= 2 ? parts[0] : string.Empty;

            if (!EnrichmentAggregateStatValues.Contains(statName))
            {
                AddRangeViolationIfNew(step, "aggregates",
                    $"unsupported statistic '{statName}' in '{token}' (allowed: count, sum, mean, min, max, stddev)", violations);
                return;
            }

            if (!string.Equals(statName, "count", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(field))
            {
                AddRangeViolationIfNew(step, "aggregates",
                    $"statistic '{statName}' requires a dataset field, e.g. 'fieldName:{statName}'", violations);
                return;
            }
        }
    }

    private static void RejectLayerOnlySourceFilter(
        AnalysisPlanStep step,
        string parameterName,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameterName, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        violations.Add(new GeoprocessingValidationFailure
        {
            Code = "INVALID_PARAMETER_VALUE",
            Message = $"Step '{step.StepId}' supplies '{parameterName}' with a staged 'input' source for process "
                + $"'{step.ProcessId}': '{parameterName}' windows the registered source layer read and is only "
                + $"valid with 'layerId'. A staged FeatureCollection is enriched verbatim — remove "
                + $"'{parameterName}', or filter the staged collection before submitting it.",
            FieldPath = $"steps[{step.StepId}].inputs.{parameterName}"
        });
    }

    // Only the syntax is shared: the layer-source window accepts extents that a region bbox refuses.
}
