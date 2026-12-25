// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FileImport;

internal static class ImportedDatasetSpatialMetadata
{
    internal readonly record struct Identity(uint RelationOid, short GeometryAttnum);
    internal readonly record struct Facts(Identity Identity, int StorageSrid, double? CoordinateEpoch);

    internal static async Task<SessionLock> AcquireSessionLockAsync(
        NpgsqlConnection connection, string schema, string table, CancellationToken cancellationToken)
    {
        var key = TargetLockKey(schema, table);
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_lock(hashtextextended(@lock_key, 0))", connection);
        command.CommandTimeout = 0;
        command.Parameters.AddWithValue("lock_key", key);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new SessionLock(connection, key);
    }

    // An importer waits for an earlier import of the same table under the import budget rather than the serving
    // timeouts. The session lock outlives the short transaction that sets that budget.
    internal static async Task<SessionLock> AcquireImportSessionLockAsync(
        NpgsqlConnection connection, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ImportStatementBudget.ApplyToStatementsAndLockWaitsAsync(transaction, cancellationToken);
        var key = TargetLockKey(target.Schema, target.Table);
        await using (var command = new NpgsqlCommand(
            "SELECT pg_advisory_lock(hashtextextended(@lock_key, 0))", connection, transaction))
        {
            command.CommandTimeout = 0;
            command.Parameters.AddWithValue("lock_key", key);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var sessionLock = new SessionLock(connection, key);
        try
        {
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch
        {
            await sessionLock.DisposeAsync();
            throw;
        }

        return sessionLock;
    }

    // Null when a live import holds the target.
    internal static async Task<SessionLock?> TryAcquireSessionLockAsync(
        NpgsqlConnection connection, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        var key = TargetLockKey(target.Schema, target.Table);
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(hashtextextended(@lock_key, 0))", connection);
        command.Parameters.AddWithValue("lock_key", key);
        return await command.ExecuteScalarAsync(cancellationToken) is true ? new SessionLock(connection, key) : null;
    }

    internal sealed class SessionLock(NpgsqlConnection connection, string key) : IAsyncDisposable
    {
        private int _released;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }
            await SessionAdvisoryLock.ReleaseAsync(connection, key);
        }
    }

    internal static async Task LockRelationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, string table,
        CancellationToken cancellationToken)
    {
        using var builder = new NpgsqlCommandBuilder();
        var target = $"{builder.QuoteIdentifier(schema)}.{builder.QuoteIdentifier(table)}";
        await using var kind = new NpgsqlCommand(
            "SELECT relkind IN ('m', 'f') FROM pg_catalog.pg_class WHERE oid = to_regclass(@target)", connection, transaction);
        kind.Parameters.AddWithValue("target", target);
        var refusesLockTable = await kind.ExecuteScalarAsync(cancellationToken) is true;

        // LOCK TABLE refuses materialized views and foreign tables; reading one takes the same ACCESS SHARE lock until commit.
        await using var command = new NpgsqlCommand(
            refusesLockTable ? $"SELECT FROM {target} LIMIT 0" : $"LOCK TABLE {target} IN ACCESS SHARE MODE",
            connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<bool> IsAvailableAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string metadataSchema, CancellationToken cancellationToken)
    {
        // Discover first: referencing a missing table in a guarded SELECT still fails at parse time.
        await using var command = new NpgsqlCommand("SELECT to_regclass(@registry_name) IS NOT NULL", connection, transaction);
        command.Parameters.AddWithValue("registry_name", RegistryTable(metadataSchema));
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    // This is the same key as the importer's session lock. Reentrant on its own connection;
    // publication obtains it only after the importing connection releases the session lock.
    internal static async Task LockTargetAsync(
        NpgsqlTransaction transaction, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var advisory = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@lock_key, 0))", transaction.Connection, transaction);
        advisory.Parameters.AddWithValue("lock_key", TargetLockKey(target.Schema, target.Table));
        await advisory.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<Identity> LockAndResolveAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string schema, string table, string geometryColumn, CancellationToken cancellationToken)
    {
        await LockTargetAsync(transaction, (schema, table), cancellationToken);
        await LockRelationAsync(connection, transaction, schema, table, cancellationToken);

        await using var command = new NpgsqlCommand("""
            SELECT c.oid, a.attnum
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
            WHERE n.nspname = @schema AND c.relname = @table
                AND a.attname = @geometry AND a.attnum > 0 AND NOT a.attisdropped
            """, connection, transaction);
        AddTarget(command, schema, table, geometryColumn);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidDataException("Imported dataset geometry identity is no longer available.");
        }
        return new Identity(reader.GetFieldValue<uint>(0), reader.GetInt16(1));
    }

    internal static async Task<Facts?> ReadAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string metadataSchema,
        string schema, string table, string geometryColumn, Identity identity, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT storage_srid, coordinate_epoch
            FROM {RegistryTable(metadataSchema)}
            WHERE schema_name = @schema AND table_name = @table AND geometry_column = @geometry
                AND relation_oid = @relation_oid AND geometry_attnum = @attnum
            FOR UPDATE
            """, connection, transaction);
        AddTarget(command, schema, table, geometryColumn);
        AddIdentity(command, identity);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }
        return new Facts(identity, reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetDouble(1));
    }

    internal static async Task WriteAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string metadataSchema,
        string schema, string table, string geometryColumn, Identity identity,
        int storageSrid, double? coordinateEpoch, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {RegistryTable(metadataSchema)} AS registry
                (schema_name, table_name, geometry_column, relation_oid, geometry_attnum, storage_srid, coordinate_epoch)
            VALUES (@schema, @table, @geometry, @relation_oid, @attnum, @srid, @epoch)
            ON CONFLICT (schema_name, table_name, geometry_column) DO UPDATE SET
                relation_oid = EXCLUDED.relation_oid, geometry_attnum = EXCLUDED.geometry_attnum,
                storage_srid = EXCLUDED.storage_srid, coordinate_epoch = EXCLUDED.coordinate_epoch, updated_at = now(),
                key_field = CASE WHEN registry.relation_oid = EXCLUDED.relation_oid THEN registry.key_field END,
                key_type = CASE WHEN registry.relation_oid = EXCLUDED.relation_oid THEN registry.key_type END,
                key_fields = CASE WHEN registry.relation_oid = EXCLUDED.relation_oid THEN registry.key_fields END,
                key_types = CASE WHEN registry.relation_oid = EXCLUDED.relation_oid THEN registry.key_types END
            """, connection, transaction);
        AddTarget(command, schema, table, geometryColumn);
        AddIdentity(command, identity);
        command.Parameters.AddWithValue("srid", storageSrid);
        command.Parameters.AddWithValue("epoch", NpgsqlDbType.Double, (object?)coordinateEpoch ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task DeleteAsync(
        NpgsqlTransaction transaction, (string MetadataSchema, string Schema, string Table) target,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"DELETE FROM {RegistryTable(target.MetadataSchema)} WHERE schema_name = @schema AND table_name = @table",
            transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", target.Schema);
        command.Parameters.AddWithValue("table", target.Table);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static void ValidateAppend(Facts? facts, int storageSrid, double? coordinateEpoch)
    {
        if (facts is null)
        {
            if (coordinateEpoch.HasValue)
            {
                throw new InvalidDataException("Coordinate epoch is unknown for the existing target; append or upsert cannot adopt a source epoch.");
            }
            return;
        }
        if (facts.Value.StorageSrid != storageSrid || facts.Value.CoordinateEpoch != coordinateEpoch)
        {
            throw new InvalidDataException("Source coordinate epoch or storage CRS does not match the existing target.");
        }
    }

    // Written in the transaction that commits the job's data, so it is present exactly when that data is. The
    // most recent jobs are kept, so a job that stopped before recording its outcome is found after later imports.
    private const int CommittedJobsKept = 50;

    // False when the target has no registry row to record the job in.
    internal static async Task<bool> RecordCommittingJobAsync(
        ImportKeyScope scope, string jobId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {RegistryTable(scope.Target.MetadataSchema)}
            SET committed_job_ids = (array_append(committed_job_ids, @job))[greatest(cardinality(committed_job_ids) + 2 - @kept, 1):]
            WHERE schema_name = @schema AND table_name = @table AND geometry_column = @geometry
            """, scope.Transaction.Connection, scope.Transaction);
        AddTarget(command, scope.Target.Schema, scope.Target.Table, "geometry");
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("kept", CommittedJobsKept);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    internal static async Task<bool> JobCommittedAsync(
        NpgsqlConnection connection, (ImportKeyTarget Target, string JobId) lookup, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM {RegistryTable(lookup.Target.MetadataSchema)}
                           WHERE schema_name = @schema AND table_name = @table AND geometry_column = @geometry
                             AND @job = ANY(committed_job_ids))
            """, connection);
        AddTarget(command, lookup.Target.Schema, lookup.Target.Table, "geometry");
        command.Parameters.AddWithValue("job", lookup.JobId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static string TargetLockKey(string schema, string table) => $"honua.file-import.replace:{schema}.{table}";

    internal static string RegistryTable(string metadataSchema) =>
        SchemaSearchPath.QualifyTable("imported_dataset_spatial_metadata", metadataSchema);

    private static void AddTarget(NpgsqlCommand command, string schema, string table, string geometryColumn)
    {
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("geometry", geometryColumn);
    }

    private static void AddIdentity(NpgsqlCommand command, Identity identity)
    {
        command.Parameters.AddWithValue("relation_oid", NpgsqlDbType.Oid, identity.RelationOid);
        command.Parameters.AddWithValue("attnum", identity.GeometryAttnum);
    }
}
