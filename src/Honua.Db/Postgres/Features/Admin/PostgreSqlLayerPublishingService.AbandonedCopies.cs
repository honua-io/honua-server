// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Admin;

// A publish commits its copied rows before its catalog rows, so a killed server can leave rows that no layer
// owns. Only a record in unpublished_layer_copies proves that. Rows without a catalog entry prove nothing: a
// deleted layer's rows look the same while their own cleanup job removes them in batches.
//
// Exactly one side ends a record. The catalog transaction deletes an unclaimed record, or fails. The
// reclaimer claims an old record first, and only then deletes the rows. A claim is never given back.
//
// Every publish attempt reserves its own layer id, so a record never names the rows of a later attempt.
internal sealed partial class PostgreSqlLayerPublishingService
{
    // Far longer than a catalog transaction and its retries. It matters when the publish lost its database session.
    internal static readonly TimeSpan AbandonedCopyAge = TimeSpan.FromHours(1);

    // Another server takes over a claim whose holder stopped; each deleted batch renews the claim.
    private static readonly TimeSpan _copyClaimDuration = TimeSpan.FromMinutes(10);

    private readonly int _featureCleanupBatchSize =
        (publishingOptions ?? new LayerPublishingOptions()).GetValidatedFeatureCleanupBatchSize();

    private string UnpublishedCopiesTable => SchemaSearchPath.QualifyTable("unpublished_layer_copies", MetadataSchemaName);

    // A copy that fails keeps its record for a later pass.
    internal async Task ReclaimAbandonedCopiesAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        while (await ClaimAbandonedCopyAsync(connection, connectionString, cancellationToken).ConfigureAwait(false) is { } rows)
        {
            try
            {
                var deleted = await DeleteCopiedRowsInBatchesAsync(connection, rows, cancellationToken).ConfigureAwait(false);
                await RemoveAbandonedCopyAsync(connection, rows, cancellationToken).ConfigureAwait(false);
                AbandonedLayerCopyMetrics.CopyReclaimed();
                Log.AbandonedCopyReclaimed(_logger, deleted, rows.FeaturesSchema, rows.LayerId);
            }
            catch (NpgsqlException exception) when (connection.State == ConnectionState.Open)
            {
                Log.UnpublishedRowsNotDiscarded(_logger, rows.LayerId, exception);
            }
        }
    }

    private async Task RecordUnpublishedCopyAsync(
        NpgsqlTransaction transaction, UnpublishedLayerRows rows, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {UnpublishedCopiesTable} (layer_id, features_schema, global_id_field, view_schema, view_name, copied_at)
            VALUES (@layerId, @featuresSchema, @globalIdField, @viewSchema, @viewName, clock_timestamp());
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@layerId", rows.LayerId);
        command.Parameters.AddWithValue("@featuresSchema", rows.FeaturesSchema);
        AddOptionalText(command, "@globalIdField", rows.GlobalIdIndex?.Field);
        AddOptionalText(command, "@viewSchema", rows.GeometryFamilyView?.Schema);
        AddOptionalText(command, "@viewName", rows.GeometryFamilyView?.ViewName);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddOptionalText(NpgsqlCommand command, string name, string? value)
        => command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });

    // The reclaimer may already have deleted rows of a claimed copy, so its layer must not be published.
    private async Task TakeOwnershipOfCopyAsync(NpgsqlTransaction transaction, int layerId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"DELETE FROM {UnpublishedCopiesTable} WHERE layer_id = @layerId AND claimed_at IS NULL;",
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Conflict,
                "The publish took too long and its copied rows were removed. Publish the layer again.");
        }
    }

    private async Task<UnpublishedLayerRows?> ClaimAbandonedCopyAsync(
        NpgsqlConnection connection, string connectionString, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {UnpublishedCopiesTable} AS claimed
            SET claimed_at = clock_timestamp()
            WHERE claimed.layer_id = (
                SELECT copy.layer_id
                FROM {UnpublishedCopiesTable} AS copy
                WHERE copy.copied_at < clock_timestamp() - @age
                  AND (copy.claimed_at IS NULL OR copy.claimed_at < clock_timestamp() - @claimDuration)
                  AND NOT EXISTS (SELECT 1 FROM {LayersTable} AS layer WHERE layer.layer_id = copy.layer_id)
                  AND pg_try_advisory_xact_lock(hashtextextended(@ownershipKeyPrefix || copy.layer_id::text, 0))
                ORDER BY copy.copied_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING layer_id, features_schema, global_id_field, view_schema, view_name;
            """, connection);
        command.Parameters.AddWithValue("@age", AbandonedCopyAge);
        command.Parameters.AddWithValue("@ownershipKeyPrefix", CopyOwnership.KeyPrefix(MetadataSchemaName));
        command.Parameters.AddWithValue("@claimDuration", _copyClaimDuration);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadUnpublishedCopy(reader, connectionString)
            : null;
    }

    private static UnpublishedLayerRows ReadUnpublishedCopy(NpgsqlDataReader reader, string connectionString)
    {
        var layerId = reader.GetInt32(0);
        var featuresSchema = reader.GetString(1);
        return new UnpublishedLayerRows
        {
            ConnectionString = connectionString,
            LayerId = layerId,
            FeaturesSchema = featuresSchema,
            GlobalIdIndex = reader.IsDBNull(2)
                ? null
                : new ManagedGlobalIdIndex
                {
                    FeaturesSchema = featuresSchema,
                    FeaturesTable = ManagedFeaturesTableName,
                    LayerId = layerId,
                    Field = reader.GetString(2),
                },
            GeometryFamilyView = reader.IsDBNull(3) || reader.IsDBNull(4) ? null : (reader.GetString(3), reader.GetString(4)),
        };
    }

    private async Task<long> DeleteCopiedRowsInBatchesAsync(
        NpgsqlConnection connection, UnpublishedLayerRows rows, CancellationToken cancellationToken)
    {
        if (!await RelationExistsAsync(connection, rows.FeaturesTable, cancellationToken).ConfigureAwait(false))
        {
            Log.AbandonedCopyTableMissing(_logger, rows.FeaturesSchema, rows.LayerId);
            return 0;
        }

        var total = 0L;
        int deleted;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await SkipChangeLogForSnapshotLoadAsync(transaction, cancellationToken).ConfigureAwait(false);
            deleted = await ExecuteFeatureCleanupBatchAsync(
                new DeletionSession(connection, transaction),
                new FeatureBatchTarget(rows.FeaturesTable, [rows.LayerId], _featureCleanupBatchSize),
                cancellationToken).ConfigureAwait(false);
            await RenewCopyClaimAsync(transaction, rows.LayerId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted >= _featureCleanupBatchSize);

        return total;
    }

    private static async Task<bool> RelationExistsAsync(
        NpgsqlConnection connection, string relation, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@relation) IS NOT NULL", connection);
        command.Parameters.AddWithValue("@relation", relation);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private async Task RenewCopyClaimAsync(NpgsqlTransaction transaction, int layerId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {UnpublishedCopiesTable} SET claimed_at = clock_timestamp() WHERE layer_id = @layerId;",
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Dropping the index locks the shared feature table. Every other reader and writer queues behind a waiting
    // drop, so it gives up quickly and a later pass tries again.
    private async Task RemoveAbandonedCopyAsync(
        NpgsqlConnection connection, UnpublishedLayerRows rows, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var lockTimeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", connection, transaction))
        {
            await lockTimeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var cleanup = new CleanupCommandContext(
            transaction, ResolveCleanupCommandTimeoutSeconds(MaterializationTimeoutSeconds), cancellationToken);
        await DeleteChangeLogAsync(cleanup, rows.LayerId).ConfigureAwait(false);
        await DeleteLayerRowsAsync(cleanup, UnpublishedCopiesTable, rows.LayerId).ConfigureAwait(false);
        await DropUnpublishedArtifactsAsync(cleanup, rows).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    // Tells the reclaimer that the publish is alive. The publish keeps one connection open from its copy to its
    // catalog commit, and the lock belongs to that session: a publish that loses the lock has also lost the
    // connection it needs to commit. A session lock means nothing behind a pooler that shares sessions between
    // transactions; the claim on the record keeps the rows safe there too.
    private sealed class CopyOwnership(NpgsqlConnection connection, string metadataSchema) : IAsyncDisposable
    {
        private string? _heldKey;

        public static string KeyPrefix(string metadataSchema) => $"honua:layer-copy:{metadataSchema}:";

        public async Task HoldAsync(NpgsqlTransaction transaction, int layerId, CancellationToken cancellationToken)
        {
            var key = KeyPrefix(metadataSchema) + layerId.ToString(CultureInfo.InvariantCulture);
            await using var command = new NpgsqlCommand(
                "SELECT pg_advisory_lock(hashtextextended(@lock_key, 0))", connection, transaction);
            command.Parameters.AddWithValue("lock_key", key);
            _heldKey = key;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_heldKey is { } key)
            {
                _heldKey = null;
                try
                {
                    await SessionAdvisoryLock.ReleaseAsync(connection, key).ConfigureAwait(false);
                }
                catch (NpgsqlException)
                {
                    // The lock ended with the session. A committed publish must not be reported as failed for it.
                }
            }
        }
    }
}
