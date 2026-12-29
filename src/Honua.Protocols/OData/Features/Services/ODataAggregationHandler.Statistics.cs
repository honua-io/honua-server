// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataAggregationHandler
{
    private static StatisticsPushdownRequest BuildStatisticsRequest(
        (int LayerId, FeatureQuery Query) target,
        (ParsedAggregation Terminal, MetadataV2Object Resource) spec)
        => new()
        {
            LayerId = target.LayerId,
            BaseQuery = target.Query,
            Terminal = spec.Terminal,
            Resource = spec.Resource
        };

    [RequiresPublishedLayerScope]
    private async Task<object[]?> TryExecuteStatisticsAsync(
        StatisticsPushdownRequest request,
        CancellationToken cancellationToken)
    {
        if (BuildStatisticsQuery(request, _maxInputRows) is not { } plan)
        {
            return null;
        }

        var rows = await _featureReader.QueryStatisticsAsync(request.LayerId, plan.Query, cancellationToken).ConfigureAwait(false);
        if (rows.IsDefault)
        {
            return null;
        }

        if (rows.Length > _maxInputRows)
        {
            throw InputLimitExceeded();
        }

        return MapStatisticsRows(rows, plan);
    }

    private static StatisticsQueryPlan? BuildStatisticsQuery(StatisticsPushdownRequest request, int maxResultGroups)
    {
        var terminal = request.Terminal;
        if (terminal.Type is not (AggregationType.Aggregate or AggregationType.GroupBy))
        {
            return null;
        }

        if (BuildGroupByFields(terminal, request.Resource) is not var (groupFields, groupMappings) ||
            BuildStatistics(terminal, request.Resource) is not var (statistics, aggregateMappings))
        {
            return null;
        }

        var query = request.BaseQuery with
        {
            Limit = terminal.Type == AggregationType.GroupBy ? checked(maxResultGroups + 1) : null,
            Offset = null,
            OutStatistics = statistics,
            GroupByFields = groupFields.IsEmpty ? null : groupFields
        };
        return new StatisticsQueryPlan
        {
            Query = query,
            IsGlobalAggregate = terminal.Type == AggregationType.Aggregate,
            GroupMappings = groupMappings,
            AggregateMappings = aggregateMappings
        };
    }

    private static (ImmutableArray<string> Fields, ImmutableArray<FieldMapping> Mappings)? BuildGroupByFields(
        ParsedAggregation terminal,
        MetadataV2Object resource)
    {
        var fields = ImmutableArray.CreateBuilder<string>();
        var mappings = ImmutableArray.CreateBuilder<FieldMapping>();
        foreach (var groupField in terminal.GroupByFields ?? [])
        {
            if (ResolveStatisticsField(groupField, resource) is not var (resolvedName, _))
            {
                return null;
            }

            fields.Add(resolvedName);
            mappings.Add(new FieldMapping(groupField, resolvedName));
        }

        return (fields.ToImmutable(), mappings.ToImmutable());
    }

    private static (ImmutableArray<StatisticDefinition> Definitions, ImmutableArray<AggregateMapping> Mappings)? BuildStatistics(
        ParsedAggregation terminal,
        MetadataV2Object resource)
    {
        var defs = ImmutableArray.CreateBuilder<StatisticDefinition>();
        var mappings = ImmutableArray.CreateBuilder<AggregateMapping>();
        foreach (var aggregate in terminal.Aggregates ?? [])
        {
            if (BuildStatisticDefinition((aggregate, defs.Count), resource) is not { } definition)
            {
                return null;
            }

            defs.Add(definition);
            mappings.Add(new AggregateMapping(aggregate.Alias, definition.OutStatisticFieldName, aggregate.Function));
        }

        if (defs.Count == 0)
        {
            if (terminal.Type == AggregationType.Aggregate)
            {
                return null;
            }

            defs.Add(DefaultCountStatistic());
        }

        return (defs.ToImmutable(), mappings.ToImmutable());
    }

    private static StatisticDefinition DefaultCountStatistic() => new()
    {
        StatisticType = StatisticType.Count,
        OnStatisticField = FieldNames.ObjectId,
        OutStatisticFieldName = "agg_0"
    };

    private static StatisticDefinition? BuildStatisticDefinition(
        (AggregateExpression Aggregate, int Index) item,
        MetadataV2Object resource)
    {
        var (aggregate, index) = item;
        if (ParseStatisticType(aggregate.Function) is not { } resolvedType)
        {
            return null;
        }

        string fieldName;
        MetadataV2FieldType? fieldType = null;
        if (aggregate.Field == "*")
        {
            fieldName = FieldNames.ObjectId;
        }
        else if (ResolveStatisticsField(aggregate.Field, resource) is var (resolvedName, resolvedFieldType))
        {
            fieldName = resolvedName;
            fieldType = resolvedFieldType;
        }
        else
        {
            return null;
        }

        return new StatisticDefinition
        {
            StatisticType = resolvedType,
            OnStatisticField = fieldName,
            OutStatisticFieldName = $"agg_{index.ToString(CultureInfo.InvariantCulture)}",
            FieldType = fieldType
        };
    }

    private static StatisticType? ParseStatisticType(string function)
        => function.ToLowerInvariant() switch
        {
            "sum" => StatisticType.Sum,
            "avg" or "average" => StatisticType.Avg,
            "min" => StatisticType.Min,
            "max" => StatisticType.Max,
            "count" => StatisticType.Count,
            _ => null
        };

    private static (string Name, MetadataV2FieldType? Type)? ResolveStatisticsField(
        string field,
        MetadataV2Object resource)
    {
        if (field.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
        {
            return (FieldNames.ObjectId, MetadataV2FieldType.BigInteger);
        }

        if (field.Equals(ODataApplyFieldRules.LayerIdPseudoField, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return resource.FindVisibleSchemaField(field) is { } schemaField
            ? (schemaField.Name, schemaField.Type)
            : null;
    }

    private static object[] MapStatisticsRows(
        ImmutableArray<IReadOnlyDictionary<string, object?>> rows,
        StatisticsQueryPlan plan)
    {
        if (rows.IsEmpty)
        {
            return plan.IsGlobalAggregate ? [BuildEmptyAggregateRow(plan)] : [];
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

    private static Dictionary<string, object?> BuildEmptyAggregateRow(StatisticsQueryPlan plan)
    {
        var emptyRow = new Dictionary<string, object?>(plan.AggregateMappings.Length);
        foreach (var mapping in plan.AggregateMappings)
        {
            emptyRow[mapping.OutputName] = string.Equals(mapping.Function, "count", StringComparison.OrdinalIgnoreCase)
                ? 0L
                : null;
        }

        return emptyRow;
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

    private readonly record struct StatisticsPushdownRequest
    {
        public required int LayerId { get; init; }

        public required FeatureQuery BaseQuery { get; init; }

        public required ParsedAggregation Terminal { get; init; }

        public required MetadataV2Object Resource { get; init; }
    }

    private readonly record struct FieldMapping(string OutputName, string ResultKey);

    private readonly record struct AggregateMapping(string OutputName, string ResultKey, string Function);

    private sealed class StatisticsQueryPlan
    {
        public required FeatureQuery Query { get; init; }

        public required bool IsGlobalAggregate { get; init; }

        public required ImmutableArray<FieldMapping> GroupMappings { get; init; }

        public required ImmutableArray<AggregateMapping> AggregateMappings { get; init; }
    }
}
