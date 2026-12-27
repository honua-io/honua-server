// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing.Execution;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    internal const int MaxSteps = 256;
    internal const int MaxInputsPerStep = 256;
    internal const int MaxViolations = 100;
    internal const int MaxDiagnosticValueLength = 128;

    private sealed record PlanValidationContext(
        IProcessCatalog Catalog,
        AnalyticsLimits AnalyticsLimits,
        List<GeoprocessingValidationFailure> Violations);

    private sealed record ParameterTypeCheckContext(
        Dictionary<string, ProcessParameterSpec> ParamsByName,
        HashSet<string> UnknownInputs,
        HashSet<string> FlaggedFields);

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
        var check = new ParameterTypeCheckContext(
            paramsByName,
            unknownInputs,
            CollectFlaggedFields(context.Violations, stepStartIndex));
        CheckParameterTypes(step, check, context.Violations);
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
        ParameterTypeCheckContext check,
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

            if (check.UnknownInputs.Contains(inputName))
            {
                continue;
            }

            var spec = check.ParamsByName[inputName];
            var truncatedPath = $"steps[{stepId}].inputs.{inputName}";
            if ((!spec.Required && string.IsNullOrWhiteSpace(inputValue))
                || check.FlaggedFields.Contains($"steps[{step.StepId}].inputs.{inputName}")
                || check.FlaggedFields.Contains(truncatedPath)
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
}
