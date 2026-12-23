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
}
