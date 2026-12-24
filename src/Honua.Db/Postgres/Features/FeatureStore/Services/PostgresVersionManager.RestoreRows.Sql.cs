// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    private const string InsertInverseOverlayChangeSql = """
        SELECT pg_current_xact_id(), pg_advisory_xact_lock_shared(144047712, 0);
        INSERT INTO honua.feature_changes
            (generation, layer_id, objectid, public_objectid, operation, version_id,
             actor, source, operation_name, source_id,
             committed_geometry, committed_attributes, committed_created_at, committed_updated_at)
        SELECT nextval('honua.sync_generation'),
               ve.layer_id,
               ve.objectid,
               honua.resolve_feature_public_objectid(
                   ve.layer_id, ve.objectid, COALESCE(ve.base_attributes, ve.attributes)),
               @inverseOp,
               ve.version_id,
               NULLIF(current_setting('honua.temporal_actor', true), ''),
               NULLIF(current_setting('honua.temporal_source', true), '')::SMALLINT,
               NULLIF(current_setting('honua.temporal_operation', true), ''),
               NULLIF(current_setting('honua.temporal_source_id', true), ''),
               CASE WHEN @inverseOp = 3 THEN NULL ELSE ve.base_geometry END,
               CASE WHEN @inverseOp = 3 THEN NULL ELSE COALESCE(ve.base_attributes, '{}'::jsonb) END,
               CASE WHEN @inverseOp = 3 THEN NULL ELSE ve.created_at END,
               CASE WHEN @inverseOp = 3 THEN NULL ELSE now() END
        FROM honua.version_edits ve
        WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
        """;

    private const string ResolveBranchStorageObjectIdSql = """
        SELECT ve.objectid
        FROM honua.version_edits ve
        WHERE ve.version_id = @version AND ve.layer_id = @layer
          AND (
            CASE
                WHEN COALESCE(ve.attributes, ve.base_attributes) ->> @field ~ '^[+-]?[0-9]+$'
                    THEN (COALESCE(ve.attributes, ve.base_attributes) ->> @field)::BIGINT
                WHEN (SELECT value FROM jsonb_each_text(COALESCE(ve.attributes, ve.base_attributes, '{}'::jsonb))
                      WHERE lower(key) = lower(@field) LIMIT 1) ~ '^[+-]?[0-9]+$'
                    THEN (SELECT value FROM jsonb_each_text(COALESCE(ve.attributes, ve.base_attributes, '{}'::jsonb))
                          WHERE lower(key) = lower(@field) LIMIT 1)::BIGINT
                ELSE honua.resolve_feature_public_objectid(
                    ve.layer_id, ve.objectid, COALESCE(ve.attributes, ve.base_attributes))
            END
          ) = @publicOid
        LIMIT 1
        """;

    private static async Task<(long CommonAncestorGeneration, long BranchGeneration)> LockVersionForRestoreAsync(
        SessionTx ctx,
        long? requestedMoment,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT state, common_ancestor_gen, branch_gen
            FROM honua.gdb_versions
            WHERE version_id = @id AND state <> 3
            FOR UPDATE
            """, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("id", ctx.VersionId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Version {ctx.VersionId} does not exist.");
        }

        var state = (VersionState)reader.GetInt16(0);
        if (state is VersionState.Reconciling or VersionState.Posting)
        {
            throw new VersionLockedException(ctx.VersionId);
        }

        var commonAncestorGen = reader.GetInt64(1);
        if (requestedMoment is { } moment && moment != commonAncestorGen)
        {
            throw new NotSupportedException(
                "Restoring rows from an arbitrary historical moment is not supported; omit moment or supply the version's common ancestor moment.");
        }

        return (commonAncestorGen, reader.GetInt64(2));
    }

    private static async Task SetRestoreVersionGucAsync(SessionTx ctx, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config('honua.gdb_version', $1, true)",
            ctx.Connection,
            ctx.Transaction);
        command.Parameters.AddWithValue(ctx.VersionId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string BuildOverlayStateSql(string featuresTable) => $"""
        SELECT ve.operation, (f.objectid IS NOT NULL) AS default_exists,
               ({DefaultMatchesBaseSql}) AS default_matches_base,
               (ve.base_geometry IS NOT NULL OR ve.base_attributes IS NOT NULL) AS has_base
        FROM honua.version_edits ve
        LEFT JOIN {featuresTable} f ON f.layer_id = ve.layer_id AND f.objectid = ve.objectid
        WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
        FOR UPDATE OF ve
        """;

    private static async Task<OverlayRestoreState?> ReadOverlayStateAsync(
        RestoreContext restore,
        VersionRowTarget target,
        CancellationToken cancellationToken)
    {
        var storageObjectId = await ResolveBranchStorageObjectIdAsync(
            (restore.Tx, restore.PublicObjectIdFields), target, cancellationToken)
            .ConfigureAwait(false);
        if (storageObjectId is null)
        {
            return null;
        }

        var sql = BuildOverlayStateSql(restore.FeaturesTable);
        await using var command = new NpgsqlCommand(sql, restore.Tx.Connection, restore.Tx.Transaction);
        command.Parameters.AddWithValue("version", restore.Tx.VersionId);
        command.Parameters.AddWithValue("layer", target.LayerId);
        command.Parameters.AddWithValue("objectid", storageObjectId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? MapOverlayRestoreState(reader, target.LayerId, storageObjectId.Value)
            : null;
    }

    private static OverlayRestoreState MapOverlayRestoreState(
        NpgsqlDataReader reader,
        int layerId,
        long storageObjectId) => new()
        {
            LayerId = layerId,
            StorageObjectId = storageObjectId,
            Operation = reader.GetInt16(0),
            DefaultExists = reader.GetBoolean(1),
            DefaultMatchesBase = reader.GetBoolean(2),
            HasBase = reader.GetBoolean(3),
        };

    private static async Task<long?> ResolveBranchStorageObjectIdAsync(
        (SessionTx Tx, IReadOnlyDictionary<int, string>? PublicObjectIdFields) branch,
        VersionRowTarget target,
        CancellationToken cancellationToken)
    {
        if (branch.PublicObjectIdFields is null
            || !branch.PublicObjectIdFields.TryGetValue(target.LayerId, out var oidField)
            || string.IsNullOrWhiteSpace(oidField))
        {
            return target.ObjectId;
        }

        await using var command = new NpgsqlCommand(
            ResolveBranchStorageObjectIdSql, branch.Tx.Connection, branch.Tx.Transaction);
        command.Parameters.AddWithValue("version", branch.Tx.VersionId);
        command.Parameters.AddWithValue("layer", target.LayerId);
        command.Parameters.AddWithValue("field", oidField);
        command.Parameters.AddWithValue("publicOid", target.ObjectId);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long id ? id : null;
    }

    private static async Task<string> DeleteOverlayRowAsync(
        SessionTx ctx,
        DeleteOverlayTarget delete,
        CancellationToken cancellationToken)
    {
        await RecordInverseOverlayChangeAsync(ctx, delete, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "DELETE FROM honua.version_edits WHERE version_id = @version AND layer_id = @layer AND objectid = @objectid",
            ctx.Connection,
            ctx.Transaction);
        command.Parameters.AddWithValue("version", ctx.VersionId);
        command.Parameters.AddWithValue("layer", delete.Target.LayerId);
        command.Parameters.AddWithValue("objectid", delete.Target.ObjectId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return delete.Reason;
    }

    private static async Task RecordInverseOverlayChangeAsync(
        SessionTx ctx,
        DeleteOverlayTarget delete,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(InsertInverseOverlayChangeSql, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("inverseOp", delete.InverseOperation);
        command.Parameters.AddWithValue("version", ctx.VersionId);
        command.Parameters.AddWithValue("layer", delete.Target.LayerId);
        command.Parameters.AddWithValue("objectid", delete.Target.ObjectId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> RewriteOverlayFromBaseAsync(
        SessionTx ctx,
        RestoreRewrite rewrite,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE honua.version_edits
            SET operation = @op,
                geometry = base_geometry,
                attributes = base_attributes,
                modified_at = now()
            WHERE version_id = @version AND layer_id = @layer AND objectid = @objectid
            """, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("op", rewrite.Operation);
        command.Parameters.AddWithValue("version", ctx.VersionId);
        command.Parameters.AddWithValue("layer", rewrite.Target.LayerId);
        command.Parameters.AddWithValue("objectid", rewrite.Target.ObjectId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rewrite.Reason;
    }

    private static async Task<long> SyncBranchGenerationAsync(
        SessionTx ctx,
        long currentBranchGeneration,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE honua.gdb_versions
            SET branch_gen = GREATEST(
                    @current,
                    COALESCE((SELECT MAX(generation) FROM honua.feature_changes WHERE version_id = @version), 0)),
                modified_at = now()
            WHERE version_id = @version
            RETURNING branch_gen
            """, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("current", currentBranchGeneration);
        command.Parameters.AddWithValue("version", ctx.VersionId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }
}
