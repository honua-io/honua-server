// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// PostgreSQL passes every row it counts through a projection and an aggregate. A row skipped by OFFSET
// meets neither when the scan reads exactly the column its index stores, so "rows skipped plus rows
// counted after them" costs about a quarter less than COUNT(*) over the same index. The last total only
// chooses how many rows to skip. Every row is still visited under the statement's snapshot, and when
// no row follows the skipped ones the statement counts the whole table instead.
internal sealed partial class PostgresStorageMappedFeatureReader
{
    // Below this the saving is smaller than the cost of planning the longer statement.
    internal const int MinSkippingTableRows = 10_000;

    // OFFSET rules out the parallel scan that PostgreSQL's default costs begin to prefer near this size.
    internal const int MaxSkippingTableRows = 150_000;

    // One row in this many is counted after the skipped ones, so the total can shrink that much
    // before a statement has to scan twice.
    private const int CountedTailShare = 100;

    // Short, because a table's visibility map and index sizes change with every vacuum.
    private static readonly TimeSpan CountingColumnsLifetime = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan LastTotalLifetime = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentDictionary<string, CountingColumns> KnownCountingColumns = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, LastTotal> LastTotals = new(StringComparer.Ordinal);

    // The columns of the smallest index, which is the one PostgreSQL reads to count a vacuumed table.
    // Reading a column costs more than it saves through a larger index, or from the table itself
    // when too few pages are known to be visible.
    private const string CountingColumnsSql = """
        SELECT a.attname::pg_catalog.text
        FROM (
            SELECT i.indrelid, i.indnatts, i.indkey[0] AS attnum, x.relpages, pg_catalog.min(x.relpages) OVER () AS smallest
            FROM pg_catalog.pg_index i
            JOIN pg_catalog.pg_class x ON x.oid = i.indexrelid
            JOIN pg_catalog.pg_am m ON m.oid = x.relam
            JOIN pg_catalog.pg_class t ON t.oid = i.indrelid
            WHERE i.indrelid = pg_catalog.to_regclass($1)
              AND m.amname = 'btree' AND i.indisvalid AND i.indisready AND i.indpred IS NULL
              AND t.relkind = 'r' AND NOT t.relhassubclass AND t.relallvisible >= 0.9 * t.relpages
        ) AS usable
        JOIN pg_catalog.pg_attribute a ON a.attrelid = usable.indrelid AND a.attnum = usable.attnum
        WHERE usable.indnatts = 1 AND usable.relpages = usable.smallest
        ORDER BY a.attnum
        """;

    private readonly record struct CountingColumns
    {
        public required string[] Quoted { get; init; }

        public required long CheckedAt { get; init; }
    }

    private readonly record struct LastTotal(long Rows, long SeenAt);

    private readonly record struct SkippedRows(string Column, long Rows);

    private string TotalKey => string.Create(CultureInfo.InvariantCulture, $"{_connection?.Id}|{_qualifiedTableName}");

    private void RememberLastTotal(FeatureQuery query, long rows)
    {
        if (query.Distinct || !IsWholeTable(query))
        {
            return;
        }

        LastTotals[TotalKey] = new LastTotal(rows, Environment.TickCount64);
        DropExpired(LastTotals, static last => last.SeenAt, LastTotalLifetime);
    }

    private long? RowsToSkip() =>
        LastTotals.TryGetValue(TotalKey, out var last) && last.Rows is >= MinSkippingTableRows and <= MaxSkippingTableRows
            ? last.Rows - (last.Rows / CountedTailShare)
            : null;

    private async Task<SkippedRows?> FindSkippedRowsAsync(
        NpgsqlConnectionLease connection, FeatureQuery query, CancellationToken cancellationToken)
    {
        if (connection.Transaction is not null || query.Distinct || !IsWholeTable(query) || RowsToSkip() is not { } rows)
        {
            return null;
        }

        // Only a column the page reads as well. A count must not need a privilege or a column its page does not.
        var pageColumns = BuildPageColumns(new SqlBuilder(), query).Names;
        var indexed = await ReadCountingColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
        return Array.Find(indexed, pageColumns.Contains) is { } column ? new SkippedRows(column, rows) : null;
    }

    private async Task<string[]> ReadCountingColumnsAsync(NpgsqlConnectionLease connection, CancellationToken cancellationToken)
    {
        var now = Environment.TickCount64;
        if (KnownCountingColumns.TryGetValue(TotalKey, out var known) && now - known.CheckedAt < CountingColumnsLifetime.TotalMilliseconds)
        {
            return known.Quoted;
        }

        await using var command = new NpgsqlCommand(CountingColumnsSql, connection.Connection);
        command.Parameters.AddWithValue(_qualifiedTableName);
        var columns = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                columns.Add(SqlIdentifier.QuoteIdentifier(reader.GetString(0)));
            }
        }

        KnownCountingColumns[TotalKey] = new CountingColumns { Quoted = [.. columns], CheckedAt = now };
        DropExpired(KnownCountingColumns, static probe => probe.CheckedAt, CountingColumnsLifetime);
        return [.. columns];
    }

    // num_nonnulls is never null itself, so a null in the column still counts as a row.
    private void AppendTableScanTotal(SqlBuilder sql)
    {
        if (sql.SkippedRows is not { } skipped)
        {
            sql.Append(CultureInfo.InvariantCulture, $"SELECT COUNT(*)::bigint FROM {_qualifiedTableName}");
            return;
        }

        var rows = sql.AddParameter(skipped.Rows);
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT CASE WHEN tail.remaining > 0 THEN {rows}::pg_catalog.int8 + tail.remaining
                ELSE (SELECT COUNT(*)::bigint FROM {_qualifiedTableName}) END
            FROM (SELECT COUNT(pg_catalog.num_nonnulls(rest.{skipped.Column})) AS remaining
                  FROM (SELECT {skipped.Column} FROM {_qualifiedTableName} OFFSET {rows}::pg_catalog.int8) AS rest) AS tail
            """);
    }
}
