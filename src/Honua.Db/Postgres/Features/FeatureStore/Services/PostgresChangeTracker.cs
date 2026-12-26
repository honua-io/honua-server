// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed class PostgresChangeTracker : IChangeTracker
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;

    public PostgresChangeTracker(
        IAdoNetDatabaseConnectionProvider connectionProvider)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
    }

    public async Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken = default)
    {
        // The sequence includes uncommitted and rolled-back allocations. The committed prefix
        // (migration 241) covers them once their writers finish; wait briefly for writers that
        // were in flight, so a caller sees changes committed before it asked.
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await FeatureChangePrefix.SettleAndReadHorizonAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> GetCompactedThroughGenerationAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadCompactedThroughAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> ReadCompactedThroughAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COALESCE((
                SELECT compacted_through
                FROM honua.feature_change_prefix
                WHERE singleton
            ), 0)::BIGINT
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        try
        {
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result is long compacted ? compacted : 0L;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.UndefinedTable)
        {
            return 0L;
        }
    }

    public async Task<long> GetCommittedGenerationAsync(CancellationToken cancellationToken = default)
    {
        // Covers committed writes visible to this snapshot even while an unrelated writer holds the
        // download prefix back, and keeps MAX(generation) monotonic after change-log compaction.
        const string sql = """
            SELECT GREATEST(
                CASE
                    WHEN to_regproc('honua.feature_change_read_horizon()') IS NOT NULL
                    THEN honua.feature_change_read_horizon()
                    ELSE 0
                END,
                COALESCE(MAX(generation), 0)
            )::BIGINT
            FROM honua.feature_changes
            """;
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long generation ? generation : 0L;
    }

    // Bounded by the committed prefix, published here without waiting: writers commit out of generation
    // order, so a visible change above it may still have an earlier, uncommitted one beneath it. Null when the
    // prefix cannot be published, so tiles stay unaddressed rather than failing. Compaction deletes change rows up to compacted_through, so that floor
    // keeps the value from falling back when a layer's newest row is compacted away.
    public async Task<long?> GetLayerGenerationAsync(int layerId, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT COALESCE(MAX(generation), 0)::BIGINT FROM honua.feature_changes
            WHERE layer_id = $1 AND version_id IS NULL AND generation <= $2
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        long horizon;
        try
        {
            horizon = await FeatureChangePrefix.PublishAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException)
        {
            return null;
        }

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, layerId);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, horizon);
        var newestChange = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long? ?? 0L;
        var compactedThrough = await ReadCompactedThroughAsync(connection, cancellationToken).ConfigureAwait(false);
        return Math.Max(newestChange, Math.Min(compactedThrough, horizon));
    }

    public async Task<bool> HasLayerChangedSinceAsync(long sinceGeneration, int layerId, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM honua.feature_changes
                WHERE generation > $1 AND layer_id = $2 AND version_id IS NULL)
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, sinceGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, layerId);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is true;
    }

    public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
        long sinceGeneration,
        int[] layerIds,
        CancellationToken cancellationToken = default)
        => GetChangesSinceAsync(sinceGeneration, layerIds, objectIds: null, cancellationToken);

    public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
        long sinceGeneration,
        int[] layerIds,
        IReadOnlySet<long>? objectIds,
        CancellationToken cancellationToken = default)
        => GetChangesCoreAsync(new ChangeLogRead(sinceGeneration, layerIds) { ObjectIds = objectIds }, cancellationToken);

    public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
        long sinceGeneration, int[] layerIds, IReadOnlySet<long>? objectIds,
        string excludeOriginReplicaId, CancellationToken cancellationToken = default)
        => GetChangesCoreAsync(
            new ChangeLogRead(sinceGeneration, layerIds) { ObjectIds = objectIds, ExcludeOriginReplicaId = excludeOriginReplicaId },
            cancellationToken);

    public Task<IReadOnlyList<FeatureChange>> GetChangesInWindowAsync(
        long sinceGeneration, long throughGeneration, int[] layerIds,
        string? excludeOriginReplicaId, CancellationToken cancellationToken = default)
        => GetChangesCoreAsync(
            new ChangeLogRead(sinceGeneration, layerIds) { ThroughGeneration = throughGeneration, ExcludeOriginReplicaId = excludeOriginReplicaId },
            cancellationToken);

    public Task<IReadOnlyList<FeatureChange>> GetChangesInWindowAsync(
        FeatureChangeWindow window, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        return GetChangesCoreAsync(
            new ChangeLogRead(window.SinceGeneration, window.LayerIds)
            {
                ThroughGeneration = window.ThroughGeneration,
                Limit = window.Limit,
                PreserveIndividualChanges = window.PreserveIndividualChanges,
                AfterGeneration = window.AfterGeneration,
                AfterObjectId = window.AfterObjectId
            },
            cancellationToken);
    }

    private async Task<IReadOnlyList<FeatureChange>> GetChangesCoreAsync(
        ChangeLogRead read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read.LayerIds);

        if (read.LayerIds.Length == 0 || read.ObjectIds is { Count: 0 })
        {
            return [];
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var sql = read.PreserveIndividualChanges
            ? IndividualChangesSql
            : read.ObjectIds is null
                ? CollapsedChangesSql
                : CollapsedChangesForObjectsSql;
        await using var command = new NpgsqlCommand(sql, connection);
        BindChangeLogParameters(command, read);

        var changes = new List<FeatureChange>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var netOp = reader.GetInt16(5);
            if (netOp == 0)
            {
                continue; // insert+delete = no-op (should be filtered by HAVING but just in case)
            }

            changes.Add(new FeatureChange
            {
                ChangeId = reader.GetInt64(0),
                Generation = reader.GetInt64(1),
                LayerId = reader.GetInt32(2),
                ObjectId = reader.GetInt64(3),
                PublicObjectId = reader.IsDBNull(4) ? null : reader.GetInt64(4),
                Operation = (FeatureChangeOperation)netOp,
                ChangedAt = reader.GetFieldValue<DateTimeOffset>(6),
                OriginReplicaId = reader.IsDBNull(7) ? null : reader.GetString(7),
                PreImageChangeId = reader.IsDBNull(8) ? null : reader.GetInt64(8)
            });
        }

        return changes;
    }

    private static void BindChangeLogParameters(NpgsqlCommand command, ChangeLogRead read)
    {
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, read.SinceGeneration);
        command.Parameters.Add(new NpgsqlParameter { Value = read.LayerIds, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = read.ObjectIds is null ? DBNull.Value : (object)read.ObjectIds.ToArray(),
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint
        });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)read.ExcludeOriginReplicaId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        // Bounding both CTEs collapses each object's history over the window only, so a later
        // window reports what happened after this bound rather than a collapse of the whole log.
        command.Parameters.Add(new NpgsqlParameter { Value = read.ThroughGeneration is long through ? (object)through : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
        // A null limit is LIMIT ALL: replica sync and probes read the whole window.
        command.Parameters.Add(new NpgsqlParameter { Value = read.Limit is int limit ? (object)limit : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = read.AfterGeneration is long afterGen ? (object)afterGen : DBNull.Value,
            NpgsqlDbType = NpgsqlDbType.Bigint
        });
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = read.AfterGeneration.HasValue ? (object)(read.AfterObjectId ?? -1L) : DBNull.Value,
            NpgsqlDbType = NpgsqlDbType.Bigint
        });
    }

    // Every reader of this log sees DEFAULT, so edits in a branch overlay never surface until posted.
    private const string IndividualChangesSql = """
        SELECT change_id, generation, layer_id, objectid, public_objectid, operation,
               changed_at, origin_replica_id, NULL::bigint
        FROM honua.feature_changes
        WHERE generation > $1 AND generation <= $5 AND layer_id = ANY($2) AND version_id IS NULL
          AND ($3::bigint[] IS NULL OR objectid = ANY($3) OR public_objectid = ANY($3))
          AND ($4::text IS NULL OR origin_replica_id IS DISTINCT FROM $4)
          AND ($7::bigint IS NULL OR generation > $7 OR (generation = $7 AND objectid > $8))
        ORDER BY generation, objectid
        LIMIT $6
        """;

    // Collapse multiple changes per (layer_id, objectid) into a single net operation:
    //   - First op Insert + last op anything → if last is Delete, omit; else Insert
    //   - First op Update/Delete + last op Delete → Delete
    //   - First op Update + last op Update → Update
    // The optional objectid filter is pushed into the change-log scan so a probe restricted to
    // a small set of uploaded ids (replica-sync conflict detection) does not materialize the
    // entire change history since the base generation. public_objectid is the durable alias
    // captured by the trigger for custom id.primary layers; unlike the source row, it survives a
    // delete and lets an upload expressed in protocol-facing ids still find the storage change.
    // pre_image_change_id names the window's first change when it recorded the row image from before
    // that change (migration 121), i.e. the state a client synchronized up to the window start holds;
    // it is NULL when the window starts with an insert or the first change predates image capture.
    // Without an objectid filter, scan honua.feature_changes once with no self-join so missing
    // planner statistics after a bulk load cannot turn change collapsing into a nested loop.
    // With an objectid filter (small replica conflict-detection probes), keep matched_objects so
    // a public_objectid match survives even when another change for the same row lacked it or
    // was excluded by origin_replica_id.
    private static readonly string CollapsedChangesSql = FormatCollapsedChangesSql("WITH ranked AS (", SingleScanSourceSql);

    private static readonly string CollapsedChangesForObjectsSql = FormatCollapsedChangesSql(MatchedObjectsCteSql, MatchedObjectsSourceSql);

    private const string MatchedObjectsCteSql = """
        WITH matched_objects AS MATERIALIZED (
            SELECT DISTINCT layer_id, objectid
            FROM honua.feature_changes
            WHERE generation > $1
              AND ($5::bigint IS NULL OR generation <= $5)
              AND layer_id = ANY($2)
              AND version_id IS NULL
              AND ($3::bigint[] IS NULL OR objectid = ANY($3) OR public_objectid = ANY($3))
        ),
        ranked AS (
        """;

    private const string MatchedObjectsSourceSql = """
        FROM honua.feature_changes AS changes
        INNER JOIN matched_objects
            ON matched_objects.layer_id = changes.layer_id
           AND matched_objects.objectid = changes.objectid
        WHERE changes.generation > $1
          AND ($5::bigint IS NULL OR changes.generation <= $5)
          AND changes.version_id IS NULL
        """;

    private const string SingleScanSourceSql = """
        FROM honua.feature_changes AS changes
        WHERE changes.generation > $1
          AND ($5::bigint IS NULL OR changes.generation <= $5)
          AND changes.layer_id = ANY($2)
          AND changes.version_id IS NULL
          AND ($3::bigint[] IS NULL)
        """;

    private static string FormatCollapsedChangesSql(string cte, string source) => $"""
        {cte}
            SELECT changes.change_id, changes.generation, changes.layer_id, changes.objectid,
                   changes.public_objectid, changes.operation, changes.changed_at, changes.origin_replica_id,
                   FIRST_VALUE(changes.operation) OVER (
                       PARTITION BY changes.layer_id, changes.objectid ORDER BY changes.generation) AS first_op,
                   FIRST_VALUE(CASE WHEN changes.pre_attributes IS NOT NULL THEN changes.change_id END) OVER (
                       PARTITION BY changes.layer_id, changes.objectid ORDER BY changes.generation) AS pre_image_change_id,
                   LAST_VALUE(changes.operation) OVER (
                       PARTITION BY changes.layer_id, changes.objectid ORDER BY changes.generation
                       ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) AS last_op,
                   ROW_NUMBER() OVER (
                       PARTITION BY changes.layer_id, changes.objectid ORDER BY changes.generation DESC) AS rn,
                   MAX(changes.generation) OVER (
                       PARTITION BY changes.layer_id, changes.objectid) AS max_gen
            {source}
              AND ($4::text IS NULL OR changes.origin_replica_id IS DISTINCT FROM $4)
        )
        SELECT change_id, max_gen AS generation, layer_id, objectid, public_objectid,
               CASE
                   WHEN first_op = 1 AND last_op = 3 THEN 0
                   WHEN first_op = 1 THEN 1
                   WHEN last_op = 3 THEN 3
                   ELSE 2
               END AS net_operation,
               changed_at, origin_replica_id,
               CASE WHEN first_op <> 1 THEN pre_image_change_id END AS pre_image_change_id
        FROM ranked
        WHERE rn = 1
          AND CASE
                  WHEN first_op = 1 AND last_op = 3 THEN 0
                  WHEN first_op = 1 THEN 1
                  WHEN last_op = 3 THEN 3
                  ELSE 2
              END > 0
          AND ($7::bigint IS NULL OR max_gen > $7 OR (max_gen = $7 AND objectid > $8))
        ORDER BY max_gen, objectid
        LIMIT $6
        """;

    private readonly record struct ChangeLogRead(long SinceGeneration, int[] LayerIds)
    {
        public long? ThroughGeneration { get; init; }

        public IReadOnlySet<long>? ObjectIds { get; init; }

        public string? ExcludeOriginReplicaId { get; init; }

        public int? Limit { get; init; }

        public bool PreserveIndividualChanges { get; init; }

        public long? AfterGeneration { get; init; }

        public long? AfterObjectId { get; init; }
    }
}
