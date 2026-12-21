// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing.Execution;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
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

        foreach (var step in plan.Steps)
        {
            if (step.Kind != AnalysisPlanStepKind.Geoprocess)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(step.ProcessId))
            {
                violations.Add(new GeoprocessingValidationFailure
                {
                    Code = "MISSING_PROCESS_ID",
                    Message = $"Geoprocess step '{step.StepId}' requires a process identifier.",
                    FieldPath = $"steps[{step.StepId}].process_id"
                });
                continue;
            }

            var definition = catalog.GetProcess(step.ProcessId);
            if (definition == null)
            {
                violations.Add(new GeoprocessingValidationFailure
                {
                    Code = "UNKNOWN_PROCESS",
                    Message = $"Process '{step.ProcessId}' referenced by step '{step.StepId}' is not in the catalog.",
                    FieldPath = $"steps[{step.StepId}].process_id"
                });
                continue;
            }

            var paramsByName = definition.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);

            // Declared-required: key must be present. Blank declared-required
            // values fall through to type validation so callers get a concrete
            // type-specific INVALID_PARAMETER_VALUE hint (e.g. empty layerId).
            foreach (var param in definition.Parameters)
            {
                if (!param.Required)
                {
                    continue;
                }

                if (!step.Inputs.ContainsKey(param.Name)
                    && !(param.AcceptsRasterSource && step.RasterSources?.ContainsKey(param.Name) == true))
                {
                    violations.Add(new GeoprocessingValidationFailure
                    {
                        Code = "MISSING_REQUIRED_PARAMETER",
                        Message = $"Step '{step.StepId}' is missing required parameter '{param.Name}' for process '{step.ProcessId}'.",
                        FieldPath = $"steps[{step.StepId}].inputs.{param.Name}"
                    });
                }
            }

            // Flag unknown parameter names up front so callers see typos before
            // other rules. Skips type/semantic validation for unknown params.
            var unknownInputs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (inputName, _) in step.Inputs)
            {
                if (paramsByName.ContainsKey(inputName))
                {
                    continue;
                }

                unknownInputs.Add(inputName);
                if (string.Equals(step.ProcessId, "sink.external-postgis", StringComparison.Ordinal)
                    && string.Equals(inputName, "connectionString", StringComparison.Ordinal))
                {
                    continue;
                }

                // The submit-time layer gate stamps the requester-authorized dataset layer onto
                // the step and authoring surfaces persist it with the plan, so a scheduled
                // workflow's stored plan legitimately carries this input. It is deliberately not
                // a catalog parameter -- it is server-owned, not caller-supplied -- and catalog
                // validation runs BEFORE the gate, so rejecting it here would fail every
                // correctly pinned workflow step.
                //
                // Admitting it is not a forgery hole: GeoprocessingLayerAccessGuard strips any
                // caller-supplied value before writing the layer it actually authorized, so a
                // value that survives validation is overwritten rather than trusted.
                if (string.Equals(step.ProcessId, EnrichmentJobExecutor.HandledProcessId, StringComparison.Ordinal)
                    && (string.Equals(inputName, EnrichmentJobExecutor.AuthorizedDatasetLayerInput, StringComparison.Ordinal)
                        || string.Equals(inputName, EnrichmentJobExecutor.AuthorizedSourceLayerInput, StringComparison.Ordinal)))
                {
                    continue;
                }

                violations.Add(new GeoprocessingValidationFailure
                {
                    Code = "UNKNOWN_PARAMETER",
                    Message = $"Step '{step.StepId}' supplies unknown parameter '{inputName}' for process '{step.ProcessId}'.",
                    FieldPath = $"steps[{step.StepId}].inputs.{inputName}"
                });
            }

            // Semantic rules (enum, conditional requiredness, numeric bounds)
            // run before type validation so blank conditional values surface as
            // MISSING_REQUIRED_PARAMETER — matching handler error semantics — and
            // so range violations emit a single, bound-aware message per field.
            ApplyProcessSemantics(step, analyticsLimits, violations);

            foreach (var (inputName, inputValue) in step.Inputs)
            {
                if (unknownInputs.Contains(inputName))
                {
                    continue;
                }

                var spec = paramsByName[inputName];
                var fieldPath = $"steps[{step.StepId}].inputs.{inputName}";

                // Blank values for optional parameters are "not supplied" to the
                // live handlers (SpatialAnalytics*.cs uses IsNullOrWhiteSpace).
                // Skipping them here keeps handler/validator behavior aligned.
                if (!spec.Required && string.IsNullOrWhiteSpace(inputValue))
                {
                    continue;
                }

                // Suppress duplicate INVALID/MISSING when a semantic rule already
                // flagged this field (range, conditional required, enum).
                if (violations.Any(v => v.FieldPath == fieldPath))
                {
                    continue;
                }

                if (!IsValidForType(inputValue, spec.ValueType, out var typeErrorDetail))
                {
                    violations.Add(new GeoprocessingValidationFailure
                    {
                        Code = "INVALID_PARAMETER_VALUE",
                        Message = $"Step '{step.StepId}' supplies invalid value for parameter '{inputName}' of process '{step.ProcessId}': {typeErrorDetail}.",
                        FieldPath = fieldPath
                    });
                }
            }
        }

        return (violations, warnings);
    }
}
