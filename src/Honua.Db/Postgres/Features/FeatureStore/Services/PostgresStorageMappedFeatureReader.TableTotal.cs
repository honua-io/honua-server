// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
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

    private const string RememberTableTotalSql =
        "SELECT pg_catalog.set_config(pg_catalog.concat('honua.table_total_', pg_catalog.to_regclass($1)::pg_catalog.oid), $2, false)";

    private static readonly TimeSpan CountedSnapshotLifetime = TimeSpan.FromMinutes(5);

    // The snapshot of the latest scan of each table. A session remembers a total only when the scan
    // before saw the same snapshot, so a database that commits between requests never pays for the
    // command that stores it.
    private static readonly ConcurrentDictionary<string, CountedSnapshot> CountedSnapshots = new(StringComparer.Ordinal);

    private readonly record struct CountedSnapshot
    {
        public required string Snapshot { get; init; }

        public required long SeenAt { get; init; }
    }

    // A caller's transaction sees its own uncommitted rows, and only a session the pool hands back
    // with its settings intact can find what it remembered.
    private static bool CanReuseTableTotal(NpgsqlConnectionLease connection) =>
        connection.Transaction is null && System.Transactions.Transaction.Current is null &&
        PooledSessionState.SurvivesLease(connection.Connection);

    // The source and filter builders themselves decide, so nothing they add can be counted as the whole table.
    private bool CountsWholeTable(SqlBuilder sql, FeatureQuery query)
    {
        if (!sql.ReusesTableTotal)
        {
            return false;
        }

        var probe = new SqlBuilder { SmallintComparison = sql.SmallintComparison };
        return BuildFeatureSource(query, probe) == _qualifiedTableName && BuildFilterConditions(probe, query) is [] or ["TRUE"];
    }

    private string TableOid(SqlBuilder sql) =>
        $"pg_catalog.to_regclass({sql.TableParameter(_qualifiedTableName)})::pg_catalog.oid";

    // Null unless this session counted the table under the snapshot of the running statement.
    // A transaction that has written sees rows its snapshot does not describe.
    private string RememberedTableTotalSql(SqlBuilder sql) => $"""
        (SELECT CASE
            WHEN pg_catalog.split_part(remembered.total, ' ', 1) = pg_catalog.pg_backend_pid()::pg_catalog.text
             AND pg_catalog.split_part(remembered.total, ' ', 2) = pg_catalog.pg_current_snapshot()::pg_catalog.text
             AND pg_catalog.pg_current_xact_id_if_assigned() IS NULL
            THEN pg_catalog.split_part(remembered.total, ' ', 3)::pg_catalog.int8 END
         FROM (SELECT pg_catalog.current_setting(pg_catalog.concat('honua.table_total_', {TableOid(sql)}), true) AS total) AS remembered)
        """;

    // PostgreSQL scans only when the session has no total for this snapshot.
    private void AppendTableTotal(SqlBuilder sql)
    {
        sql.Append(CultureInfo.InvariantCulture,
            $"SELECT COALESCE({RememberedTableTotalSql(sql)}, (SELECT COUNT(*)::bigint FROM {_qualifiedTableName}))");
        sql.ReadsTableTotal = true;
    }

    // Names the backend and snapshot of a fresh scan. Null when the total was remembered, and when
    // the snapshot does not decide the rows: children or row security, storage with its own
    // visibility rules, a standby (whose snapshot text omits running transactions) or a writing transaction.
    private void AppendTotalBasis(SqlBuilder sql)
    {
        sql.Append(CultureInfo.InvariantCulture, $"""
            , (SELECT CASE
                WHEN EXISTS (
                        SELECT FROM pg_catalog.pg_class r JOIN pg_catalog.pg_am storage ON storage.oid = r.relam
                        WHERE r.oid = {TableOid(sql)}
                          AND r.relkind = 'r' AND NOT r.relhassubclass AND NOT r.relrowsecurity
                          AND storage.amname = 'heap'
                          AND pg_catalog.pg_relation_size(r.oid::pg_catalog.regclass) >= {MinRememberedTableBytes})
                 AND NOT pg_catalog.pg_is_in_recovery()
                 AND pg_catalog.pg_current_xact_id_if_assigned() IS NULL
                 AND {RememberedTableTotalSql(sql)} IS NULL
                THEN pg_catalog.concat(pg_catalog.pg_backend_pid(), ' ', pg_catalog.pg_current_snapshot()) END) AS {TotalBasisColumn}
            """);
        sql.ProjectsTotalBasis = true;
    }

    private async Task RememberTableTotalAsync(
        NpgsqlConnectionLease connection, (string? Basis, long Total) counted, CancellationToken cancellationToken)
    {
        if (counted.Basis is not { } basis || !SawSameSnapshotBefore(basis))
        {
            return;
        }

        await using var command = new NpgsqlCommand(RememberTableTotalSql, connection.Connection);
        command.Parameters.AddWithValue(_qualifiedTableName);
        command.Parameters.AddWithValue(string.Create(CultureInfo.InvariantCulture, $"{basis} {counted.Total}"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool SawSameSnapshotBefore(string basis)
    {
        var snapshot = basis[(basis.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        var table = string.Create(CultureInfo.InvariantCulture, $"{_connection?.Id}|{_qualifiedTableName}");
        var seen = CountedSnapshots.TryGetValue(table, out var counted) && counted.Snapshot == snapshot;
        CountedSnapshots[table] = new CountedSnapshot { Snapshot = snapshot, SeenAt = Environment.TickCount64 };
        DropExpired(CountedSnapshots, static known => known.SeenAt, CountedSnapshotLifetime);
        return seen;
    }

    private async Task<long> ReadTableTotalAsync(
        NpgsqlConnectionLease connection, CachedPlanReadRequest request, CancellationToken cancellationToken)
    {
        (string? Basis, long Total) counted;
        await using (var owned = await ExecuteReaderWithPlanHealAsync(request, cancellationToken).ConfigureAwait(false))
        {
            var reader = owned.Reader;
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The table total returned no row.");
            }

            counted = (reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt64(0));
        }

        await RememberTableTotalAsync(connection, counted, cancellationToken).ConfigureAwait(false);
        return counted.Total;
    }
}
