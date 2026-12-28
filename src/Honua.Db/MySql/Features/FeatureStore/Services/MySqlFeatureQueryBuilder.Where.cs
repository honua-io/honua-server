// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.Db.MySql.Queries.Filters;

namespace Honua.Db.MySql.Features.FeatureStore.Services;

internal sealed partial class MySqlFeatureQueryBuilder
{
    private static void AppendWhereClause(
        StringBuilder sb,
        MySqlLayerMapping mapping,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (query.TextSearch is { } search)
        {
            var searchIndex = paramIndex;
            var predicate = FeatureTextSearchSql.Build(search, field => MySqlIdentifier.Quote(ResolveTextSearchField(mapping, field)), text =>
            {
                var marker = "@p" + (searchIndex++).ToString(CultureInfo.InvariantCulture);
                parameters.Add(text);
                return marker;
            }, (column, value) => $"LOCATE({value}, {column})");
            paramIndex = searchIndex;
            sb.Append(" AND ").Append(predicate);
        }

        if (query.EnforcedSqlFilter is { } enforcedFilter)
        {
            EnsureMySqlDialect(enforcedFilter, nameof(FeatureQuery.EnforcedSqlFilter));
            // Enforced row-visibility predicate — applied first, cannot be overridden by callers.
            var rebased = SqlParameterTokenRebaser.Rebase(enforcedFilter.Sql, paramIndex, NamedParameterDialect);
            paramIndex = rebased.NextParamIndex;
            sb.Append(CultureInfo.InvariantCulture, $" AND ({rebased.Sql})");
            foreach (var p in enforcedFilter.Parameters)
            {
                parameters.Add(p ?? DBNull.Value);
            }
        }

        if (query.SqlFilterSupplementsWhere)
        {
            throw new NotSupportedException(
                "MySQL provider cannot execute supplemental SqlFilter predicates alongside canonical Where text.");
        }

        if (query.SqlFilter is { } sqlFilter)
        {
            EnsureMySqlDialect(sqlFilter, nameof(FeatureQuery.SqlFilter));
            // Pre-translated SQL — re-number the embedded `@pN` placeholders so they
            // do not collide with the local sequence and append the filter parameters.
            var rebased = SqlParameterTokenRebaser.Rebase(sqlFilter.Sql, paramIndex, NamedParameterDialect);
            paramIndex = rebased.NextParamIndex;
            sb.Append(CultureInfo.InvariantCulture, $" AND ({rebased.Sql})");

            foreach (var p in sqlFilter.Parameters)
            {
                parameters.Add(p ?? DBNull.Value);
            }
        }
        else if (!string.IsNullOrWhiteSpace(query.Where))
        {
            var parameterized = ParseAndParameterizeWhereClause(mapping, query.Where.Trim(), ref paramIndex, parameters);
            sb.Append(CultureInfo.InvariantCulture, $" AND ({parameterized})");
        }

        paramIndex = AppendObjectIdsFilter(
            new ObjectIdFilterState { Sql = sb, Mapping = mapping, ParamIndex = paramIndex, Parameters = parameters },
            query);

        if (query.AfterFeatureId is { } afterFeatureId)
        {
            sb.Append(CultureInfo.InvariantCulture, $" AND {mapping.QuotedPrimaryKeyColumn} > @p{paramIndex++}");
            parameters.Add(afterFeatureId);
        }
    }

    private sealed class ObjectIdFilterState
    {
        public required StringBuilder Sql { get; init; }
        public required MySqlLayerMapping Mapping { get; init; }
        public required int ParamIndex { get; init; }
        public required List<object> Parameters { get; init; }
    }

    private static int AppendObjectIdsFilter(ObjectIdFilterState state, FeatureQuery query)
    {
        if (query.ObjectIds is not { IsDefaultOrEmpty: false } objectIds)
        {
            return state.ParamIndex;
        }

        const int maxObjectIdParameters = 30_000;
        if (objectIds.Length > maxObjectIdParameters || state.Parameters.Count + objectIds.Length > maxObjectIdParameters)
        {
            throw new NotSupportedException(
                $"The object id list of {objectIds.Length.ToString(CultureInfo.InvariantCulture)} values exceeds MySQL's parameter limit of {maxObjectIdParameters.ToString(CultureInfo.InvariantCulture)}.");
        }

        var paramIndex = state.ParamIndex;
        var placeholders = new string[objectIds.Length];
        for (var i = 0; i < objectIds.Length; i++)
        {
            placeholders[i] = $"@p{paramIndex++}";
            state.Parameters.Add(objectIds[i]);
        }

        state.Sql.Append(CultureInfo.InvariantCulture,
            $" AND {state.Mapping.QuotedPrimaryKeyColumn} IN ({string.Join(", ", placeholders)})");
        return paramIndex;
    }

    private static void EnsureMySqlDialect(SqlFragment fragment, string parameterName)
    {
        if (fragment.Dialect is { Length: > 0 } dialect
            && !string.Equals(dialect, MySqlSqlDialect.Instance.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw MySqlUnsupportedFeature.Create(
                $"{parameterName} was translated for SQL dialect '{dialect}', which cannot be executed by the MySQL/MariaDB provider (expected '{MySqlSqlDialect.Instance.Name}').");
        }
    }

    private static void AppendOrderByClause(StringBuilder sb, MySqlLayerMapping mapping, FeatureQuery query)
    {
        if (query.OrderBy is { IsDefaultOrEmpty: false } orderBy)
        {
            var clauses = new List<string>(orderBy.Length);
            foreach (var clause in orderBy)
            {
                MySqlIdentifier.ValidateAttributeName(clause.Field);
                EnsureFieldIsConfigured(mapping, clause.Field);
                var direction = clause.Ascending ? "ASC" : "DESC";
                clauses.Add($"{MySqlIdentifier.Quote(clause.Field)} {direction}");
            }

            // Paged caller sorts append the primary key as a deterministic tie-breaker so rows
            // sharing a sort value cannot repeat or skip between pages. Distinct selects do not
            // call this method.
            if ((query.Limit.HasValue || query.Offset is > 0)
                && !orderBy.Any(clause => string.Equals(clause.Field, mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase)))
            {
                clauses.Add($"{mapping.QuotedPrimaryKeyColumn} ASC");
            }

            sb.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", clauses)}");
            return;
        }

        // No caller-supplied OrderBy. SQL row order is unspecified without ORDER BY, so any
        // LIMIT/OFFSET pagination is non-deterministic — pages can repeat or skip rows. The
        // streaming path (StreamFeatureBatchesAsync) and the paged read paths (QueryPageAsync,
        // BuildObjectIdsQuery) all flow through this builder, so injecting an ascending sort
        // on the configured primary key column once here covers every caller. No ORDER BY is
        // emitted for unpaginated queries — that path is fully materialised and stable order
        // there is the caller's responsibility.
        if (query.Limit.HasValue || query.Offset is > 0)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $" ORDER BY {mapping.QuotedPrimaryKeyColumn} ASC");
        }
    }

    // A store that pages a caller's sort itself breaks ties on the primary key, so rows that
    // share a sort value cannot move between its page queries.
    public FeatureQuery WithPrimaryKeyTiebreaker(int layerId, FeatureQuery query)
    {
        if (query.OrderBy is not { IsDefaultOrEmpty: false } orderBy)
        {
            return query;
        }

        var primaryKey = _layerRegistry.GetRequiredMapping(layerId).PrimaryKeyColumn;
        return orderBy.Any(clause => clause.Field.Equals(primaryKey, StringComparison.OrdinalIgnoreCase))
            ? query
            : query with { OrderBy = orderBy.Add(OrderByClause.Asc(primaryKey)) };
    }

    private static void AppendDistinctOrderBy(StringBuilder sb, FeatureQuery query, IReadOnlyList<string> projectedAttributes)
    {
        var clauses = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (query.OrderBy is { IsDefaultOrEmpty: false } orderBy)
        {
            foreach (var clause in orderBy)
            {
                var match = projectedAttributes.FirstOrDefault(column =>
                    string.Equals(column, clause.Field, StringComparison.OrdinalIgnoreCase));
                if (match is null || !seen.Add(match))
                {
                    continue;
                }

                MySqlIdentifier.ValidateAttributeName(match);
                var direction = clause.Ascending ? "ASC" : "DESC";
                clauses.Add($"{MySqlIdentifier.Quote(match)} {direction}");
            }
        }

        foreach (var column in projectedAttributes)
        {
            if (!seen.Add(column))
            {
                continue;
            }

            MySqlIdentifier.ValidateAttributeName(column);
            clauses.Add($"{MySqlIdentifier.Quote(column)} ASC");
        }

        sb.Append(" ORDER BY ");
        sb.Append(clauses.Count == 0
            ? "1"
            : string.Join(", ", clauses));
    }

    private static void AppendPagination(
        StringBuilder sb,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (query.Limit.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $" LIMIT @p{paramIndex++}");
            parameters.Add(Math.Max(0, query.Limit.Value));

            if (query.Offset is > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $" OFFSET @p{paramIndex++}");
                parameters.Add(query.Offset.Value);
            }

            return;
        }

        if (query.Offset is > 0)
        {
            // MySQL pagination syntax requires LIMIT before OFFSET; standalone OFFSET is a
            // syntax error. OData $skip can map to Offset without $top → Limit, so this path
            // must still emit a valid statement. Per the MySQL reference ("To retrieve all
            // rows from a certain offset up to the end of the result set, you can use some
            // large number for the second parameter"), we emit the BIGINT UNSIGNED max
            // (18446744073709551615) inline so callers that omit Limit get the documented
            // "skip N, take all remaining" behaviour.
            // https://dev.mysql.com/doc/refman/8.4/en/select.html
            sb.Append(CultureInfo.InvariantCulture,
                $" LIMIT 18446744073709551615 OFFSET @p{paramIndex++}");
            parameters.Add(query.Offset.Value);
        }
    }

    private static readonly SqlParameterDialect NamedParameterDialect = new('`', SqlParameterSyntax.Named, "@p");

    private static string ParseAndParameterizeWhereClause(
        MySqlLayerMapping mapping,
        string whereClause,
        ref int paramIndex,
        List<object> parameters)
    {
        // Minimal safe parser for legacy WHERE strings — restricts to single-field comparisons
        // and IS [NOT] NULL chained by AND. CQL2/OGC filters should reach here as SqlFilter
        // (via ISqlFilterTranslator), not Where.
        var translated = new List<string>();
        foreach (var expression in LegacyWhereClauseParser.Parse(WhereClauseSplitter.SplitOnAnd(whereClause), LegacyWhereGrammar.Basic))
        {
            if (expression.Kind == LegacyWhereExpressionKind.True)
            {
                translated.Add("TRUE");
                continue;
            }

            var nullMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.NullCheck)
            {
                var field = nullMatch.Groups["field"].Value;
                MySqlIdentifier.ValidateFieldName(field);
                EnsureFieldIsConfigured(mapping, field);
                var notToken = nullMatch.Groups["not"].Value;
                var notClause = string.IsNullOrWhiteSpace(notToken) ? string.Empty : "NOT ";
                translated.Add($"{MySqlIdentifier.Quote(field)} IS {notClause}NULL");
                continue;
            }

            var compMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.Comparison)
            {
                var field = compMatch.Groups["field"].Value;
                MySqlIdentifier.ValidateFieldName(field);
                EnsureFieldIsConfigured(mapping, field);
                var op = LegacyWhereClauseParser.NormalizeOperator(compMatch.Groups["op"].Value, LegacyWhereGrammar.Basic);
                var value = LegacyWhereClauseParser.ParseValueToken(compMatch.Groups["value"].Value);
                translated.Add($"{MySqlIdentifier.Quote(field)} {op} @p{paramIndex++}");
                parameters.Add(value);
                continue;
            }

            throw new ArgumentException("WHERE clause format not supported.");
        }

        return string.Join(" AND ", translated);
    }

    // Reject field references that are not declared in the layer mapping. Without
    // this guard, a typo like `missing_field = 1` would reach MySQL as `\`missing_field\`
    // = 1`, surface as a DbException, and be wrapped to InvalidOperationException by the
    // data-access layer — which protocol adapters (FeatureServer / OGC API Features)
    // map to HTTP 500 instead of HTTP 400. Throw ArgumentException here so the request
    // fails as a client error.
    private static void EnsureFieldIsConfigured(MySqlLayerMapping mapping, string field)
    {
        if (mapping.PrimaryKeyColumn.Equals(field, StringComparison.OrdinalIgnoreCase) ||
            mapping.GeometryColumn.Equals(field, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (mapping.AttributeColumns.Any(column => column.Equals(field, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        throw new ArgumentException(
            $"WHERE field '{field}' is not declared on layer {mapping.LayerId}.");
    }

    private static string ResolveTextSearchField(MySqlLayerMapping mapping, string field)
    {
        MySqlIdentifier.ValidateFieldName(field);
        var declared = mapping.AttributeColumns.FirstOrDefault(
            column => column.Equals(field, StringComparison.OrdinalIgnoreCase));
        return declared ?? throw new ArgumentException(
            $"Text search field '{field}' is not declared on layer {mapping.LayerId}.");
    }

}
