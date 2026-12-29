// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

// Checks the fields and functions an $apply aggregate or groupby names against the caller-visible
// schema, so a bad request is refused with the cause named instead of aggregating to a wrong value.
internal static class ODataApplyFieldRules
{
    private const string GeometryPseudoField = "geometry";
    internal const string LayerIdPseudoField = "layerid";

    private static readonly FrozenSet<string> _numericFunctions =
        new[] { "sum", "avg", "average", "min", "max" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> _countingFunctions =
        new[] { "count", "countdistinct" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static void Validate(ParsedAggregation aggregation, MetadataV2Object resource)
    {
        if (aggregation.Type is not (AggregationType.Aggregate or AggregationType.GroupBy))
        {
            return;
        }

        if (aggregation.Type == AggregationType.GroupBy && aggregation.GroupByFields.HasValue)
        {
            var unknownField = aggregation.GroupByFields.Value.FirstOrDefault(field => !FieldExists(resource, field));
            if (unknownField != null)
            {
                throw UnknownField(unknownField);
            }
        }

        foreach (var aggregate in aggregation.Aggregates ?? [])
        {
            ValidateAggregate(aggregate, resource);
        }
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
            || field.Equals(GeometryPseudoField, StringComparison.OrdinalIgnoreCase)
            || resource.FindVisibleSchemaField(field) is not null;

    private static bool IsNumericField(MetadataV2Object resource, string field)
        => IsNumericPseudoField(field)
            || resource.FindVisibleSchemaField(field) is { } schemaField && FeatureFigureRules.IsNumeric(schemaField.Type);

    private static bool IsNumericPseudoField(string field)
        => field.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase)
            || field.Equals(LayerIdPseudoField, StringComparison.OrdinalIgnoreCase);
}
