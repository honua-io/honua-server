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
            var renumbered = ConvertNamedParameters(enforcedFilter.Sql, ref paramIndex);
            sb.Append(CultureInfo.InvariantCulture, $" AND ({renumbered})");
            foreach (var p in enforcedFilter.Parameters)
            {
                parameters.Add(p ?? DBNull.Value);
            }
        }

        if (query.SqlFilter is { } sqlFilter)
        {
            EnsureMySqlDialect(sqlFilter, nameof(FeatureQuery.SqlFilter));
            // Pre-translated SQL — re-number the embedded `@pN` placeholders so they
            // do not collide with the local sequence and append the filter parameters.
            var renumbered = ConvertNamedParameters(sqlFilter.Sql, ref paramIndex);
            sb.Append(CultureInfo.InvariantCulture, $" AND ({renumbered})");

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

        if (query.ObjectIds is { IsDefaultOrEmpty: false } objectIds)
        {
            var placeholders = new string[objectIds.Length];
            for (var i = 0; i < objectIds.Length; i++)
            {
                placeholders[i] = $"@p{paramIndex++}";
                parameters.Add(objectIds[i]);
            }

            sb.Append(CultureInfo.InvariantCulture,
                $" AND {mapping.QuotedPrimaryKeyColumn} IN ({string.Join(", ", placeholders)})");
        }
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

            // Caller ORDER BY is kept as supplied. Appending the primary key would change
            // tie-breaking the caller did not request. Distinct selects do not call this
            // method; unpaged and paged caller sorts share this path.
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

    private static string ConvertNamedParameters(string sql, ref int paramIndex)
    {
        var sortedIndices = CollectNamedParameterIndices(sql);
        if (sortedIndices.Count == 0)
        {
            return sql;
        }

        var current = paramIndex;
        var indexMap = new Dictionary<int, int>(sortedIndices.Count);
        var rank = 0;
        foreach (var paramN in sortedIndices)
        {
            indexMap[paramN] = current + rank++;
        }

        paramIndex = current + sortedIndices.Count;
        return RewriteNamedParametersOutsideQuotes(sql, indexMap);
    }

    private readonly record struct NamedParameterToken(int Number, int EndIndex);

    private static SortedSet<int> CollectNamedParameterIndices(string sql)
    {
        var indices = new SortedSet<int>();
        for (var i = 0; i < sql.Length; i++)
        {
            var skippedEnd = SkipQuotedToken(sql, i);
            if (skippedEnd >= 0)
            {
                i = skippedEnd;
                continue;
            }

            if (ParseNamedParameter(sql, i) is { } token)
            {
                indices.Add(token.Number);
                i = token.EndIndex - 1;
            }
        }

        return indices;
    }

    private static string RewriteNamedParametersOutsideQuotes(string sql, Dictionary<int, int> indexMap)
    {
        var sb = new StringBuilder(sql.Length + 16);
        for (var i = 0; i < sql.Length; i++)
        {
            var skippedEnd = SkipQuotedToken(sql, i);
            if (skippedEnd >= 0)
            {
                sb.Append(sql, i, skippedEnd - i + 1);
                i = skippedEnd;
                continue;
            }

            if (ParseNamedParameter(sql, i) is { } token && indexMap.TryGetValue(token.Number, out var mapped))
            {
                sb.Append("@p").Append(mapped.ToString(CultureInfo.InvariantCulture));
                i = token.EndIndex - 1;
                continue;
            }

            sb.Append(sql[i]);
        }

        return sb.ToString();
    }

    private static int SkipQuotedToken(string sql, int start)
    {
        var quote = sql[start];
        if (quote is not ('`' or '\''))
        {
            return -1;
        }

        var index = start + 1;
        for (; index < sql.Length; index++)
        {
            if (sql[index] != quote)
            {
                continue;
            }

            if (index + 1 < sql.Length && sql[index + 1] == quote)
            {
                index++;
                continue;
            }

            return index;
        }

        return sql.Length - 1;
    }

    private static NamedParameterToken? ParseNamedParameter(string sql, int start)
    {
        if (sql[start] != '@' || start + 2 >= sql.Length || sql[start + 1] != 'p' || !char.IsAsciiDigit(sql[start + 2]))
        {
            return null;
        }

        var cursor = start + 2;
        while (cursor < sql.Length && char.IsAsciiDigit(sql[cursor]))
        {
            cursor++;
        }

        if (cursor < sql.Length && (char.IsLetterOrDigit(sql[cursor]) || sql[cursor] == '_'))
        {
            return null;
        }

        return int.TryParse(sql.AsSpan(start + 2, cursor - start - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var paramNumber)
            ? new NamedParameterToken(paramNumber, cursor)
            : null;
    }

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
