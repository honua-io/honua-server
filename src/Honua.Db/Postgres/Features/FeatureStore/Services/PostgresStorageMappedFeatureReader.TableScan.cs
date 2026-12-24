// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// PostgreSQL passes every row it counts through a projection and an aggregate. A row skipped by OFFSET
// meets neither when the scan reads exactly the column its index stores, so "rows skipped plus rows
// counted after them" costs about a quarter less than COUNT(*) over the same index. The last total only
// chooses how many rows to skip. Every row is still visited under the statement's snapshot, and when
// no row follows the skipped ones the statement counts the whole table instead.
internal sealed partial class PostgresStorageMappedFeatureReader
{
    // Near this size the rest of the request outweighs what a cheaper scan can save.
    internal const int MinSkippingTableRows = 10_000;

    // One row in this many is counted after the skipped ones, so the total can shrink that much
    // before a statement has to scan twice.
    private const int CountedTailShare = 100;

    // An older total is likelier to exceed the rows left, which would make the statement scan twice.
    internal static readonly TimeSpan LastTotalLifetime = TimeSpan.FromMinutes(5);

    // Short, because the plan of a count changes with every vacuum.
    private static readonly TimeSpan CountingColumnLifetime = TimeSpan.FromMinutes(1);

    // The probe only plans a statement and reads catalogs, which takes milliseconds. One that waits
    // longer is behind a lock, and the count itself may have to wait for that lock as well.
    private const int ProbeTimeoutSeconds = 1;

    // Each plan node nests two levels, and a view can join many tables.
    private static readonly JsonDocumentOptions PlanFormat = new() { MaxDepth = 10_000 };

    private static readonly ConcurrentDictionary<string, CountingColumn> CountingColumns = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, byte> CountingColumnProbes = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, LastTotal> LastTotals = new(StringComparer.Ordinal);

    // A geometry index can answer COUNT(*) from the index alone but cannot return the geometry.
    private const string SingleColumnOfIndexSql = """
        SELECT a.attname::pg_catalog.text
        FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_class x ON x.oid = i.indexrelid
        JOIN pg_catalog.pg_am m ON m.oid = x.relam
        JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
        WHERE i.indrelid = pg_catalog.to_regclass($1) AND x.relname = $2 AND m.amname = 'btree' AND i.indnatts = 1
        """;

    private readonly record struct CountingColumn(string? Quoted, long CheckedAt);

    private readonly record struct LastTotal(long Rows, long SeenAt);

    private readonly record struct SkippedRows(string Column, long Rows);

    private string TableKey => string.Create(CultureInfo.InvariantCulture, $"{_connection?.Id}|{_qualifiedTableName}");

    // A total the session remembered needed no scan, so the next statement is not prepared for one either.
    private void RememberLastTotal(FeatureQuery query, long? scannedRows)
    {
        if (query.Distinct || !IsWholeTable(query))
        {
            return;
        }

        if (scannedRows is not { } rows)
        {
            LastTotals.TryRemove(TableKey, out _);
            return;
        }

        LastTotals[TableKey] = new LastTotal(rows, Environment.TickCount64);
        DropExpired(LastTotals, static last => last.SeenAt, LastTotalLifetime);
    }

    internal static long? RowsToSkip(long lastTotal, TimeSpan age) =>
        lastTotal >= MinSkippingTableRows && age < LastTotalLifetime ? lastTotal - (lastTotal / CountedTailShare) : null;

    private async Task<SkippedRows?> FindSkippedRowsAsync(
        NpgsqlConnectionLease connection, FeatureQuery query, CancellationToken cancellationToken)
    {
        // A failed probe would abort a caller's transaction.
        if (connection.Transaction is not null || System.Transactions.Transaction.Current is not null ||
            query.Distinct || !IsWholeTable(query) || !LastTotals.TryGetValue(TableKey, out var last) ||
            RowsToSkip(last.Rows, TimeSpan.FromMilliseconds(Environment.TickCount64 - last.SeenAt)) is not { } rows)
        {
            return null;
        }

        // Only a column the page reads as well. A count must not need a privilege or a column its page does not.
        return await FindCountingColumnAsync(connection, cancellationToken).ConfigureAwait(false) is { } column &&
            BuildPageColumns(new SqlBuilder(), query).Names.Contains(column)
                ? new SkippedRows(column, rows)
                : null;
    }

    // One request at a time refreshes what is known. The others use it as it is.
    private async Task<string?> FindCountingColumnAsync(NpgsqlConnectionLease connection, CancellationToken cancellationToken)
    {
        var table = TableKey;
        var isKnown = CountingColumns.TryGetValue(table, out var known);
        if ((isKnown && Environment.TickCount64 - known.CheckedAt < CountingColumnLifetime.TotalMilliseconds) ||
            !CountingColumnProbes.TryAdd(table, 0))
        {
            return known.Quoted;
        }

        try
        {
            var column = await TryReadCountingColumnAsync(connection.Connection, cancellationToken).ConfigureAwait(false);
            CountingColumns[table] = new CountingColumn(column, Environment.TickCount64);
            DropExpired(CountingColumns, static probe => probe.CheckedAt, CountingColumnLifetime);
            return column;
        }
        finally
        {
            CountingColumnProbes.TryRemove(table, out _);
        }
    }

    // The plain count needs no probe, so failing to read one must not fail the read. A caller that
    // goes on to use a broken session still has to learn why it broke.
    private async Task<string?> TryReadCountingColumnAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadCountingColumnAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException error) when (
            !cancellationToken.IsCancellationRequested && connection.FullState == ConnectionState.Open)
        {
            LogCountingColumnNotRead(_logger, error, _qualifiedTableName);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The plan of a count of {Table} was not read. The table is counted with COUNT(*).")]
    private static partial void LogCountingColumnNotRead(ILogger logger, Exception error, string table);

    // The planner itself says how it would count the table. Skipping saves work only in a serial scan of
    // an index alone: another process or the table's own pages would cost more than the aggregate.
    private async Task<string?> ReadCountingColumnAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var explain = new NpgsqlCommand(
            $"EXPLAIN (FORMAT JSON) SELECT COUNT(*)::bigint FROM {_qualifiedTableName}", connection)
        {
            CommandTimeout = ProbeTimeoutSeconds
        };
        if (await explain.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string plan ||
            SeriallyCountedIndex(plan) is not { } index)
        {
            return null;
        }

        await using var command = new NpgsqlCommand(SingleColumnOfIndexSql, connection) { CommandTimeout = ProbeTimeoutSeconds };
        command.Parameters.AddWithValue(_qualifiedTableName);
        command.Parameters.AddWithValue(index);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string column
            ? SqlIdentifier.QuoteIdentifier(column)
            : null;
    }

    // Null for anything but the expected plan, so an unknown format costs only the cheaper scan.
    internal static string? SeriallyCountedIndex(string explainedCount)
    {
        try
        {
            using var document = JsonDocument.Parse(explainedCount, PlanFormat);
            var aggregate = Property(OnlyItem(document.RootElement), "Plan");
            var scan = OnlyItem(Property(aggregate, "Plans"));
            return Text(Property(scan, "Node Type")) == "Index Only Scan" ? Text(Property(scan, "Index Name")) : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static JsonElement? OnlyItem(JsonElement? items) =>
        items is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() == 1 ? array[0] : null;

    private static JsonElement? Property(JsonElement? node, string name) =>
        node is { ValueKind: JsonValueKind.Object } known && known.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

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
