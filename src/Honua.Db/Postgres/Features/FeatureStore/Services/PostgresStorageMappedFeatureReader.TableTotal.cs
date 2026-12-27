// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// An exact total of a whole table scans it on every request. The rows a statement sees are fixed by
// its transaction snapshot, and every transaction that completes changes the snapshot, so the total
// cannot change while the snapshot does not. The database session that counted keeps
// "<backend> <snapshot> <total>" in a session setting, and a later statement on that session returns
// the total without scanning while both still match. A session ends with its backend, so the
// setting cannot outlive a restart, crash recovery or failover.
internal sealed partial class PostgresStorageMappedFeatureReader
{
    private const string TotalBasisColumn = "__honua_total_basis";

    // A smaller table is counted about as fast as its remembered total is found. A table whose
    // rows are stored elsewhere, such as the local shell of a distributed table, also stays below it.
    internal const int MinRememberedTableBytes = 256 * 1024;

    private const string TableTotalSetting = "honua.table_total_";

    // The snapshot decides the rows of a plain heap table only: not with children or row security, nor
    // in storage with its own visibility rules. Any later change to these needs a transaction, which
    // changes the snapshot, so judging them when the total is stored is as good as when it was counted.
    // A session whose transaction has written sees rows its snapshot does not describe.
    private static readonly string RememberTableTotalSql = $"""
        SELECT pg_catalog.set_config(pg_catalog.concat('{TableTotalSetting}', $1::pg_catalog.text), $2, false)
        WHERE pg_catalog.pg_current_xact_id_if_assigned() IS NULL
          AND EXISTS (
                SELECT FROM pg_catalog.pg_class r JOIN pg_catalog.pg_am storage ON storage.oid = r.relam
                WHERE r.oid = $1::pg_catalog.oid
                  AND r.relkind = 'r' AND NOT r.relhassubclass AND NOT r.relrowsecurity
                  AND storage.amname = 'heap'
                  AND pg_catalog.pg_relation_size(r.oid::pg_catalog.regclass) >= {MinRememberedTableBytes})
        """;

    private static readonly TimeSpan CountedSnapshotLifetime = TimeSpan.FromMinutes(5);

    // The snapshot of the latest scan of each table. A session remembers a total only when the scan
    // before saw the same snapshot, so a database that commits between requests never pays for the
    // command that stores it.
    private static readonly ConcurrentDictionary<string, CountedSnapshot> CountedSnapshots = new(StringComparer.Ordinal);

    private readonly record struct CountedTable(string? Basis, long Total);

    private readonly record struct CountedSnapshot
    {
        public required string Snapshot { get; init; }

        public required long SeenAt { get; init; }
    }

    // A caller's transaction sees its own uncommitted rows, and only a session the pool hands back
    // with its settings intact can find what it remembered.
    private bool CanReuseTableTotal(NpgsqlConnectionLease connection) =>
        ReuseTableTotals && connection.Transaction is null && System.Transactions.Transaction.Current is null &&
        PooledSessionState.SurvivesLease(connection.Connection);

    // The source and filter builders themselves decide, so nothing they add can be counted as the whole table.
    private bool IsWholeTable(FeatureQuery query)
    {
        if (_mapping.IsSqlQuery || query.SpatialFilter is not null || !HasOnlySpatialPredicate(query))
        {
            return false;
        }

        var probe = new SqlBuilder();
        return BuildFeatureSource(query, probe) == _qualifiedTableName && BuildFilterConditions(probe, query) is [] or ["TRUE"];
    }

    private string TableNameLiteral => $"'{_qualifiedTableName.Replace("'", "''", StringComparison.Ordinal)}'";

    private string TableOid => $"{TableNameLiteral}::pg_catalog.regclass::pg_catalog.oid";

    // A rename that commits while the statement is analysed can leave this identifier and the scan
    // naming different tables. When the statement runs, the name then resolves to another identifier.
    private string TableKeepsItsName => $"pg_catalog.to_regclass({TableNameLiteral})::pg_catalog.oid = {TableOid}";

    // Null unless this session counted the table under the snapshot of the running statement.
    // Only functions that leave the scan free to run in parallel belong here.
    private string RememberedTableTotalSql => $"""
        (SELECT CASE
            WHEN pg_catalog.split_part(remembered.total, ' ', 1) = pg_catalog.pg_backend_pid()::pg_catalog.text
             AND pg_catalog.split_part(remembered.total, ' ', 2) = pg_catalog.pg_current_snapshot()::pg_catalog.text
             AND {TableKeepsItsName}
            THEN pg_catalog.split_part(remembered.total, ' ', 3)::pg_catalog.int8 END
         FROM (SELECT pg_catalog.current_setting(pg_catalog.concat('{TableTotalSetting}', {TableOid}), true) AS total) AS remembered)
        """;

    // PostgreSQL scans only when the session has no total for this snapshot.
    private void AppendTableTotal(SqlBuilder sql)
    {
        if (!sql.ReusesTableTotal)
        {
            AppendTableScanTotal(sql);
            return;
        }

        sql.Append(CultureInfo.InvariantCulture,
            $"SELECT COALESCE({RememberedTableTotalSql}, (");
        AppendTableScanTotal(sql);
        sql.Append(CultureInfo.InvariantCulture, "))");
        sql.ReadsTableTotal = true;
    }

    // Names the table, backend and snapshot of a fresh scan. Empty when the total was remembered. Null when
    // a scanned total cannot be, as on a standby, whose snapshot text omits running transactions.
    private void AppendTotalBasis(SqlBuilder sql)
    {
        sql.Append(CultureInfo.InvariantCulture, $"""
            , (SELECT CASE
                WHEN {RememberedTableTotalSql} IS NOT NULL THEN ''
                WHEN NOT pg_catalog.pg_is_in_recovery() AND {TableKeepsItsName}
                THEN pg_catalog.concat({TableOid}, ' ', pg_catalog.pg_backend_pid(), ' ', pg_catalog.pg_current_snapshot()) END) AS {TotalBasisColumn}
            """);
        sql.ProjectsTotalBasis = true;
    }

    internal static long? ScannedRows(string? basis, long total) => basis is "" ? null : total;

    // The total is already known, so failing to remember it must not fail the read. A caller that
    // goes on to use a broken session still has to learn why it broke.
    private async Task RememberTableTotalAsync(
        NpgsqlConnectionLease connection, CountedTable counted, CancellationToken cancellationToken)
    {
        if (counted.Basis is not { } basis || basis.Split(' ', 2) is not [var table, var session] ||
            !uint.TryParse(table, NumberStyles.None, CultureInfo.InvariantCulture, out _) || !SawSameSnapshotBefore(session))
        {
            return;
        }

        try
        {
            await using var command = new NpgsqlCommand(RememberTableTotalSql, connection.Connection);
            command.Parameters.AddWithValue(table);
            command.Parameters.AddWithValue(string.Create(CultureInfo.InvariantCulture, $"{session} {counted.Total}"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException error) when (
            !cancellationToken.IsCancellationRequested && connection.Connection.FullState == ConnectionState.Open)
        {
            LogTableTotalNotRemembered(_logger, error, _qualifiedTableName);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The total of {Table} was not remembered on its database session.")]
    private static partial void LogTableTotalNotRemembered(ILogger logger, Exception error, string table);

    private bool SawSameSnapshotBefore(string session)
    {
        var snapshot = session[(session.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        var table = TableKey;
        var seen = CountedSnapshots.TryGetValue(table, out var counted) && counted.Snapshot == snapshot;
        CountedSnapshots[table] = new CountedSnapshot { Snapshot = snapshot, SeenAt = Environment.TickCount64 };
        DropExpired(CountedSnapshots, static known => known.SeenAt, CountedSnapshotLifetime);
        return seen;
    }

    private SqlBuilder BuildPageWithTotalSelect(FeatureQuery query, FeatureReadOpenOptions options)
    {
        var selection = (FeatureSelectProjection.PageWithTotal, ProbeLimit: false);
        var sql = CreateFeatureSelectBuilder(selection, comparison: null);
        sql.ReusesTableTotal = options.BorrowedConnection is { } lease && CanReuseTableTotal(lease);
        sql.SkippedRows = options.SkippedRows;
        return AppendFeatureSelect(sql, query, selection);
    }

    private async Task RememberPageTotalAsync(
        FeatureReadSession session, NpgsqlConnectionLease connection, CancellationToken cancellationToken)
    {
        if (session.TotalBasis is not { Length: > 0 } basis)
        {
            return;
        }

        await session.DisposeQueryAsync().ConfigureAwait(false);
        await RememberTableTotalAsync(
            connection, new CountedTable(basis, session.MatchedTotal.GetValueOrDefault()), cancellationToken).ConfigureAwait(false);
    }

    private async Task<CountedTable> ReadTableTotalAsync(
        NpgsqlConnectionLease connection, CachedPlanReadRequest request, CancellationToken cancellationToken)
    {
        CountedTable counted;
        await using (var owned = await ExecuteReaderWithPlanHealAsync(request, cancellationToken).ConfigureAwait(false))
        {
            var reader = owned.Reader;
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The table total returned no row.");
            }

            counted = new CountedTable(reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt64(0));
        }

        await RememberTableTotalAsync(connection, counted, cancellationToken).ConfigureAwait(false);
        return counted;
    }
}
