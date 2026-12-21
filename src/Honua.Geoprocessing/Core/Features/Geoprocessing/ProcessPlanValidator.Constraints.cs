// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    private static void ValidatePositiveLong(
        AnalysisPlanStep step,
        string parameter,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed <= 0)
        {
            AddRangeViolationIfNew(step, parameter, $"expected positive 64-bit integer, got '{value}'", violations);
        }
    }

    private static void ValidatePositiveIntegerList(
        AnalysisPlanStep step,
        string parameter,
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
            AddRangeViolationIfNew(step, parameter, "expected comma-separated positive integers", violations);
            return;
        }

        if (parts.Any(part => !int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 1))
        {
            AddRangeViolationIfNew(step, parameter, $"expected comma-separated positive integers, got '{raw}'", violations);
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

    private static void RequirePositiveFiniteDouble(
        AnalysisPlanStep step,
        string parameter,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || double.IsNaN(parsed) || double.IsInfinity(parsed)
            || parsed <= 0d)
        {
            AddRangeViolationIfNew(step, parameter, $"expected positive number, got '{value}'", violations);
        }
    }

    private static void RequireNonNegativeFiniteDouble(
        AnalysisPlanStep step,
        string parameter,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || double.IsNaN(parsed) || double.IsInfinity(parsed)
            || parsed < 0d)
        {
            AddRangeViolationIfNew(step, parameter, $"expected non-negative number, got '{value}'", violations);
        }
    }

    private static void RequireFiniteDouble(
        AnalysisPlanStep step,
        string parameter,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue(parameter, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || double.IsNaN(parsed) || double.IsInfinity(parsed))
        {
            AddRangeViolationIfNew(step, parameter, $"expected a finite number, got '{value}'", violations);
        }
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
}
