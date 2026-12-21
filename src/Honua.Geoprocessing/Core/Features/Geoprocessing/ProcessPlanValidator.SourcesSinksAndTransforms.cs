// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Sql;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Geoprocessing.Execution;
using NetTopologySuite.IO;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    // Buffer requires a strictly positive finite distance and decodable non-empty WKB geometry.
    private static void ValidateGeometryBufferSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        RequirePositiveFiniteDouble(step, "distance", violations);
        ValidateBufferWkbPayload(step, violations);
    }

    private static void ValidateBufferWkbPayload(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue("wkb", out var wkbRaw)
            || string.IsNullOrWhiteSpace(wkbRaw)
            || DecodeNonEmptyBase64(wkbRaw) is not { } wkbBytes)
        {
            return;
        }

        try
        {
            var geometry = FilterParserGeometryGuard.ParseWkbGeometry(wkbBytes, "wkb");
            if (geometry.IsEmpty)
            {
                AddRangeViolationIfNew(step, "wkb", "expected non-empty WKB geometry payload", violations);
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or ParseException or ArgumentException or IndexOutOfRangeException or IOException)
        {
            AddRangeViolationIfNew(step, "wkb", "expected valid WKB geometry payload", violations);
        }
    }

    private static byte[]? DecodeNonEmptyBase64(string value)
    {
        var buffer = new byte[value.Length];
        return Convert.TryFromBase64String(value, buffer, out var written) && written > 0
            ? buffer[..written]
            : null;
    }

    private static void ValidateExternalPostgisSinkSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.ContainsKey("connectionString"))
        {
            AddRangeViolationIfNew(step, "connectionString",
                "inline connection strings are not accepted; use connectionName or connectionId", violations);
        }

        var hasConnectionName = step.Inputs.TryGetValue("connectionName", out var connectionName)
            && !string.IsNullOrWhiteSpace(connectionName);
        var hasConnectionId = step.Inputs.TryGetValue("connectionId", out var connectionId)
            && !string.IsNullOrWhiteSpace(connectionId);
        if (!hasConnectionName && !hasConnectionId)
        {
            RequireConditionalParameter(step, "connectionName", "no connectionId is supplied", violations);
        }
        else if (hasConnectionName && hasConnectionId)
        {
            AddRangeViolationIfNew(step, "connectionId",
                "supply exactly one of connectionName or connectionId", violations);
        }
        else if (hasConnectionId && !Guid.TryParse(connectionId, out _))
        {
            AddRangeViolationIfNew(step, "connectionId", $"expected a valid GUID, got '{connectionId}'", violations);
        }

        // Identifiers cannot be parameterized in DDL/DML, so the executor rejects any
        // value outside ^[A-Za-z_][A-Za-z0-9_]*$. Mirror that here for table/schema/
        // geometryColumn so the validator does not admit plans the executor will refuse.
        ValidatePostgisIdentifier(step, "table", violations);
        ValidatePostgisIdentifier(step, "schema", violations);
        ValidatePostgisIdentifier(step, "geometryColumn", violations);
    }

    private static void ValidateExternalPostgisWhere(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue("where", out var where)
            || string.IsNullOrWhiteSpace(where))
        {
            return;
        }

        // ExternalPostgisDagSource appends the predicate inside one SELECT.
        var sql = "SELECT 1 FROM \"t\" WHERE (" + where + ")";
        try
        {
            ReadOnlyDynamicSql.ValidateReadOnlySingleStatement(sql);
            _ = new GeoServicesSqlParser().Parse(where);
        }
        catch (ArgumentException)
        {
            AddRangeViolationIfNew(step, "where",
                "expected a supported filter expression without a statement separator, comment, or mutating SQL",
                violations);
        }
    }

    private static void ValidatePostgisIdentifier(
        AnalysisPlanStep step,
        string parameter,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue(parameter, out var value)
            && !string.IsNullOrWhiteSpace(value)
            && !IsSimpleIdentifier(value))
        {
            AddRangeViolationIfNew(step, parameter,
                $"expected an identifier matching ^[A-Za-z_][A-Za-z0-9_]*$, got '{value}'", violations);
        }
    }

    private static void ValidateOgrSourceSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // Mirror the native worker's argv boundary before dispatch. Empty values
        // retain the optional input's omission semantics; whitespace is invalid.
        if (step.Inputs.TryGetValue("layerName", out var layerName)
            && !string.IsNullOrEmpty(layerName)
            && (string.IsNullOrWhiteSpace(layerName) || layerName.Length > 1024
                || layerName.StartsWith('-') || layerName.Any(char.IsControl)))
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "INVALID_PARAMETER_VALUE",
                Message = "layerName must be a nonempty layer name, not a command option.",
                FieldPath = $"steps[{step.StepId}].inputs.layerName"
            });
        }
    }

    private static void ValidateGeoJsonSourceSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        var hasInline = step.Inputs.TryGetValue("inline", out var inline) && !string.IsNullOrWhiteSpace(inline);
        var hasInput = step.Inputs.TryGetValue("input", out var input) && !string.IsNullOrWhiteSpace(input);

        if (!hasInline && !hasInput)
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "MISSING_REQUIRED_PARAMETER",
                Message = $"Step '{step.StepId}' requires an 'inline' GeoJSON document or an 'input' data URI for process '{step.ProcessId}'.",
                FieldPath = $"steps[{step.StepId}].inputs.inline"
            });
        }
    }

    private static readonly HashSet<string> SpatialFilterPredicateValues =
        new(ProcessValueDomains.SpatialFilterPredicate, StringComparer.OrdinalIgnoreCase);

    // Only the syntax is shared: the layer-source window accepts extents that a region bbox refuses.
    private static void ValidateBboxSyntax(
        AnalysisPlanStep step,
        string bbox,
        List<GeoprocessingValidationFailure> violations)
    {
        if (RegionBbox.TryParse(bbox) is null)
        {
            AddBboxSyntaxViolation(step, bbox, violations);
        }
    }

    private static void ValidateRegionBbox(
        AnalysisPlanStep step,
        string bbox,
        List<GeoprocessingValidationFailure> violations)
    {
        if (RegionBbox.TryParse(bbox) is not { } region)
        {
            AddBboxSyntaxViolation(step, bbox, violations);
        }
        else if (region.DescribeInvalidExtent() is { } problem)
        {
            AddRangeViolationIfNew(step, "bbox", $"{problem}, got '{bbox}'", violations);
        }
    }

    private static void AddBboxSyntaxViolation(
        AnalysisPlanStep step,
        string bbox,
        List<GeoprocessingValidationFailure> violations)
        => AddRangeViolationIfNew(step, "bbox",
            $"expected 'minX,minY,maxX,maxY' with four finite numeric values, got '{bbox}'", violations);

    private static void ValidateSpatialFilterSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        RequireRegion(step, violations);

        if (step.Inputs.TryGetValue("predicate", out var predicateRaw)
            && !string.IsNullOrWhiteSpace(predicateRaw)
            && !SpatialFilterPredicateValues.Contains(predicateRaw.Trim()))
        {
            AddEnumViolation(step, "predicate", predicateRaw, "intersects, within", violations);
        }
    }

    private static void ValidateClipTransformSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
        => RequireRegion(step, violations);

    // Both spatial-filter and clip require exactly a region — one of bbox/wkt —
    // mirroring the executor's FeatureRegion contract.
    private static void RequireRegion(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        var hasBbox = step.Inputs.TryGetValue("bbox", out var bbox) && !string.IsNullOrWhiteSpace(bbox);
        var hasWkt = step.Inputs.TryGetValue("wkt", out var wkt) && !string.IsNullOrWhiteSpace(wkt);

        if (!hasBbox && !hasWkt)
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "MISSING_REQUIRED_PARAMETER",
                Message = $"Step '{step.StepId}' requires a 'bbox' or 'wkt' region for process '{step.ProcessId}'.",
                FieldPath = $"steps[{step.StepId}].inputs.bbox"
            });
        }
        else if (hasBbox)
        {
            ValidateRegionBbox(step, bbox!, violations);
        }
    }

    private static void ValidateDedupTransformSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        var hasKeys = step.Inputs.TryGetValue("keys", out var keys) && !string.IsNullOrWhiteSpace(keys);
        var useGeometry = step.Inputs.TryGetValue("geometry", out var geom)
            && !string.IsNullOrWhiteSpace(geom)
            && bool.TryParse(geom, out var parsed) && parsed;

        if (!hasKeys && !useGeometry)
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "MISSING_REQUIRED_PARAMETER",
                Message = $"Step '{step.StepId}' requires a 'keys' attribute list, 'geometry=true', or both for process '{step.ProcessId}'.",
                FieldPath = $"steps[{step.StepId}].inputs.keys"
            });
        }
    }

    // GeoETL transform enum allow-lists mirror the executor bodies reconciled from
    // feat/geoetl-baseline so the validator rejects the same values the executors
    // would refuse at runtime.
    private static readonly HashSet<string> AttributeCastTargetTypes =
        new(ProcessValueDomains.AttributeCastTargetType, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AttributeCastOnErrorValues =
        new(ProcessValueDomains.AttributeCastOnError, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ComputedFieldOps =
        new(ProcessValueDomains.ComputedFieldOp, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AttributeFilterOps =
        new(ProcessValueDomains.AttributeFilterOp, StringComparer.OrdinalIgnoreCase);

    private static void ValidateAttributeCastSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("to", out var toRaw)
            && !string.IsNullOrWhiteSpace(toRaw)
            && !AttributeCastTargetTypes.Contains(toRaw.Trim()))
        {
            AddEnumViolation(step, "to", toRaw, "int, long, double, bool, string", violations);
        }

        if (step.Inputs.TryGetValue("onError", out var onErrorRaw)
            && !string.IsNullOrWhiteSpace(onErrorRaw)
            && !AttributeCastOnErrorValues.Contains(onErrorRaw.Trim()))
        {
            AddEnumViolation(step, "onError", onErrorRaw, "drop, null, keep", violations);
        }
    }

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
            AddEnumViolation(step, "op", op, "concat, add, subtract, multiply, divide, const", violations);
            return;
        }

        // Conditional requiredness mirrors the executor's RequireOption calls.
        if (string.Equals(op, "concat", StringComparison.OrdinalIgnoreCase))
        {
            RequireConditionalParameter(step, "fields", "op=concat", violations);
        }
        else if (!string.Equals(op, "const", StringComparison.OrdinalIgnoreCase))
        {
            RequireConditionalParameter(step, "left", $"op={op}", violations);
            RequireConditionalParameter(step, "right", $"op={op}", violations);
        }
    }

    private static void ValidateAttributeFilterSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("op", out var opRaw)
            && !string.IsNullOrWhiteSpace(opRaw)
            && !AttributeFilterOps.Contains(opRaw.Trim()))
        {
            AddEnumViolation(step, "op", opRaw, "eq, neq, gt, gte, lt, lte, contains, exists", violations);
        }
    }
}
