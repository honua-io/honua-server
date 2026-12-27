// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    // Only pay for the catalog check and a second index descent on deep, bounded pages.
    private const int MinKeySeekOffset = 10_000;
    private const int MaxKeySeekPageSize = 1_000;

    private async Task<QueryResult<Feature>> ReadCountThenPageAsync(
        NpgsqlConnectionLease connection,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var countOptions = new CountExecutionOptions(CountScope.AssociatedFeatureRead, cancellationToken);
        var totalCount = await ExecuteCountOnConnectionAsync(connection, query, countOptions).ConfigureAwait(false);
        return await ReadPageAfterCountAsync((connection, totalCount), query, countOptions).ConfigureAwait(false);
    }

    private async Task<QueryResult<Feature>> ReadPageAfterCountAsync(
        (NpgsqlConnectionLease Connection, long Total) counted,
        FeatureQuery query,
        CountExecutionOptions countOptions)
    {
        var (connection, totalCount) = counted;
        var offset = query.Offset.GetValueOrDefault();

        // Leave invalid limits and offsets to PostgreSQL when a page would otherwise be read.
        var validPage = offset >= 0 && query.Limit is not < 0;
        if (totalCount == 0 || (validPage && (totalCount <= offset || query.Limit == 0)))
        {
            return QueryResult<Feature>.Create(totalCount, ImmutableArray<Feature>.Empty, validPage && totalCount > offset);
        }

        var options = CountedPageOptions(query, connection);
        var page = await ReadBufferedPageAsync(query, options, countOptions.CancellationToken).ConfigureAwait(false);
        if (page.Items.IsEmpty && offset > 0)
        {
            // An empty later page cannot tell how many earlier rows survived a concurrent delete.
            var remaining = await ExecuteCountOnConnectionAsync(connection, query, countOptions).ConfigureAwait(false);
            return QueryResult<Feature>.Create(remaining, page.Items, hasMoreResults: false);
        }

        var end = (long)offset + page.Items.Length;
        if (PageProvesTotal(query.Limit, options.PagingMode, page))
        {
            return QueryResult<Feature>.Create(end, page.Items, hasMoreResults: false);
        }

        // Recount once after inserts, preserving at least the rows already observed.
        var observed = page.HasMoreResults ? end + 1 : end;
        if (observed > totalCount)
        {
            totalCount = Math.Max(observed, await ExecuteCountOnConnectionAsync(connection, query, countOptions).ConfigureAwait(false));
        }

        return QueryResult<Feature>.Create(totalCount, page.Items, end < totalCount);
    }

    private static bool PageProvesTotal(int? limit, FeatureReadPagingMode paging, PagedQueryResult<Feature> page)
        => limit is null || page.Items.Length < limit.Value ||
            (paging == FeatureReadPagingMode.ProbeNextPage && !page.HasMoreResults);

    // At READ COMMITTED inserts or deletes can make any full page the last one.
    // Keep caller-managed transactions and budgeted reads on their original statement shape.
    private static FeatureReadOpenOptions CountedPageOptions(FeatureQuery query, NpgsqlConnectionLease connection)
    {
        var probe = query.Offset is > 0 && query.Limit is > 0 and < int.MaxValue &&
            !query.Distinct && !query.IncludeReadStateToken && query.StatementBudget is null &&
            connection.Transaction is null && System.Transactions.Transaction.Current is null;
        var paging = probe ? FeatureReadPagingMode.ProbeNextPage : FeatureReadPagingMode.Exact;
        return new FeatureReadOpenOptions(paging, FeatureReadPlanMode.AllowSerial, connection);
    }

    private async Task<PagedQueryResult<Feature>> ReadBufferedPageAsync(
        FeatureQuery query,
        FeatureReadOpenOptions options,
        CancellationToken cancellationToken)
    {
        var limit = options.PagingMode == FeatureReadPagingMode.ProbeNextPage ? query.Limit : null;
        await using var session = await OpenFeatureReadSessionAsync(query, options, cancellationToken).ConfigureAwait(false);
        using var rows = await ReadFeatureRowsAsync(session, limit, cancellationToken).ConfigureAwait(false);
        ReportOmittedGeometries(session.OmittedGeometryCount, query);
        return PagedQueryResult<Feature>.Create(rows.ToImmutable(rows.Count), session.HasProbeRow);
    }

    private void AppendPagedFeatureSource(SqlBuilder sql, FeatureQuery query, bool probeLimit)
    {
        var (page, innerOrder, ordersByKey) = BuildPageProjection(sql, query);
        if (sql.ProjectsMatchedTotal && UsesMatchedKeys(query))
        {
            AppendFirstPageWithTotalSource(sql, query, page);
            return;
        }

        if (ReadsNearestRowsByIndex(query))
        {
            AppendNearestPage(sql, query, (page, innerOrder));
            AppendPageOrder(sql, page);
            return;
        }

        // All user, layer, branch and security filters must precede pagination.
        var source = BuildFeatureSource(query, sql);
        var conditions = BuildFilterConditions(sql, query);
        var projection = AppendPageSourceStart(sql, query, page);
        if (query.Offset is >= MinKeySeekOffset && query.Limit is > 0 and <= MaxKeySeekPageSize &&
            ordersByKey && innerOrder.Count == 1 && conditions is [] or ["TRUE"] &&
            query.VersionContext is not { IsDefault: false } && CanUsePrimaryKeyPaging())
        {
            var limit = query.Limit.Value + (probeLimit ? 1 : 0);
            AppendKeySeekPage(sql, (query.Offset.Value, limit), projection);
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture, $"SELECT {projection} FROM {source}");
            AppendConditions(sql, conditions, "WHERE");
            sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {string.Join(", ", innerOrder)}");
            AppendPagination(sql, query, probeLimit);
        }
        AppendPageOrder(sql, page);
    }

    private string AppendPageSourceStart(SqlBuilder sql, FeatureQuery query, PagedSourceColumns page)
    {
        sql.Append(CultureInfo.InvariantCulture, " FROM (");
        var projection = string.Join(", ", page.Columns);
        if (!sql.ProjectsMatchedTotal || query.Offset is not >= MinKeySeekOffset)
        {
            return projection;
        }

        // Reuse the same exact count for the page boundary and the response, even on a live-key fallback.
        sql.Append(CultureInfo.InvariantCulture, "WITH honua_exact_total(total_rows) AS MATERIALIZED (");
        AppendFilteredCount(sql, query);
        sql.Append(CultureInfo.InvariantCulture, ") ");
        return $"{projection}, (SELECT total_rows FROM honua_exact_total) AS {MatchedTotalColumn}";
    }

    private void GuardOffsetProbeProjection(SqlBuilder sql, FeatureQuery query)
    {
        if (query.Offset is not > 0 || query.Limit is not > 0 || query.Distinct || IsNearestNeighborQuery(query))
        {
            return;
        }

        if (NeedsPageGeometry(query) || !query.ExcludeAttributes)
        {
            // Keep validating the probe key. Conversions on unserved rows can fail independently of the page.
            sql.ServedRowCondition = $"pg_catalog.row_number() OVER served <= {sql.AddParameter(query.Limit.Value)}";
        }
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(_geometryColumn))]
    private bool NeedsPageGeometry(FeatureQuery query) =>
        _geometryColumn is not null &&
        (!query.ExcludeGeometry || query.IncludeReadStateToken || query.SpatialFilter is { ReturnDistance: true });

    private static void AppendPageOrder(SqlBuilder sql, PagedSourceColumns page)
    {
        var order = string.Join(", ", page.OuterOrder);
        sql.Append(CultureInfo.InvariantCulture, ") AS page_source");
        if (sql.ServedRowCondition is not null)
        {
            // Number only the bounded page, after filtering, ordering and skipping the offset.
            sql.Append(CultureInfo.InvariantCulture,
                $" WINDOW served AS (ORDER BY {order} ROWS UNBOUNDED PRECEDING)");
        }
        sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {order}");
    }

    private (List<string> Columns, HashSet<string> Names) BuildPageColumns(SqlBuilder sql, FeatureQuery query)
    {
        // Encode geometry and construct attribute JSON only for the page, not for
        // the potentially many rows consumed by OFFSET or a pre-pagination sort.
        // Project explicit raw columns: SELECT * would require privileges on
        // unrelated source columns and could pull large, unrequested values.
        var columns = new List<string> { _primaryKeyColumn };
        var names = new HashSet<string>(columns, StringComparer.Ordinal);
        void AddColumn(string column)
        {
            if (names.Add(column))
            {
                columns.Add(column);
            }
        }

        if (NeedsPageGeometry(query))
        {
            AddColumn(_geometryColumn);
        }

        if (!query.ExcludeAttributes)
        {
            var fields = GetStatementAttributeFields(sql, query);
            if (string.IsNullOrWhiteSpace(_mapping.AttributesColumn))
            {
                foreach (var field in fields)
                {
                    AddColumn(QuoteSourceColumn(field));
                }
            }
            else if (fields.Any(field => !field.Name.Equals(_primaryIdFieldName, StringComparison.OrdinalIgnoreCase)))
            {
                AddColumn(ValidateAndQuoteIdentifier(_mapping.AttributesColumn));
            }
        }

        return (columns, names);
    }

    private (PagedSourceColumns Page, List<string> InnerOrder, bool OrdersByKey) BuildPageProjection(
        SqlBuilder sql, FeatureQuery query)
    {
        var (columns, names) = BuildPageColumns(sql, query);
        // Evaluate each typed sort expression once, then refer to its value in
        // both orders. Qualified outer aliases prevent response column names
        // (notably "attributes") from shadowing physical source fields. No SQL
        // parsing is needed, including for KNN and datum transformation literals.
        var innerOrder = new List<string>();
        var outerOrder = new List<string>();
        var ordersByKey = true;
        var aliasIndex = 0;
        foreach (var (expression, suffix) in BuildOrderExpressions(sql, query))
        {
            ordersByKey &= expression == _primaryKeyColumn && suffix is "" or " ASC";
            string alias;
            do
            {
                alias = ValidateAndQuoteIdentifier("__honua_page_order_" + (aliasIndex++).ToString(CultureInfo.InvariantCulture));
            } while (!names.Add(alias));

            columns.Add($"{expression} AS {alias}");
            innerOrder.Add(alias + suffix);
            outerOrder.Add("page_source." + alias + suffix);
        }

        return (new PagedSourceColumns(columns, outerOrder), innerOrder, ordersByKey);
    }

    private bool CanUsePrimaryKeyPaging() =>
        _mapping.IsSourceBacked && !_mapping.IsSqlQuery && !string.IsNullOrWhiteSpace(_mapping.SchemaName) &&
        TryResolveFieldType(_primaryIdFieldName) is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger;

    // A parent index does not cover inherited rows. Both paging strategies depend on a
    // single, immediately unique key across every row visible to their source scans.
    private static string PrimaryKeyExistsSql(string tableParameter, string keyParameter) => $"""
        EXISTS (
            SELECT FROM pg_catalog.pg_index i
            JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
            JOIN pg_catalog.pg_class r ON r.oid = i.indrelid
            WHERE i.indrelid = pg_catalog.to_regclass({tableParameter})
              AND i.indisprimary AND i.indisunique AND i.indisvalid AND i.indisready AND i.indimmediate
              AND i.indpred IS NULL AND i.indexprs IS NULL
              AND i.indnkeyatts = 1 AND a.attname = {keyParameter} AND a.attnotnull
              AND a.atttypid IN ('pg_catalog.int2'::pg_catalog.regtype, 'pg_catalog.int4'::pg_catalog.regtype, 'pg_catalog.int8'::pg_catalog.regtype)
              AND r.relkind = 'r' AND NOT r.relhassubclass AND NOT r.relrowsecurity
        )
        """;

    private string PrimaryKeyExistsSql(SqlBuilder sql) =>
        PrimaryKeyExistsSql(sql.AddParameter(_qualifiedTableName), sql.AddParameter(_mapping.PrimaryKeyColumn.Trim()));

    private string BuildSeekAnchor(SqlBuilder sql, string skip)
    {
        var key = _primaryKeyColumn;
        var forward = $"(SELECT {key} FROM {_qualifiedTableName} ORDER BY {key} LIMIT 1 OFFSET {skip})";
        if (!sql.ProjectsMatchedTotal)
        {
            return $"WITH key_seek AS MATERIALIZED ( SELECT {forward} AS start_key";
        }

        // Count positions, not key values. The last row has reverse offset zero, even with gaps in the key.
        return $"""
            , key_seek AS MATERIALIZED (
                SELECT CASE
                    WHEN total_rows <= {skip} THEN NULL
                    WHEN total_rows - 1 - {skip} < {skip} THEN
                        (SELECT {key} FROM {_qualifiedTableName} ORDER BY {key} DESC LIMIT 1
                         OFFSET (SELECT total_rows - 1 - {skip} FROM honua_exact_total))
                    ELSE {forward}
                END AS start_key FROM honua_exact_total
            """;
    }

    private void AppendKeySeekPage(SqlBuilder sql, (int Offset, int Limit) window, string projection)
    {
        var skip = sql.AddParameter(window.Offset);
        var take = sql.AddParameter(window.Limit);
        var key = _primaryKeyColumn;

        // Skip over index entries alone, then fetch just this page by range. Check the live
        // primary key in the same statement: a stale uniqueness check can repeat rows when
        // the page starts inside a run of equal keys. No CTE row means ordinary OFFSET;
        // a row with a null start key means an eligible page past the end of the table.
        sql.Append(CultureInfo.InvariantCulture, $"""
                {BuildSeekAnchor(sql, skip)}
                    WHERE {PrimaryKeyExistsSql(sql)}
                )
                (SELECT {projection} FROM {_qualifiedTableName}
                 WHERE EXISTS (SELECT FROM key_seek) AND {key} OPERATOR(pg_catalog.>=) (SELECT start_key FROM key_seek)
                 ORDER BY {key} LIMIT {take})
                UNION ALL
                (SELECT {projection} FROM {_qualifiedTableName}
                 WHERE NOT EXISTS (SELECT FROM key_seek)
                 ORDER BY {key} LIMIT {take} OFFSET {skip})
            """);
    }
}
