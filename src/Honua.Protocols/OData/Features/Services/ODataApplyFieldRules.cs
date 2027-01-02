// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

// Checks the fields, functions, compute syntax, and aliases named in $apply against the
// caller-visible schema so invalid requests are refused with the cause named.
internal static class ODataApplyFieldRules
{
    internal const string LayerIdPseudoField = "layerid";

    private static readonly FrozenSet<string> _numericFunctions =
        new[] { "sum", "avg", "average", "min", "max" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> _countingFunctions =
        new[] { "count", "countdistinct" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static void Validate(ParsedAggregation aggregation, MetadataV2Object resource)
    {
        if (aggregation.Type == AggregationType.Compute)
        {
            _ = ValidateCompute(aggregation.FilterExpression, resource);
            return;
        }

        if (aggregation.Type is not (AggregationType.Aggregate or AggregationType.GroupBy))
        {
            return;
        }

        var outputNames = CollectGroupByFields(aggregation, resource);
        foreach (var aggregate in aggregation.Aggregates ?? [])
        {
            ValidateAggregate(aggregate, resource);
            if (!outputNames.Add(aggregate.Alias))
            {
                throw new ValidationException($"Duplicate or colliding alias '{aggregate.Alias}' in $apply.");
            }
        }
    }

    private static HashSet<string> CollectGroupByFields(ParsedAggregation aggregation, MetadataV2Object resource)
    {
        var outputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (aggregation.Type != AggregationType.GroupBy || !aggregation.GroupByFields.HasValue)
        {
            return outputNames;
        }

        foreach (var field in aggregation.GroupByFields.Value)
        {
            if (!FieldExists(resource, field))
            {
                throw UnknownField(field);
            }

            outputNames.Add(field);
        }

        return outputNames;
    }

    internal static ImmutableArray<ODataComputeExpression> ValidateCompute(
        string? computeExpression,
        MetadataV2Object resource)
    {
        var expressions = ParseComputeOrThrow(computeExpression);
        if (ODataComputeService.ValidateAliasesAgainstResource(expressions, resource) is { } aliasError)
        {
            throw new ValidationException(aliasError);
        }

        return expressions;
    }

    internal static ImmutableArray<ODataComputeExpression> ParseComputeOrThrow(string? computeExpression)
    {
        if (!ODataComputeService.TryParse(computeExpression, out var expressions, out var error) || expressions.IsDefaultOrEmpty)
        {
            throw new ValidationException(error ?? "Invalid compute expression in $apply.");
        }

        return expressions;
    }

    public static ValidationException UnknownField(string field)
        => new($"Unknown field '{field}' in $apply.");

    private static void ValidateAggregate(AggregateExpression aggregate, MetadataV2Object resource)
    {
        if (!_numericFunctions.Contains(aggregate.Function) && !_countingFunctions.Contains(aggregate.Function))
        {
            throw new ValidationException(
                $"Unsupported aggregate function '{aggregate.Function}' in $apply. Supported functions: sum, average, min, max, count, countdistinct.");
        }

        if (aggregate.Field == "*")
        {
            return;
        }

        if (!FieldExists(resource, aggregate.Field))
        {
            throw UnknownField(aggregate.Field);
        }

        if (_numericFunctions.Contains(aggregate.Function) && !IsNumericField(resource, aggregate.Field))
        {
            throw new ValidationException(
                $"$apply cannot use '{aggregate.Function}' on '{aggregate.Field}': it is not a numeric field. sum, average, min and max need a numeric field.");
        }
    }

    private static bool FieldExists(MetadataV2Object resource, string field)
        => IsNumericPseudoField(field)
            || resource.FindVisibleSchemaField(field) is not null;

    private static bool IsNumericField(MetadataV2Object resource, string field)
        => IsNumericPseudoField(field)
            || resource.FindVisibleSchemaField(field) is { } schemaField && FeatureFigureRules.IsNumeric(schemaField.Type);

    private static bool IsNumericPseudoField(string field)
        => field.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase)
            || field.Equals(LayerIdPseudoField, StringComparison.OrdinalIgnoreCase);
}
