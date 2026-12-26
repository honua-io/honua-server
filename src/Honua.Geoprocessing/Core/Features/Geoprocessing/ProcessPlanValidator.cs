// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Serialization;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Geoprocessing.Execution;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    // NumPy element-wise functions the map-algebra allow-list admits. Mirrors
    // MapAlgebraExpression.AllowedFunctions in the worker.
    private static readonly HashSet<string> MapAlgebraFunctions = new(StringComparer.Ordinal)
    {
        "abs", "absolute", "minimum", "maximum", "sqrt", "exp", "log", "log10",
        "power", "where", "clip", "sign", "floor", "ceil", "mod", "fmod",
        "sin", "cos", "tan", "arctan", "nan_to_num"
    };

    private static readonly HashSet<string> ComputeTierValues =
        new(ProcessValueDomains.ComputeTier, StringComparer.OrdinalIgnoreCase);

    // Mirrors SpatialAnalyticsRequestHandlers.TryParseStatisticType so the
    // validator rejects the same statisticType values the handler would reject.
    private static readonly HashSet<string> StatisticTypeValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "count", "sum", "min", "max", "avg", "stddev", "var"
    };

    internal const int MaxSteps = 256;
    internal const int MaxInputsPerStep = 256;
    internal const int MaxViolations = 100;
    internal const int MaxDiagnosticValueLength = 128;

    public static (List<GeoprocessingValidationFailure> Violations, List<string> Warnings) Validate(
        AnalysisPlan plan,
        IProcessCatalog catalog)
        => Validate(plan, catalog, new AnalyticsLimits());

    public static (List<GeoprocessingValidationFailure> Violations, List<string> Warnings) Validate(
        AnalysisPlan plan,
        IProcessCatalog catalog,
        AnalyticsLimits analyticsLimits)
    {
        var violations = new List<GeoprocessingValidationFailure>();
        var warnings = new List<string>();
        if (plan.Steps.Count > MaxSteps)
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "TOO_MANY_STEPS",
                Message = $"Analysis plan contains {plan.Steps.Count} steps, which exceeds the maximum of {MaxSteps}.",
                FieldPath = "steps"
            });
            return (violations, warnings);
        }

        var context = new PlanValidationContext(catalog, analyticsLimits, violations);
        foreach (var step in plan.Steps)
        {
            if (violations.Count >= MaxViolations)
            {
                break;
            }

            if (step.Kind == AnalysisPlanStepKind.Geoprocess)
            {
                ValidateGeoprocessStep(step, context);
            }
        }

        return (violations, warnings);
    }

    private sealed record PlanValidationContext(
        IProcessCatalog Catalog,
        AnalyticsLimits AnalyticsLimits,
        List<GeoprocessingValidationFailure> Violations);

    private static string TruncateDiagnostic(string value)
        => value.Length <= MaxDiagnosticValueLength
            ? value
            : string.Concat(value.AsSpan(0, MaxDiagnosticValueLength - 3), "...");

    private static bool TryAddViolation(
        List<GeoprocessingValidationFailure> violations,
        GeoprocessingValidationFailure failure)
    {
        if (violations.Count >= MaxViolations)
        {
            return false;
        }

        violations.Add(failure);
        return true;
    }

    private static void ValidateGeoprocessStep(AnalysisPlanStep step, PlanValidationContext context)
    {
        var definition = ResolveValidatedProcessDefinition(step, context);
        if (definition is null)
        {
            return;
        }

        var stepId = TruncateDiagnostic(step.StepId);
        if (step.Inputs.Count > MaxInputsPerStep)
        {
            TryAddViolation(context.Violations, new GeoprocessingValidationFailure
            {
                Code = "TOO_MANY_INPUTS",
                Message = $"Step '{stepId}' supplies {step.Inputs.Count} inputs, which exceeds the maximum of {MaxInputsPerStep}.",
                FieldPath = $"steps[{stepId}].inputs"
            });
            return;
        }

        var stepStartIndex = context.Violations.Count;
        var paramsByName = definition.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        CheckMissingRequiredParameters(step, definition, context.Violations);
        var unknownInputs = CheckUnknownParameters(step, paramsByName, context.Violations);
        ApplyProcessSemantics(step, context.AnalyticsLimits, context.Violations);
        TrimViolationsToLimit(context.Violations);
        CheckParameterTypes(step, (paramsByName, unknownInputs), CollectFlaggedFields(context.Violations, stepStartIndex), context.Violations);
    }

    private static ProcessDefinition? ResolveValidatedProcessDefinition(AnalysisPlanStep step, PlanValidationContext context)
    {
        var stepId = TruncateDiagnostic(step.StepId);
        if (string.IsNullOrWhiteSpace(step.ProcessId))
        {
            TryAddViolation(context.Violations, new GeoprocessingValidationFailure
            {
                Code = "MISSING_PROCESS_ID",
                Message = $"Geoprocess step '{stepId}' requires a process identifier.",
                FieldPath = $"steps[{stepId}].process_id"
            });
            return null;
        }

        var definition = context.Catalog.GetProcess(step.ProcessId);
        if (definition is not null)
        {
            return definition;
        }

        var processId = TruncateDiagnostic(step.ProcessId!);
        TryAddViolation(context.Violations, new GeoprocessingValidationFailure
        {
            Code = "UNKNOWN_PROCESS",
            Message = $"Process '{processId}' referenced by step '{stepId}' is not in the catalog.",
            FieldPath = $"steps[{stepId}].process_id"
        });
        return null;
    }

    private static void TrimViolationsToLimit(List<GeoprocessingValidationFailure> violations)
    {
        if (violations.Count > MaxViolations)
        {
            violations.RemoveRange(MaxViolations, violations.Count - MaxViolations);
        }
    }

    private static void CheckMissingRequiredParameters(
        AnalysisPlanStep step,
        ProcessDefinition definition,
        List<GeoprocessingValidationFailure> violations)
    {
        var stepId = TruncateDiagnostic(step.StepId);
        var processId = TruncateDiagnostic(step.ProcessId!);
        foreach (var param in definition.Parameters)
        {
            if (!param.Required)
            {
                continue;
            }

            if (!step.Inputs.ContainsKey(param.Name)
                && !(param.AcceptsRasterSource && step.RasterSources?.ContainsKey(param.Name) == true))
            {
                if (!TryAddViolation(violations, new GeoprocessingValidationFailure
                {
                    Code = "MISSING_REQUIRED_PARAMETER",
                    Message = $"Step '{stepId}' is missing required parameter '{param.Name}' for process '{processId}'.",
                    FieldPath = $"steps[{stepId}].inputs.{param.Name}"
                }))
                {
                    return;
                }
            }
        }
    }

    private static HashSet<string> CheckUnknownParameters(
        AnalysisPlanStep step,
        Dictionary<string, ProcessParameterSpec> paramsByName,
        List<GeoprocessingValidationFailure> violations)
    {
        var unknownInputs = new HashSet<string>(StringComparer.Ordinal);
        var stepId = TruncateDiagnostic(step.StepId);
        var processId = TruncateDiagnostic(step.ProcessId!);
        foreach (var (inputName, _) in step.Inputs)
        {
            if (paramsByName.ContainsKey(inputName))
            {
                continue;
            }

            unknownInputs.Add(inputName);
            if (IsServerOwnedOrAllowedExtraInput(step.ProcessId!, inputName))
            {
                continue;
            }

            var displayInput = TruncateDiagnostic(inputName);
            if (!TryAddViolation(violations, new GeoprocessingValidationFailure
            {
                Code = "UNKNOWN_PARAMETER",
                Message = $"Step '{stepId}' supplies unknown parameter '{displayInput}' for process '{processId}'.",
                FieldPath = $"steps[{stepId}].inputs.{displayInput}"
            }))
            {
                break;
            }
        }

        return unknownInputs;
    }

    private static bool IsServerOwnedOrAllowedExtraInput(string processId, string inputName)
        => (string.Equals(processId, "sink.external-postgis", StringComparison.Ordinal)
                && string.Equals(inputName, "connectionString", StringComparison.Ordinal))
            || (string.Equals(processId, EnrichmentJobExecutor.HandledProcessId, StringComparison.Ordinal)
                && (string.Equals(inputName, EnrichmentJobExecutor.AuthorizedDatasetLayerInput, StringComparison.Ordinal)
                    || string.Equals(inputName, EnrichmentJobExecutor.AuthorizedSourceLayerInput, StringComparison.Ordinal)));

    private static HashSet<string> CollectFlaggedFields(
        List<GeoprocessingValidationFailure> violations, int startIndex)
    {
        var flagged = new HashSet<string>(StringComparer.Ordinal);
        for (var i = startIndex; i < violations.Count; i++)
        {
            if (violations[i].FieldPath is { } fieldPath)
            {
                flagged.Add(fieldPath);
            }
        }

        return flagged;
    }

    private static void CheckParameterTypes(
        AnalysisPlanStep step,
        (Dictionary<string, ProcessParameterSpec> ParamsByName, HashSet<string> UnknownInputs) metadata,
        HashSet<string> flaggedFields,
        List<GeoprocessingValidationFailure> violations)
    {
        var stepId = TruncateDiagnostic(step.StepId);
        var processId = TruncateDiagnostic(step.ProcessId!);
        foreach (var (inputName, inputValue) in step.Inputs)
        {
            if (violations.Count >= MaxViolations)
            {
                return;
            }

            if (metadata.UnknownInputs.Contains(inputName))
            {
                continue;
            }

            var spec = metadata.ParamsByName[inputName];
            var truncatedPath = $"steps[{stepId}].inputs.{inputName}";
            if ((!spec.Required && string.IsNullOrWhiteSpace(inputValue))
                || flaggedFields.Contains($"steps[{step.StepId}].inputs.{inputName}")
                || flaggedFields.Contains(truncatedPath)
                || (spec is { ValueType: ProcessParameterValueType.LayerId, LayerAccess: ProcessLayerAccess.Read }
                    && JobInputLayerBinder.IsLayerName(inputValue))
                || IsValidForType(inputValue, spec.ValueType, out var typeErrorDetail))
            {
                continue;
            }

            TryAddViolation(violations, new GeoprocessingValidationFailure
            {
                Code = "INVALID_PARAMETER_VALUE",
                Message = $"Step '{stepId}' supplies invalid value for parameter '{inputName}' of process '{processId}': {typeErrorDetail}.",
                FieldPath = truncatedPath
            });
        }
    }

    private static void ApplyProcessSemantics(
        AnalysisPlanStep step,
        AnalyticsLimits analyticsLimits,
        List<GeoprocessingValidationFailure> violations)
    {
        if (RasterGpuRoutingPolicy.IsEligible(step.ProcessId)
            && step.Inputs.TryGetValue(RasterGpuRoutingPolicy.ComputeTierParameterName, out var computeTier)
            && !string.IsNullOrWhiteSpace(computeTier)
            && !ComputeTierValues.Contains(computeTier.Trim()))
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "INVALID_PARAMETER_VALUE",
                Message = $"Step '{step.StepId}' supplies invalid computeTier '{computeTier.Trim()}' for process '{step.ProcessId}'. Allowed values: auto, cpu, gpu.",
                FieldPath = $"steps[{step.StepId}].inputs.{RasterGpuRoutingPolicy.ComputeTierParameterName}"
            });
        }

        switch (step.ProcessId)
        {
            case "geometry.buffer":
                ValidateGeometryBufferSemantics(step, violations);
                break;
            case "surface.slope":
                ValidateSurfaceSlopeSemantics(step, violations);
                break;
            case "surface.aspect":
                ValidateSharedRasterSourceSemantics(step, violations);
                break;
            case "surface.hillshade":
                ValidateSurfaceHillshadeSemantics(step, violations);
                break;
            case "surface.rugosity-tri":
            case "surface.rugosity-tpi":
            case "surface.roughness":
                ValidateSurfaceRugositySemantics(step, violations);
                break;
            case "raster.clip":
                ValidateSharedRasterSourceSemantics(step, violations);
                break;
            case "raster.reproject":
                ValidateRasterReprojectSemantics(step, violations);
                break;
            case "raster.statistics":
                ValidateRasterStatisticsSemantics(step, violations);
                break;
            case "raster.histogram":
                ValidateRasterHistogramSemantics(step, violations);
                break;
            case "raster.zonal-statistics":
                ValidateRasterZonalStatisticsSemantics(step, violations);
                break;
            case "raster.resample":
                ValidateRasterResampleSemantics(step, violations);
                break;
            case "raster.interpolate-idw":
                ValidateRasterInterpolateIdwSemantics(step, violations);
                break;
            case "raster.interpolate-kriging":
                ValidateRasterInterpolateKrigingSemantics(step, violations);
                break;
            case "raster.mosaic":
                ValidateRasterMosaicSemantics(step, violations);
                break;
            case "imagery.classify":
                // Delegated cloud inference. Shape/semantic validation only:
                // whether a backend is actually configured is a deployment concern the
                // static validator cannot see, so an unconfigured deployment surfaces
                // the clear "no cloud inference backend is configured" message as a
                // job failure at execution. Imagery is a configuration-dependent Job
                // capability and remains directly callable.
                ValidateImageryClassifySemantics(step, violations);
                break;
            case "raster.map-algebra":
                ValidateRasterMapAlgebraSemantics(step, violations);
                break;
            case "raster.spectral-index":
                ValidateRasterSpectralIndexSemantics(step, violations);
                break;
            case "raster.reclassify":
                ValidateRasterReclassifySemantics(step, violations);
                break;
            case "proximity.euclidean-distance":
                ValidateProximityEuclideanDistanceSemantics(step, violations);
                break;
            case "proximity.euclidean-allocation":
                // Allocation shares the distance op's parameter surface:
                // 'source' (required), optional maxDistance / distUnits / values. The
                // native worker computes the nearest-source raster via the custom
                // gdal_euclidean_allocation.py step.
                ValidateProximityEuclideanDistanceSemantics(step, violations);
                break;
            case "surface.contour":
                ValidateSurfaceContourSemantics(step, violations);
                break;
            case "surface.viewshed":
                ValidateSurfaceViewshedSemantics(step, violations);
                break;
            case "conversion.polygonize":
                ValidateConversionPolygonizeSemantics(step, violations);
                break;
            case "conversion.rasterize":
                ValidateConversionRasterizeSemantics(step, violations);
                break;
            case "conversion.geometry-format":
                ValidateGeometryFormatConversionSemantics(step, violations);
                break;
            case "conversion.feature-project":
                break;
            case "conversion.raster-format":
                ValidateConversionRasterFormatSemantics(step, violations);
                break;
            case "conversion.raster-reproject":
                ValidateRasterReprojectSemantics(step, violations);
                break;
            case "pcloud.translate":
                ValidatePointCloudTranslateSemantics(step, violations);
                break;
            case "analytics.cluster":
                ValidateClusterSemantics(step, analyticsLimits, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "analytics.spatial-join":
                ValidateSpatialJoinSemantics(step, analyticsLimits, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "analytics.spatial-join-managed":
                ValidateManagedSpatialJoinSemantics(step, violations);
                break;
            case "enrichment.enrich":
                ValidateEnrichmentSemantics(step, violations);
                break;
            case "analytics.cluster-managed":
                ValidateManagedClusterSemantics(step, violations);
                break;
            case "analytics.buffer-aggregate-managed":
                ValidateManagedBufferAggregateSemantics(step, violations);
                break;
            case "analytics.density-managed":
                ValidateManagedDensitySemantics(step, violations);
                break;
            case "analytics.hotspot-managed":
                ValidateManagedHotSpotSemantics(step, violations);
                break;
            case "analytics.density":
                ValidateDensitySemantics(step, analyticsLimits, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "analytics.buffer-aggregate":
                ValidateBufferAggregateSemantics(step, analyticsLimits, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "generalization.simplify-layer":
                ValidateSimplifyLayerSemantics(step, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "generalization.dissolve":
                ValidateDissolveSemantics(step, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "data-management.copy-features":
                ValidateCopyFeaturesSemantics(step, violations);
                break;
            case "data-management.delete-features":
                ValidateDeleteFeaturesSemantics(step, violations);
                break;
            case "data-management.calculate-field":
                ValidateCalculateFieldSemantics(step, violations);
                break;
            case "transform.attribute-rename":
                // from/to are declared-required Text; no extra enum semantics.
                break;
            case "transform.attribute-cast":
                ValidateAttributeCastSemantics(step, violations);
                break;
            case "transform.computed-field":
                ValidateComputedFieldSemantics(step, violations);
                break;
            case "transform.attribute-filter":
                ValidateAttributeFilterSemantics(step, violations);
                break;
            case "transform.spatial-filter":
                ValidateSpatialFilterSemantics(step, violations);
                break;
            case "transform.clip":
                ValidateClipTransformSemantics(step, violations);
                break;
            case "transform.dedup":
                ValidateDedupTransformSemantics(step, violations);
                break;
            case "transform.reproject":
                // fromSrid/toSrid are declared-required Srid; the type validator
                // enforces positive SRIDs. Unsupported datum-shift pairs are
                // rejected at execution time by the managed transform path.
                break;
            case "source.ogr":
                ValidateOgrSourceSemantics(step, violations);
                break;
            case "source.geojson":
                ValidateGeoJsonSourceSemantics(step, violations);
                break;
            case "source.csv":
                // 'inline' is declared-required Text; the base validator enforces it.
                break;
            case "sink.geojson-file":
            case "sink.quarantine":
                // input/path are declared-required Text; the base validator enforces them.
                break;
            case "sink.external-postgis":
                ValidateExternalPostgisSinkSemantics(step, violations);
                break;
            case "source.postgis":
                // The external-PostGIS source reuses the same secure-connection contract
                // as the sink: a registered connectionName XOR connectionId, never an
                // inline connection string. where is appended into the SELECT, so refuse
                // a predicate the read-only single-statement check would reject.
                ValidateExternalPostgisSinkSemantics(step, violations);
                ValidateExternalPostgisWhere(step, violations);
                break;
        }
    }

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

    private static readonly HashSet<string> ComputedFieldOps =
        new(ProcessValueDomains.ComputedFieldOp, StringComparer.OrdinalIgnoreCase);

    private static void ValidateComputedFieldSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        var hasExpression = step.Inputs.TryGetValue("expression", out var expressionRaw)
            && !string.IsNullOrWhiteSpace(expressionRaw);

        if (!step.Inputs.TryGetValue("op", out var opRaw) || string.IsNullOrWhiteSpace(opRaw))
        {
            // Absent 'op' is only legal in expression mode: ComputedFieldTransformExecutor
            // infers op=expression when 'expression' is supplied and otherwise throws
            // "missing required input 'op'". Returning silently let a mapping of input+target
            // alone be certified as translated when it can never run.
            if (!hasExpression)
            {
                violations.Add(new GeoprocessingValidationFailure
                {
                    Code = "MISSING_REQUIRED_PARAMETER",
                    Message = $"Step '{step.StepId}' must supply 'op' or 'expression' for process "
                        + $"'{step.ProcessId}': the computed-field transform infers op=expression only "
                        + "when 'expression' is present, and fails at execution otherwise.",
                    FieldPath = $"steps[{step.StepId}].inputs.op"
                });
            }

            return;
        }

        var op = opRaw.Trim();
        if (!ComputedFieldOps.Contains(op))
        {
            AddEnumViolation(step, "op", op, "concat, add, subtract, multiply, divide, const, expression", violations);
            return;
        }

        // Conditional requiredness mirrors the executor's RequireOption calls.
        if (string.Equals(op, "expression", StringComparison.OrdinalIgnoreCase))
        {
            RequireConditionalParameter(step, "expression", "op=expression", violations);
        }
        else if (string.Equals(op, "concat", StringComparison.OrdinalIgnoreCase))
        {
            RequireConditionalParameter(step, "fields", "op=concat", violations);
        }
        else if (!string.Equals(op, "const", StringComparison.OrdinalIgnoreCase))
        {
            RequireConditionalParameter(step, "left", $"op={op}", violations);
            RequireConditionalParameter(step, "right", $"op={op}", violations);
        }
    }

    // Mirror of MapAlgebraExpression.IsAllowed in the worker: gdal_calc.py eval()'s
    // the calc string, so an un-vetted expression is RCE. Admits only single-letter
    // band variables (within the supplied band count), numeric literals, a fixed
    // operator/grouping set, and an allow-list of NumPy functions.
    private static bool IsAllowedMapAlgebraExpression(string expression, int bandCount, out string error)
    {
        error = "";
        var expr = expression.Trim();
        if (expr.Length == 0)
        {
            error = "must not be empty";
            return false;
        }
        if (expr.Length > 2048)
        {
            error = "exceeds the maximum length of 2048 characters";
            return false;
        }

        var i = 0;
        var referencedAny = false;
        while (i < expr.Length)
        {
            var c = expr[i];
            if (char.IsWhiteSpace(c) || IsAllowedMapAlgebraSymbol(c))
            {
                i++;
                continue;
            }

            if (char.IsDigit(c) || c == '.')
            {
                while (i < expr.Length && (char.IsDigit(expr[i]) || expr[i] is '.' or 'e' or 'E'))
                {
                    i++;
                }
                continue;
            }

            if (char.IsAsciiLetter(c))
            {
                var start = i;
                while (i < expr.Length && char.IsAsciiLetterOrDigit(expr[i]))
                {
                    i++;
                }
                var identifier = expr[start..i];
                if (identifier.Length == 1 && identifier[0] is >= 'A' and <= 'Z')
                {
                    if (identifier[0] - 'A' >= bandCount)
                    {
                        error = $"references band variable '{identifier}' but only {bandCount} source raster(s) were supplied";
                        return false;
                    }
                    referencedAny = true;
                    continue;
                }
                if (MapAlgebraFunctions.Contains(identifier))
                {
                    continue;
                }
                error = $"contains a disallowed identifier '{identifier}'";
                return false;
            }

            error = $"contains a disallowed character '{c}'";
            return false;
        }

        if (!referencedAny)
        {
            error = "must reference at least one source band variable (A, B, …)";
            return false;
        }

        return true;
    }

    private static bool IsAllowedMapAlgebraSymbol(char c) => c switch
    {
        '+' or '-' or '*' or '/' or '%' or '(' or ')' or ',' or '.' => true,
        '<' or '>' or '=' or '!' or '&' or '|' or '^' or '~' => true,
        _ => false,
    };

    private const int MaxRemapEntries = 256;
    private const int MaxRemapLength = 16_384;

    // Mirror of GdalRasterReclassifyJobExecutor.TryBuildCalc's table parser: every
    // remap key/value must be numeric so the worker can fold it into a trusted calc.
    private static bool IsParseableRemap(string remap, out string error)
    {
        error = "";
        if (remap.Length > MaxRemapLength)
        {
            error = $"exceeds the maximum length of {MaxRemapLength.ToString(CultureInfo.InvariantCulture)} characters";
            return false;
        }

        var entries = remap.Split(';', MaxRemapEntries + 1, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
        {
            error = "must list at least one 'value:newValue' or 'lo..hi:newValue' entry";
            return false;
        }

        if (entries.Length > MaxRemapEntries)
        {
            error = $"exceeds the maximum of {MaxRemapEntries.ToString(CultureInfo.InvariantCulture)} entries";
            return false;
        }

        foreach (var entry in entries)
        {
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == entry.Length - 1)
            {
                error = $"entry '{entry}' must have the form 'value:newValue' or 'lo..hi:newValue'";
                return false;
            }

            var keyPart = entry[..colon].Trim();
            var valuePart = entry[(colon + 1)..].Trim();
            if (!IsFiniteNumber(valuePart))
            {
                error = $"entry '{entry}' has a non-numeric output value";
                return false;
            }

            var range = keyPart.IndexOf("..", StringComparison.Ordinal);
            if (range >= 0)
            {
                var loRaw = keyPart[..range].Trim();
                var hiRaw = keyPart[(range + 2)..].Trim();
                if (!IsFiniteNumber(loRaw) || !IsFiniteNumber(hiRaw))
                {
                    error = $"entry '{entry}' has a non-numeric range bound";
                    return false;
                }
                if (double.Parse(hiRaw, CultureInfo.InvariantCulture) <= double.Parse(loRaw, CultureInfo.InvariantCulture))
                {
                    error = $"entry '{entry}' must have lo < hi";
                    return false;
                }
            }
            else if (!IsFiniteNumber(keyPart))
            {
                error = $"entry '{entry}' has a non-numeric key";
                return false;
            }
        }

        return true;
    }

    private static bool IsFiniteNumber(string raw)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && !double.IsNaN(value) && !double.IsInfinity(value);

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

    private static void ValidateEnumList(
        AnalysisPlanStep step,
        string parameter,
        HashSet<string> allowedValues,
        string allowedList,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var raw)
            || string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            AddRangeViolationIfNew(step, parameter, $"expected comma-separated values from ({allowedList})", violations);
            return;
        }

        var invalidPart = parts.FirstOrDefault(part => !allowedValues.Contains(part));
        if (invalidPart is not null)
        {
            AddRangeViolationIfNew(step, parameter, $"'{invalidPart}' {ClosedValueSetPhrase}{allowedList})", violations);
        }
    }

    private const string ClosedValueSetPhrase = "is not in the allowed set (";

    private static void AddEnumViolation(
        AnalysisPlanStep step,
        string parameter,
        string actualValue,
        string allowedList,
        List<GeoprocessingValidationFailure> violations)
    {
        violations.Add(new GeoprocessingValidationFailure
        {
            Code = "INVALID_PARAMETER_VALUE",
            Message = $"Step '{step.StepId}' supplies invalid value for parameter '{parameter}' of process '{step.ProcessId}': '{actualValue}' {ClosedValueSetPhrase}{allowedList}).",
            FieldPath = $"steps[{step.StepId}].inputs.{parameter}"
        });
    }

    internal static bool IsClosedValueSetRejection(GeoprocessingValidationFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        return string.Equals(failure.Code, "INVALID_PARAMETER_VALUE", StringComparison.Ordinal)
            && failure.Message.Contains(ClosedValueSetPhrase, StringComparison.Ordinal);
    }

    private static void RequireConditionalParameter(
        AnalysisPlanStep step,
        string parameter,
        string condition,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue(parameter, out var value) && !string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var fieldPath = $"steps[{step.StepId}].inputs.{parameter}";
        if (violations.Any(v => v.Code == "MISSING_REQUIRED_PARAMETER" && v.FieldPath == fieldPath))
        {
            return;
        }

        violations.Add(new GeoprocessingValidationFailure
        {
            Code = "MISSING_REQUIRED_PARAMETER",
            Message = $"Step '{step.StepId}' is missing required parameter '{parameter}' for process '{step.ProcessId}' when {condition}.",
            FieldPath = fieldPath
        });
    }

    private static void RequireDoubleInRange(
        AnalysisPlanStep step,
        string parameter,
        double minimumExclusive,
        double maximum,
        string maximumUnit,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || double.IsNaN(parsed) || double.IsInfinity(parsed)
            || parsed <= minimumExclusive)
        {
            AddRangeViolationIfNew(step, parameter, $"expected positive number, got '{value}'", violations);
            return;
        }

        if (parsed > maximum)
        {
            AddRangeViolationIfNew(step, parameter,
                $"must not exceed {maximum.ToString(CultureInfo.InvariantCulture)} {maximumUnit}, got '{value}'",
                violations);
        }
    }

    private static void RequireDoubleInClosedRange(
        AnalysisPlanStep step,
        string parameter,
        double minimum,
        double maximum,
        string unit,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || double.IsNaN(parsed) || double.IsInfinity(parsed)
            || parsed < minimum
            || parsed > maximum)
        {
            AddRangeViolationIfNew(step, parameter,
                $"must be between {minimum.ToString(CultureInfo.InvariantCulture)} and {maximum.ToString(CultureInfo.InvariantCulture)} {unit}, got '{value}'",
                violations);
        }
    }

    private static void RequireIntAtLeast(
        AnalysisPlanStep step,
        string parameter,
        int minimum,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < minimum)
        {
            AddRangeViolationIfNew(step, parameter, $"expected integer ≥ {minimum}, got '{value}'", violations);
        }
    }

    private static void RequireIntExactly(
        AnalysisPlanStep step,
        string parameter,
        int expected,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed != expected)
        {
            AddRangeViolationIfNew(step, parameter, $"must equal {expected}, got '{value}'", violations);
        }
    }

    private static void RequireIntInRange(
        AnalysisPlanStep step,
        string parameter,
        int minimum,
        int maximum,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < minimum)
        {
            AddRangeViolationIfNew(step, parameter, $"expected integer ≥ {minimum}, got '{value}'", violations);
            return;
        }

        if (parsed > maximum)
        {
            AddRangeViolationIfNew(step, parameter, $"must not exceed {maximum}, got '{value}'", violations);
        }
    }

    // Range checks emit one violation per field, even when multiple bounds or
    // type checks would each report the same parameter. Keeps error payloads
    // small enough for user-facing surfaces without hiding any offending field.
    private static bool TryReadOptionalFinite(AnalysisPlanStep step, string parameter, out double value)
    {
        value = 0d;
        return step.Inputs.TryGetValue(parameter, out var raw)
            && !string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
    }

    private static void AddRangeViolationIfNew(
        AnalysisPlanStep step,
        string parameter,
        string detail,
        List<GeoprocessingValidationFailure> violations)
    {
        var fieldPath = $"steps[{step.StepId}].inputs.{parameter}";
        if (violations.Any(v => v.FieldPath == fieldPath))
        {
            return;
        }

        violations.Add(new GeoprocessingValidationFailure
        {
            Code = "INVALID_PARAMETER_VALUE",
            Message = $"Step '{step.StepId}' supplies invalid value for parameter '{parameter}' of process '{step.ProcessId}': {detail}.",
            FieldPath = fieldPath
        });
    }

    private static bool IsValidForType(string? value, ProcessParameterValueType type, out string errorDetail)
    {
        errorDetail = "";

        if (value is null)
        {
            errorDetail = "value must not be null";
            return false;
        }

        switch (type)
        {
            case ProcessParameterValueType.Text:
                // Required Text inputs reach this branch with blank values
                // (optional blanks are skipped upstream). Reject them here so
                // declared-required text parameters surface as
                // INVALID_PARAMETER_VALUE instead of silently passing — the
                // handlers treat IsNullOrWhiteSpace as "not supplied".
                if (string.IsNullOrWhiteSpace(value))
                {
                    errorDetail = "expected non-empty text value";
                    return false;
                }
                return true;

            case ProcessParameterValueType.WholeNumber:
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    errorDetail = $"expected 32-bit integer, got '{value}'";
                    return false;
                }
                return true;

            case ProcessParameterValueType.FloatingPoint:
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dbl)
                    || double.IsNaN(dbl)
                    || double.IsInfinity(dbl))
                {
                    errorDetail = $"expected finite floating-point number, got '{value}'";
                    return false;
                }
                return true;

            case ProcessParameterValueType.Flag:
                if (!bool.TryParse(value, out _))
                {
                    errorDetail = $"expected boolean flag ('true' or 'false'), got '{value}'";
                    return false;
                }
                return true;

            case ProcessParameterValueType.Srid:
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var srid) || srid <= 0)
                {
                    errorDetail = $"expected positive SRID, got '{value}'";
                    return false;
                }
                return true;

            case ProcessParameterValueType.Wkb:
                if (!TryDecodeBase64NonEmpty(value))
                {
                    errorDetail = "expected base64-encoded WKB";
                    return false;
                }
                return true;

            case ProcessParameterValueType.WkbArray:
                if (!TryDecodeWkbArray(value, out var arrayError))
                {
                    errorDetail = arrayError;
                    return false;
                }
                return true;

            case ProcessParameterValueType.LayerId:
                // Spatial analytics REST routes constrain {layerId:int} and the
                // handler joinLayerId path uses int.TryParse, so non-integer ids
                // are 400'd at execution. Match the live RouteParameterValidator
                // contract (layer id >= 0) — the shared test fixture uses 0 as a
                // valid layer id, so rejecting zero here would block plans the
                // runtime accepts.
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId)
                    || layerId < 0)
                {
                    errorDetail = $"expected a layer number or a published layer as 'service/layer number', got '{value}'";
                    return false;
                }
                return true;

            default:
                return true;
        }
    }

    private static bool TryDecodeBase64NonEmpty(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var buffer = new byte[value.Length];
        return Convert.TryFromBase64String(value, buffer, out var written) && written > 0;
    }

    private static bool TryDecodeWkbArray(string value, out string errorDetail)
    {
        errorDetail = "";

        if (string.IsNullOrWhiteSpace(value))
        {
            errorDetail = "expected JSON array of base64-encoded WKB strings";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                errorDetail = "expected JSON array of base64-encoded WKB strings";
                return false;
            }

            var index = 0;
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    errorDetail = $"WKB array element at index {index} is not a string";
                    return false;
                }

                var item = element.GetString();
                if (item is null || !TryDecodeBase64NonEmpty(item))
                {
                    errorDetail = $"WKB array element at index {index} is not a valid base64 WKB string";
                    return false;
                }

                index++;
            }

            if (index == 0)
            {
                errorDetail = "WKB array must contain at least one geometry";
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            errorDetail = "WKB array is not valid JSON.";
            return false;
        }
    }
}
