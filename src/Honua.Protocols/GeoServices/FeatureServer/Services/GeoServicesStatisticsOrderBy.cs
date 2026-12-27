// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Query;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// A statistics query orders by the declared statistic aliases and group-by fields, not the layer schema, and the clause uses the declared spelling so raw request text never reaches SQL.
internal static class GeoServicesStatisticsOrderBy
{
    internal static bool TryResolve(
        string? orderByFields,
        ImmutableArray<StatisticDefinition> statistics,
        ImmutableArray<string>? groupByFields,
        out ImmutableArray<OrderByClause> orderBy,
        out string? error)
    {
        orderBy = default;
        error = null;

        if (string.IsNullOrWhiteSpace(orderByFields))
        {
            return true;
        }

        if (RequestedSort.ExceedsMaxTerms(orderByFields))
        {
            error = RequestedSort.TooManyTermsMessage("orderByFields");
            return false;
        }

        var declaredNames = BuildDeclaredNameLookup(statistics, groupByFields);
        var clauses = new List<OrderByClause>();
        foreach (var term in orderByFields.Split(',', StringSplitOptions.RemoveEmptyEntries)
                     .Select(static raw => raw.Trim())
                     .Where(static trimmed => trimmed.Length > 0))
        {
            var parts = term.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is 0 or > 2)
            {
                error = $"Invalid orderByFields value: {term}";
                return false;
            }

            var ascending = true;
            if (parts.Length == 2)
            {
                if (parts[1].Equals("DESC", StringComparison.OrdinalIgnoreCase))
                {
                    ascending = false;
                }
                else if (!parts[1].Equals("ASC", StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Invalid orderByFields direction: {parts[1]}";
                    return false;
                }
            }

            if (!declaredNames.TryGetValue(parts[0], out var resolved))
            {
                error = $"Unknown orderByFields value: {parts[0]}. When outStatistics is present, "
                    + "orderByFields may only reference an outStatisticFieldName alias or a "
                    + "groupByFieldsForStatistics field.";
                return false;
            }

            clauses.Add(new OrderByClause(resolved, ascending));
        }

        orderBy = clauses.Count == 0 ? default : clauses.ToImmutableArray();
        return true;
    }

    // Statistic aliases are inserted before group-by fields, matching the aggregate select list where the alias shadows the source column.
    private static Dictionary<string, string> BuildDeclaredNameLookup(
        ImmutableArray<StatisticDefinition> statistics,
        ImmutableArray<string>? groupByFields)
    {
        var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!statistics.IsDefaultOrEmpty)
        {
            foreach (var statistic in statistics)
            {
                lookup.TryAdd(statistic.OutStatisticFieldName, statistic.OutStatisticFieldName);
            }
        }

        if (groupByFields is { } declaredGroupBy && !declaredGroupBy.IsDefaultOrEmpty)
        {
            foreach (var groupByField in declaredGroupBy)
            {
                lookup.TryAdd(groupByField, groupByField);
            }
        }

        return lookup;
    }
}
