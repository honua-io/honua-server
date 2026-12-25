// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataAggregationHandler
{
    [RequiresPublishedLayerScope]
    private async Task<object[]?> TryExecuteStatisticsAsync(
        StatisticsPushdownRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryBuildStatisticsQuery(request.BaseQuery, request.Terminal, request.Resource, out var plan))
        {
            return null;
        }

        var rows = await _featureReader.QueryStatisticsAsync(request.LayerId, plan.Query, cancellationToken).ConfigureAwait(false);
        return rows.IsDefault ? null : MapStatisticsRows(rows, plan);
    }

    private static bool TryBuildStatisticsQuery(
        FeatureQuery baseQuery,
        ParsedAggregation terminal,
        MetadataV2Object resource,
        [NotNullWhen(true)] out StatisticsQueryPlan? plan)
    {
        plan = null;
        if (terminal.Type is not (AggregationType.Aggregate or AggregationType.GroupBy))
        {
            return false;
        }

        if (!TryBuildGroupByFields(terminal, resource, out var groupFields, out var groupMappings))
        {
            return false;
        }

        if (!TryBuildStatistics(terminal, resource, out var statistics, out var aggregateMappings))
        {
            return false;
        }

        var query = baseQuery with
        {
            Limit = null,
            Offset = null,
            OutStatistics = statistics,
            GroupByFields = groupFields.IsEmpty ? null : groupFields
        };
        plan = new StatisticsQueryPlan(
            query,
            terminal.Type == AggregationType.Aggregate,
            groupMappings,
            aggregateMappings);
        return true;
    }

    private static bool TryBuildGroupByFields(
        ParsedAggregation terminal,
        MetadataV2Object resource,
        out ImmutableArray<string> groupFields,
        out ImmutableArray<FieldMapping> groupMappings)
    {
        var fields = ImmutableArray.CreateBuilder<string>();
        var mappings = ImmutableArray.CreateBuilder<FieldMapping>();
        foreach (var groupField in terminal.GroupByFields ?? [])
        {
            if (!TryResolveStatisticsField(groupField, resource, out var resolvedName, out _))
            {
                groupFields = default;
                groupMappings = default;
                return false;
            }

            fields.Add(resolvedName);
            mappings.Add(new FieldMapping(groupField, resolvedName));
        }

        groupFields = fields.ToImmutable();
        groupMappings = mappings.ToImmutable();
        return true;
    }

    private static bool TryBuildStatistics(
        ParsedAggregation terminal,
        MetadataV2Object resource,
        out ImmutableArray<StatisticDefinition> statistics,
        out ImmutableArray<AggregateMapping> aggregateMappings)
    {
        var defs = ImmutableArray.CreateBuilder<StatisticDefinition>();
        var mappings = ImmutableArray.CreateBuilder<AggregateMapping>();
        foreach (var aggregate in terminal.Aggregates ?? [])
        {
            if (!TryBuildStatisticDefinition(aggregate, resource, defs.Count, out var definition))
            {
                statistics = default;
                aggregateMappings = default;
                return false;
            }

            defs.Add(definition);
            mappings.Add(new AggregateMapping(aggregate.Alias, definition.OutStatisticFieldName, aggregate.Function));
        }

        if (defs.Count == 0)
        {
            if (terminal.Type == AggregationType.Aggregate)
            {
                statistics = default;
                aggregateMappings = default;
                return false;
            }

            defs.Add(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = FieldNames.ObjectId,
                OutStatisticFieldName = "agg_0"
            });
        }

        statistics = defs.ToImmutable();
        aggregateMappings = mappings.ToImmutable();
        return true;
    }

    private static bool TryBuildStatisticDefinition(
        AggregateExpression aggregate,
        MetadataV2Object resource,
        int index,
        out StatisticDefinition definition)
    {
        definition = default;
        var statisticType = aggregate.Function.ToLowerInvariant() switch
        {
            "sum" => StatisticType.Sum,
            "avg" or "average" => StatisticType.Avg,
            "min" => StatisticType.Min,
            "max" => StatisticType.Max,
            "count" => StatisticType.Count,
            _ => (StatisticType?)null
        };
        if (statisticType is not { } resolvedType)
        {
            return false;
        }

        string fieldName;
        MetadataV2FieldType? fieldType = null;
        if (aggregate.Field == "*")
        {
            fieldName = FieldNames.ObjectId;
        }
        else if (!TryResolveStatisticsField(aggregate.Field, resource, out fieldName, out fieldType))
        {
            return false;
        }

        definition = new StatisticDefinition
        {
            StatisticType = resolvedType,
            OnStatisticField = fieldName,
            OutStatisticFieldName = $"agg_{index.ToString(CultureInfo.InvariantCulture)}",
            FieldType = fieldType
        };
        return true;
    }

    private static bool TryResolveStatisticsField(
        string field,
        MetadataV2Object resource,
        out string resolvedName,
        out MetadataV2FieldType? fieldType)
    {
        if (field.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
        {
            resolvedName = FieldNames.ObjectId;
            fieldType = MetadataV2FieldType.BigInteger;
            return true;
        }

        var schemaField = resource.FindVisibleSchemaField(field);
        if (schemaField is not null)
        {
            resolvedName = schemaField.Name;
            fieldType = schemaField.Type;
            return true;
        }

        resolvedName = string.Empty;
        fieldType = null;
        return false;
    }

    private static object[] MapStatisticsRows(
        ImmutableArray<IReadOnlyDictionary<string, object?>> rows,
        StatisticsQueryPlan plan)
    {
        if (rows.IsEmpty)
        {
            if (!plan.IsGlobalAggregate)
            {
                return [];
            }

            var emptyRow = new Dictionary<string, object?>(plan.AggregateMappings.Length);
            foreach (var mapping in plan.AggregateMappings)
            {
                emptyRow[mapping.OutputName] = string.Equals(mapping.Function, "count", StringComparison.OrdinalIgnoreCase)
                    ? 0L
                    : null;
            }

            return [emptyRow];
        }

        var results = new object[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            var source = rows[i];
            var row = new Dictionary<string, object?>(plan.GroupMappings.Length + plan.AggregateMappings.Length);
            foreach (var group in plan.GroupMappings)
            {
                row[group.OutputName] = GetStatisticValue(source, group.ResultKey);
            }

            foreach (var aggregate in plan.AggregateMappings)
            {
                row[aggregate.OutputName] = GetStatisticValue(source, aggregate.ResultKey);
            }

            results[i] = row;
        }

        return results;
    }

    private static object? GetStatisticValue(IReadOnlyDictionary<string, object?> row, string key)
    {
        if (row.TryGetValue(key, out var value))
        {
            return value;
        }

        foreach (var pair in row)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private readonly record struct StatisticsPushdownRequest(
        int LayerId,
        FeatureQuery BaseQuery,
        ParsedAggregation Terminal,
        MetadataV2Object Resource);

    private readonly record struct FieldMapping(string OutputName, string ResultKey);

    private readonly record struct AggregateMapping(string OutputName, string ResultKey, string Function);

    private sealed record StatisticsQueryPlan(
        FeatureQuery Query,
        bool IsGlobalAggregate,
        ImmutableArray<FieldMapping> GroupMappings,
        ImmutableArray<AggregateMapping> AggregateMappings);
}
