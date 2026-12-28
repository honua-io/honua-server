// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    private static void AppendTemporalFilter(StringBuilder sql, FeatureQuery query, ref int paramIndex, List<object> parameters)
    {
        if (!query.TemporalFilter.HasValue)
        {
            return;
        }

        var filter = query.TemporalFilter.Value;
        if (!filter.Start.HasValue && !filter.End.HasValue)
        {
            return;
        }

        var startFieldName = filter.PropertyName;
        if (!IsValidFieldName(startFieldName))
        {
            throw new ArgumentException($"Invalid temporal field name: {startFieldName}", nameof(query));
        }

        var startAttributeValue = BuildAttributeValueExpression(startFieldName, ref paramIndex, parameters);
        var startValueExpression = WrapTemporalValueExpression(startAttributeValue, filter.PropertyType);

        // Interval-intersection mode mirrors GeoServices query?time= semantics:
        // the row's interval is [start, COALESCE(end, start)] and matches when
        // it overlaps the requested [filter.Start, filter.End] window. Render
        // and tile paths set EndPropertyName when the layer's configured end
        // field resolves so WMS/WMTS/MVT and GeoServices share filter results.
        string? endValueExpression = null;
        if (!string.IsNullOrWhiteSpace(filter.EndPropertyName)
            && !filter.EndPropertyName.Equals(startFieldName, StringComparison.OrdinalIgnoreCase))
        {
            if (!IsValidFieldName(filter.EndPropertyName))
            {
                throw new ArgumentException($"Invalid temporal field name: {filter.EndPropertyName}", nameof(query));
            }

            var endAttributeValue = BuildAttributeValueExpression(filter.EndPropertyName, ref paramIndex, parameters);
            var endRaw = WrapTemporalValueExpression(endAttributeValue, filter.PropertyType);
            endValueExpression = $"COALESCE({endRaw}, {startValueExpression})";
        }

        string? predicate = null;
        string? rowReachesStart = null;

        if (filter.Start.HasValue && filter.End.HasValue)
        {
            var startIndex = paramIndex++;
            var endIndex = paramIndex++;
            parameters.Add(filter.Start.Value.UtcDateTime);
            parameters.Add(filter.End.Value.UtcDateTime);

            var startExpr = filter.PropertyType == TemporalPropertyType.Date ? $"${startIndex}::date" : $"${startIndex}";
            var endExpr = filter.PropertyType == TemporalPropertyType.Date ? $"${endIndex}::date" : $"${endIndex}";
            var rowEnd = endValueExpression ?? startValueExpression;
            rowReachesStart = $"{rowEnd} >= {startExpr}";
            predicate = $"{rowReachesStart} AND {startValueExpression} <= {endExpr}";
        }
        else if (filter.Start.HasValue)
        {
            var startIndex = paramIndex++;
            parameters.Add(filter.Start.Value.UtcDateTime);

            var startExpr = filter.PropertyType == TemporalPropertyType.Date ? $"${startIndex}::date" : $"${startIndex}";
            var rowEnd = endValueExpression ?? startValueExpression;
            rowReachesStart = $"{rowEnd} >= {startExpr}";
            predicate = rowReachesStart;
        }
        else if (filter.End.HasValue)
        {
            var endIndex = paramIndex++;
            parameters.Add(filter.End.Value.UtcDateTime);

            var endExpr = filter.PropertyType == TemporalPropertyType.Date ? $"${endIndex}::date" : $"${endIndex}";
            predicate = $"{startValueExpression} <= {endExpr}";
        }

        if (predicate is null)
        {
            return;
        }

        sql.Append(CultureInfo.InvariantCulture, $" AND {WithUndatedRows(filter, predicate, new(startValueExpression, rowReachesStart))}");
    }

    internal readonly record struct RowTimePredicates(string Start, string? ReachesStart);

    // A row without a start time is undated, or open at the start when it still has an end time.
    internal static string WithUndatedRows(TemporalFilter filter, string predicate, RowTimePredicates row)
    {
        if (!filter.IncludeUndated)
        {
            return predicate;
        }

        var withoutStart = $"{row.Start} IS NULL";
        return string.IsNullOrWhiteSpace(filter.EndPropertyName) || row.ReachesStart is null
            ? $"(({predicate}) OR {withoutStart})"
            : $"(({predicate}) OR ({withoutStart} AND COALESCE({row.ReachesStart}, TRUE)))";
    }

    private static string WrapTemporalValueExpression(string attributeValue, TemporalPropertyType propertyType)
        => propertyType switch
        {
            TemporalPropertyType.Date => BuildEpochAwareOrderByCast(attributeValue, "date"),
            _ => BuildEpochAwareOrderByCast(attributeValue, "timestamptz")
        };
}
