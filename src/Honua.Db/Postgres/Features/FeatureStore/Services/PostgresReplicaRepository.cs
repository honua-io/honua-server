// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed class PostgresReplicaRepository : IReplicaRepository
{
    // Shared with tests/seed/demo-stac-imagery-v1.sql and PostgresFeatureChangeCompactor.
    // Key 1 serializes missing-relation checks; key 3 waits for any in-flight compaction batch.
    internal const int FeatureRecoveryLockNamespace = 144047712;
    internal const int FeatureRecoveryLockKey = 1;
    internal const int CompactionAdvisoryLockKey = 3;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;

    public PostgresReplicaRepository(
        IAdoNetDatabaseConnectionProvider connectionProvider)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
    }

    public async Task UpsertAsync(ReplicaRecord record, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateUpsertCommand(connection, transaction: null, record);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<ReplicaRecord> RegisterAtCurrentGenerationAsync(
        ReplicaRecord record,
        CancellationToken cancellationToken = default)
        => RegisterAsync(record, RegistrationMode.ReadyAtCurrentGeneration, cancellationToken);

    // Persists last_sync_generation = 0 so compaction waits until the initial download records its cursor.
    public Task<ReplicaRecord> RegisterForInitialDownloadAsync(
        ReplicaRecord record,
        CancellationToken cancellationToken = default)
        => RegisterAsync(record, RegistrationMode.PendingInitialDownload, cancellationToken);

    private enum RegistrationMode
    {
        ReadyAtCurrentGeneration,
        PendingInitialDownload,
    }

    private async Task<ReplicaRecord> RegisterAsync(
        ReplicaRecord record,
        RegistrationMode mode,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        // Advance the committed prefix before the transaction; the horizon read below returns it.
        _ = await FeatureChangePrefix.SettleAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await AcquireAdvisoryLockAsync(new AdvisoryLockScope(connection, transaction), FeatureRecoveryLockKey, cancellationToken).ConfigureAwait(false);
        if (mode == RegistrationMode.PendingInitialDownload)
        {
            await AcquireAdvisoryLockAsync(new AdvisoryLockScope(connection, transaction), CompactionAdvisoryLockKey, cancellationToken).ConfigureAwait(false);
        }

        long currentGeneration;
        await using (var generationCommand = new NpgsqlCommand(
            "SELECT honua.feature_change_read_horizon()", connection, transaction))
        {
            currentGeneration = (long)(await generationCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        }

        var registered = mode == RegistrationMode.PendingInitialDownload
            ? record with { LastSyncGeneration = 0, ResyncTargetGeneration = currentGeneration }
            : record with { LastSyncGeneration = currentGeneration };
        await using (var upsert = CreateUpsertCommand(connection, transaction, registered))
        {
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return registered;
    }

    private readonly record struct AdvisoryLockScope(NpgsqlConnection Connection, NpgsqlTransaction Transaction);

    private static async Task AcquireAdvisoryLockAsync(
        AdvisoryLockScope scope,
        int key,
        CancellationToken cancellationToken)
    {
        await using var lockCommand = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(@namespace, @key)", scope.Connection, scope.Transaction);
        lockCommand.Parameters.AddWithValue("@namespace", FeatureRecoveryLockNamespace);
        lockCommand.Parameters.AddWithValue("@key", key);
        await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlCommand CreateUpsertCommand(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        ReplicaRecord record)
    {
        const string sql = """
            INSERT INTO honua.replicas (replica_id, replica_name, service_id, owner_id, sync_model, layer_ids, created_at, last_sync_time, last_sync_generation, upload_base_generation, scope_definition, storage_layer_ids, resync_target_generation, resync_origin_generation)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
            ON CONFLICT (replica_id) DO UPDATE SET
                replica_name = EXCLUDED.replica_name,
                sync_model = EXCLUDED.sync_model,
                layer_ids = EXCLUDED.layer_ids,
                last_sync_time = EXCLUDED.last_sync_time,
                last_sync_generation = EXCLUDED.last_sync_generation,
                upload_base_generation = EXCLUDED.upload_base_generation,
                scope_definition = EXCLUDED.scope_definition,
                storage_layer_ids = EXCLUDED.storage_layer_ids,
                resync_target_generation = EXCLUDED.resync_target_generation,
                resync_origin_generation = EXCLUDED.resync_origin_generation
            """;

        var command = new NpgsqlCommand(sql, connection, transaction);
        AddReplicaParameters(command, record);
        return command;
    }

    private static void AddReplicaParameters(NpgsqlCommand command, ReplicaRecord record)
    {
        command.Parameters.AddWithValue(NpgsqlDbType.Text, record.ReplicaId);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, record.ReplicaName);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, record.ServiceId);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)record.OwnerId ?? DBNull.Value);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, record.SyncModel);
        command.Parameters.Add(new NpgsqlParameter { Value = record.LayerIds, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
        command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, record.CreatedAt);
        command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, record.LastSyncTime);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, record.LastSyncGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, record.UploadBaseGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, (object?)record.ScopeDefinition ?? DBNull.Value);
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = (object?)record.StorageLayerIds ?? DBNull.Value,
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer
        });
        AddNullableGeneration(command, record.ResyncTargetGeneration);
        AddNullableGeneration(command, record.ResyncOriginGeneration);
    }

    private static void AddNullableGeneration(NpgsqlCommand command, long? generation)
        => command.Parameters.AddWithValue(NpgsqlDbType.Bigint, generation.HasValue ? generation.Value : DBNull.Value);

    public async Task<bool> TryUpdateSyncStateAsync(
        ReplicaRecord record,
        long expectedLastSyncGeneration,
        long expectedUploadBaseGeneration,
        CancellationToken cancellationToken = default)
    {
        // Compare-and-set on the sync cursors: the UPDATE only applies when the persisted
        // generations still match the values the caller read before the sync, so a concurrent
        // synchronizeReplica of the same replica cannot regress the winner's cursor.
        const string sql = """
            UPDATE honua.replicas
            SET last_sync_time = $2,
                last_sync_generation = $3,
                upload_base_generation = $4,
                resync_target_generation = $7,
                resync_origin_generation = $8
            WHERE replica_id = $1
              AND last_sync_generation = $5
              AND upload_base_generation = $6
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);

        command.Parameters.AddWithValue(NpgsqlDbType.Text, record.ReplicaId);
        command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, record.LastSyncTime);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, record.LastSyncGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, record.UploadBaseGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, expectedLastSyncGeneration);
        command.Parameters.AddWithValue(NpgsqlDbType.Bigint, expectedUploadBaseGeneration);
        AddNullableGeneration(command, record.ResyncTargetGeneration);
        AddNullableGeneration(command, record.ResyncOriginGeneration);

        var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rowsAffected > 0;
    }

    public async Task<bool> TryUpdateResyncTargetAsync(
        string replicaId,
        ResyncTargetUpdate update,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE honua.replicas
            SET resync_target_generation = $2,
                resync_origin_generation = $4
            WHERE replica_id = $1
              AND resync_target_generation IS NOT DISTINCT FROM $3
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);

        command.Parameters.AddWithValue(NpgsqlDbType.Text, replicaId);
        AddNullableGeneration(command, update.Next);
        AddNullableGeneration(command, update.Expected);
        AddNullableGeneration(command, update.NextOrigin);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    public async Task<ReplicaRecord?> GetAsync(string replicaId, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT replica_id, replica_name, service_id, owner_id, sync_model, layer_ids,
                   created_at, last_sync_time, last_sync_generation, upload_base_generation, scope_definition, storage_layer_ids, resync_target_generation,
                   resync_origin_generation
            FROM honua.replicas
            WHERE replica_id = $1
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, replicaId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadRecord(reader);
    }

    internal const int DefaultMaxReplicasPerService = BoundedReadLimits.DefaultMaxRows;

    internal const string ListByServiceSql = """
            SELECT replica_id, replica_name, service_id, owner_id, sync_model, layer_ids,
                   created_at, last_sync_time, last_sync_generation, upload_base_generation, scope_definition, storage_layer_ids, resync_target_generation,
                   resync_origin_generation
            FROM honua.replicas
            WHERE lower(service_id) = lower($1)
            ORDER BY created_at DESC, replica_id ASC
            LIMIT $2
            """;

    public async Task<IReadOnlyList<ReplicaRecord>> ListByServiceAsync(string serviceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(ListByServiceSql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, serviceId);
        BoundedReadLimits.ConfigurePositional(command, DefaultMaxReplicasPerService);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<ReplicaRecord>();

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadRecord(reader));
        }

        BoundedReadLimits.EnsureWithinLimit(results.Count, DefaultMaxReplicasPerService, $"Replica list for service '{serviceId}'");
        return results;
    }

    private static ReplicaRecord ReadRecord(NpgsqlDataReader reader) => new()
    {
        ReplicaId = reader.GetString(0),
        ReplicaName = reader.GetString(1),
        ServiceId = reader.GetString(2),
        OwnerId = reader.IsDBNull(3) ? null : reader.GetString(3),
        SyncModel = reader.GetString(4),
        LayerIds = (int[])reader.GetValue(5),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(6),
        LastSyncTime = reader.GetFieldValue<DateTimeOffset>(7),
        LastSyncGeneration = reader.GetInt64(8),
        UploadBaseGeneration = reader.GetInt64(9),
        ScopeDefinition = reader.IsDBNull(10) ? null : reader.GetString(10),
        StorageLayerIds = reader.IsDBNull(11) ? null : (int[])reader.GetValue(11),
        ResyncTargetGeneration = reader.IsDBNull(12) ? null : reader.GetInt64(12),
        ResyncOriginGeneration = reader.IsDBNull(13) ? null : reader.GetInt64(13)
    };

    public async Task<bool> RemoveAsync(string replicaId, CancellationToken cancellationToken = default)
    {
        const string sql = "DELETE FROM honua.replicas WHERE replica_id = $1";

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, replicaId);

        var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rowsAffected > 0;
    }
}
