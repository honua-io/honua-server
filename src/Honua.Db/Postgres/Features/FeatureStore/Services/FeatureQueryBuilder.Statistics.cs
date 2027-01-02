// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    public CoreParameterizedQuery BuildStatisticsQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        GuardVersionedReadSupported(query, "statistics");
        if (!query.OutStatistics.HasValue || query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            throw new ArgumentException("OutStatistics must be specified for a statistics query.", nameof(query));
        }

        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var groupByFields = query.GroupByFields;

            sql.Append("SELECT ");
            BuildStatisticsSelectClause(sql, query);
            sql.Append(CultureInfo.InvariantCulture, $" FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");

            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);

            if (groupByFields.HasValue && !groupByFields.Value.IsDefaultOrEmpty)
            {
                AppendGroupByClause(sql, groupByFields.Value, query.GroupByFieldTypes);
            }

            if (query.Having.HasValue && !query.Having.Value.IsDefaultOrEmpty)
            {
                AppendHavingClause(sql, query.Having.Value, ref paramIndex, parameters);
            }

            AppendStatisticsOrderByClause(sql, query);

            if (query.Limit.HasValue)
            {
                sql.Append(CultureInfo.InvariantCulture, $" LIMIT ${paramIndex++}");
                parameters.Add(query.Limit.Value);
            }

            if (query.Offset.HasValue)
            {
                sql.Append(CultureInfo.InvariantCulture, $" OFFSET ${paramIndex++}");
                parameters.Add(query.Offset.Value);
            }

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static void BuildStatisticsSelectClause(
        StringBuilder sql,
        FeatureQuery query)
    {
        var statistics = query.OutStatistics!.Value;
        var groupByFields = query.GroupByFields;
        var first = true;

        // Add group-by fields first so they appear in the result
        if (groupByFields.HasValue && !groupByFields.Value.IsDefaultOrEmpty)
        {
            foreach (var field in groupByFields.Value)
            {
                if (!IsValidFieldName(field))
                {
                    throw new ArgumentException($"Invalid group-by field name: {field}");
                }

                if (!first)
                {
                    sql.Append(", ");
                }

                var fieldExpr = GetGroupByFieldExpression(field, query.GroupByFieldTypes);
                sql.Append(CultureInfo.InvariantCulture, $"{fieldExpr} AS {SanitizeAlias(field)}");
                first = false;
            }
        }

        // Add aggregate expressions
        foreach (var stat in statistics)
        {
            if (!IsValidFieldName(stat.OnStatisticField))
            {
                throw new ArgumentException($"Invalid statistic field name: {stat.OnStatisticField}");
            }

            if (!IsValidOutputAlias(stat.OutStatisticFieldName))
            {
                throw new ArgumentException($"Invalid output statistic field name: {stat.OutStatisticFieldName}");
            }

            if (!first)
            {
                sql.Append(", ");
            }

            var fieldExpr = GetFieldExpression(stat.OnStatisticField);
            var aggregateExpr = BuildAggregateExpression(stat.StatisticType, fieldExpr, stat.FieldType);
            sql.Append(CultureInfo.InvariantCulture, $"{aggregateExpr} AS {SanitizeAlias(stat.OutStatisticFieldName)}");
            first = false;
        }
    }

    private static string BuildAggregateExpression(
        StatisticType statisticType,
        string fieldExpr,
        MetadataV2FieldType? fieldType = null)
    {
        var finiteValue = IsFractionalFieldType(fieldType) ? BuildFiniteNumericExpression(fieldExpr) : null;
        var numericExpr = finiteValue ?? $"({fieldExpr})::numeric";
        var orderedExpr = IsNumericFieldType(fieldType)
            ? numericExpr
            : IsTemporalFieldType(fieldType)
                ? BuildEpochAwareTemporalExpression(fieldExpr, fieldType!.Value)
                : fieldExpr;
        var aggregate = statisticType switch
        {
            StatisticType.Count => $"COUNT({finiteValue ?? fieldExpr})",
            StatisticType.Sum => $"SUM({numericExpr})",
            StatisticType.Min => $"MIN({orderedExpr})",
            StatisticType.Max => $"MAX({orderedExpr})",
            StatisticType.Avg => $"AVG({numericExpr})",
            StatisticType.Stddev => $"STDDEV_SAMP({numericExpr})",
            StatisticType.Var => $"VAR_SAMP({numericExpr})",
            _ => throw new ArgumentOutOfRangeException(nameof(statisticType), statisticType, "Unsupported statistic type")
        };
        return AsStatisticsResult(aggregate, statisticType, fieldType);
    }

    // Fractional values are aggregated as numeric, which holds every value a double or a numeric
    // column can and has its own NaN and infinities: those are left out the way NULL is, and the
    // sum carries no binary rounding.
    internal static string BuildFiniteNumericExpression(string valueExpression)
    {
        var value = $"({valueExpression})::numeric";
        return $"CASE WHEN {value} IN ('NaN', 'Infinity', '-Infinity') THEN NULL ELSE {value} END";
    }

    // Statistics responses carry doubles; a fractional aggregate is converted once, after aggregation.
    internal static string AsStatisticsResult(string aggregate, StatisticType statisticType, MetadataV2FieldType? fieldType)
        => IsFractionalFieldType(fieldType) && statisticType != StatisticType.Count
            ? $"({aggregate})::double precision"
            : aggregate;

    internal static bool IsFractionalFieldType(MetadataV2FieldType? fieldType)
        => fieldType is MetadataV2FieldType.Float or MetadataV2FieldType.Double or MetadataV2FieldType.Decimal;

    private static bool IsNumericFieldType(MetadataV2FieldType? fieldType)
    {
        return fieldType is MetadataV2FieldType.Integer
            or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Float
            or MetadataV2FieldType.Double
            or MetadataV2FieldType.Decimal;
    }

    private static bool IsTemporalFieldType(MetadataV2FieldType? fieldType)
        => fieldType is MetadataV2FieldType.DateTime
            or MetadataV2FieldType.TimestampOffset
            or MetadataV2FieldType.Date
            or MetadataV2FieldType.Time;

    internal static string BuildEpochAwareTemporalExpression(
        string fieldExpression,
        MetadataV2FieldType fieldType)
    {
        var nullSafe = $"NULLIF(({fieldExpression})::text, '')";
        var timestamp = $"CASE WHEN {nullSafe} ~ '^-?[0-9]+$' " +
                        $"THEN to_timestamp({nullSafe}::double precision / 1000.0) " +
                        $"ELSE {nullSafe}::timestamptz END";
        return fieldType switch
        {
            MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => timestamp,
            MetadataV2FieldType.Date => $"({timestamp})::date",
            MetadataV2FieldType.Time => $"{nullSafe}::time",
            _ => fieldExpression
        };
    }

    private static string GetFieldExpression(string fieldName)
    {
        return string.Equals(fieldName, DatabaseSchema.ObjectIdColumn, StringComparison.OrdinalIgnoreCase)
            ? DatabaseSchema.ObjectIdColumn
            : DatabaseSchema.BuildJsonPath(fieldName);
    }

    private static string GetGroupByFieldExpression(
        string fieldName,
        ImmutableDictionary<string, MetadataV2FieldType>? groupByFieldTypes)
    {
        var fieldExpr = GetFieldExpression(fieldName);
        if (string.Equals(fieldName, DatabaseSchema.ObjectIdColumn, StringComparison.OrdinalIgnoreCase)
            || groupByFieldTypes is null
            || !groupByFieldTypes.TryGetValue(fieldName, out var fieldType))
        {
            return fieldExpr;
        }

        return BuildTypedGroupKeyExpression(fieldExpr, fieldType);
    }

    // A JSONB accessor yields text: group and return numeric keys by their declared type so
    // 2 sorts before 10, 1 and 1.0 share a group, and the value matches the advertised field type.
    // A stored value that is not a number groups with NULL.
    // Decimal keys stay text: the statistics reader would turn a numeric key into a double and merge distinct values.
    internal static string BuildTypedGroupKeyExpression(string textExpression, MetadataV2FieldType? fieldType) =>
        fieldType switch
        {
            MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => $"({BuildLenientNumericExpression(textExpression)})::bigint",
            MetadataV2FieldType.Double or MetadataV2FieldType.Float => $"({BuildLenientNumericExpression(textExpression)})::double precision",
            _ => textExpression,
        };

    // Stored JSONB values of a numeric field can be "1.0", "" or text that is not a number at
    // all. Read the numeric ones as numbers and the rest as NULL rather than failing the query.
    internal static string BuildLenientNumericExpression(string valueExpression)
    {
        var text = $"btrim(({valueExpression})::text)";
        return $"(CASE WHEN {text} ~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]+)?$' THEN {text}::numeric END)";
    }

    private static void AppendGroupByClause(
        StringBuilder sql,
        ImmutableArray<string> groupByFields,
        ImmutableDictionary<string, MetadataV2FieldType>? groupByFieldTypes)
    {
        sql.Append(" GROUP BY ");
        for (var i = 0; i < groupByFields.Length; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            sql.Append(GetGroupByFieldExpression(groupByFields[i], groupByFieldTypes));
        }
    }

    private static void AppendStatisticsOrderByClause(
        StringBuilder sql,
        FeatureQuery query)
    {
        var groupByFields = query.GroupByFields;
        if (!query.OrderBy.HasValue || query.OrderBy.Value.IsDefaultOrEmpty)
        {
            if (RelationalFeatureStoreHelpers.RequiresPrimaryKeyPageOrder(query)
                && groupByFields is { IsDefaultOrEmpty: false } defaultGroups)
            {
                AppendDefaultStatisticsOrderByClause(sql, defaultGroups, query.GroupByFieldTypes);
            }

            return;
        }

        var orderedExpressions = new HashSet<string>(StringComparer.Ordinal);
        var first = true;
        foreach (var clause in query.OrderBy.Value)
        {
            var expression = ResolveStatisticsOrderByExpression(clause.Field, query);
            orderedExpressions.Add(expression);
            sql.Append(first ? " ORDER BY " : ", ");
            sql.Append(CultureInfo.InvariantCulture, $"{expression} {(clause.Ascending ? "ASC" : "DESC")}");
            first = false;
        }

        if (RelationalFeatureStoreHelpers.IsPaged(query)
            && groupByFields is { IsDefaultOrEmpty: false } groups)
        {
            var missingGroups = groups
                .Select(field => GetGroupByFieldExpression(field, query.GroupByFieldTypes))
                .Where(orderedExpressions.Add);
            foreach (var expression in missingGroups)
            {
                sql.Append(CultureInfo.InvariantCulture, $", {expression} ASC");
            }
        }
    }

    private static void AppendDefaultStatisticsOrderByClause(
        StringBuilder sql,
        ImmutableArray<string> groupByFields,
        ImmutableDictionary<string, MetadataV2FieldType>? groupByFieldTypes)
    {
        for (var i = 0; i < groupByFields.Length; i++)
        {
            sql.Append(i == 0 ? " ORDER BY " : ", ");
            sql.Append(CultureInfo.InvariantCulture, $"{GetGroupByFieldExpression(groupByFields[i], groupByFieldTypes)} ASC");
        }
    }

    private static string ResolveStatisticsOrderByExpression(
        string field,
        FeatureQuery query)
    {
        var statistics = query.OutStatistics!.Value;
        var groupByFields = query.GroupByFields;
        foreach (var stat in statistics)
        {
            if (stat.OutStatisticFieldName.Equals(field, StringComparison.OrdinalIgnoreCase))
            {
                // Repeat the aggregate expression rather than referencing the SELECT alias:
                // an alias that collides with a real table column would make an alias
                // reference ambiguous, and the expression is rebuilt from the validated
                // declaration either way.
                if (!IsValidFieldName(stat.OnStatisticField))
                {
                    throw new ArgumentException($"Invalid statistic field name: {stat.OnStatisticField}");
                }

                return BuildAggregateExpression(
                    stat.StatisticType,
                    GetFieldExpression(stat.OnStatisticField),
                    stat.FieldType);
            }
        }

        if (groupByFields.HasValue && !groupByFields.Value.IsDefaultOrEmpty)
        {
            foreach (var groupByField in groupByFields.Value)
            {
                if (groupByField.Equals(field, StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsValidFieldName(groupByField))
                    {
                        throw new ArgumentException($"Invalid group-by field name: {groupByField}");
                    }

                    return GetGroupByFieldExpression(groupByField, query.GroupByFieldTypes);
                }
            }
        }

        throw new ArgumentException(
            $"Invalid statistics order-by field name: {field}. Aggregate ordering must name a declared statistic alias or group-by field.");
    }

    private static void AppendHavingClause(
        StringBuilder sql,
        ImmutableArray<HavingCondition> conditions,
        ref int paramIndex,
        List<object> parameters)
    {
        sql.Append(" HAVING ");
        for (var i = 0; i < conditions.Length; i++)
        {
            var condition = conditions[i];

            if (!IsValidFieldName(condition.OnStatisticField))
            {
                throw new ArgumentException($"Invalid having field name: {condition.OnStatisticField}");
            }

            if (i > 0)
            {
                sql.Append(" AND ");
            }

            var fieldExpr = GetFieldExpression(condition.OnStatisticField);
            var aggregateExpr = BuildAggregateExpression(condition.StatisticType, fieldExpr, condition.FieldType);
            var op = condition.Operator.ToSql();

            // The comparison literal is bound as a positional parameter rather than
            // concatenated, keeping HAVING on the same parameterized path as WHERE.
            var valueParam = $"${paramIndex++}";
            parameters.Add(condition.BoundValue());

            sql.Append(CultureInfo.InvariantCulture, $"{aggregateExpr} {op} {valueParam}");
        }
    }

    private static string SanitizeAlias(string alias)
    {
        return SqlIdentifier.QuoteIdentifier(alias);
    }
}
