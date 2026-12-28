// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    private readonly record struct DbExecutionContext(
        NpgsqlConnection Connection,
        NpgsqlTransaction? Transaction,
        CancellationToken CancellationToken);

    private readonly record struct VersionStateResetTarget
    {
        public required Guid VersionId { get; init; }
        public required VersionState ExpectedState { get; init; }
        public CancellationToken LockLostToken { get; init; }
    }

    private sealed class OverlayResolutionTarget
    {
        public required Guid VersionId { get; init; }
        public required int LayerId { get; init; }
        public required long ObjectId { get; init; }
        public required VersionConflictResolutionChoice Choice { get; init; }
        public string? ExpectedDefaultAttributesJson { get; init; }
        public string? ExpectedDefaultGeometryWkt { get; init; }

        public bool DefaultExisted => ExpectedDefaultAttributesJson is not null
            || ExpectedDefaultGeometryWkt is not null;
    }

    private sealed record ResolutionSnapshot(
        string? DefaultAttributesJson,
        string? DefaultGeometryWkt);

    private async Task<bool> ApplyManualResolutionAsync(
        Guid versionId,
        VersionConflictResolution resolution,
        CancellationToken cancellationToken)
    {
        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await using var _ = txConnection;
        var connection = txConnection.RequireNpgsqlConnection();
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var __ = transaction;

        var db = new DbExecutionContext(connection, transaction, cancellationToken);
        var snapshot = await MarkConflictResolvedAsync(versionId, resolution, db).ConfigureAwait(false);
        if (snapshot is null)
        {
            return false;
        }

        var target = new OverlayResolutionTarget
        {
            VersionId = versionId,
            LayerId = resolution.LayerId,
            ObjectId = resolution.ObjectId,
            Choice = resolution.Choice,
            ExpectedDefaultAttributesJson = snapshot.DefaultAttributesJson,
            ExpectedDefaultGeometryWkt = snapshot.DefaultGeometryWkt,
        };
        var affected = await ApplyResolutionInTransactionAsync(target, db).ConfigureAwait(false);
        if (affected == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<ResolutionSnapshot?> MarkConflictResolvedAsync(
        Guid versionId,
        VersionConflictResolution resolution,
        DbExecutionContext db)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE honua.version_conflicts
            SET status = 1, resolution_choice = @choice, resolved_at = now()
            WHERE version_id = @version AND layer_id = @layer AND objectid = @objectid AND status = 0
            RETURNING default_attributes::text, default_geometry_wkt
            """, db.Connection, db.Transaction);
        command.Parameters.AddWithValue("choice", (short)resolution.Choice);
        command.Parameters.AddWithValue("version", versionId);
        command.Parameters.AddWithValue("layer", resolution.LayerId);
        command.Parameters.AddWithValue("objectid", resolution.ObjectId);
        await using var reader = await command.ExecuteReaderAsync(db.CancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(db.CancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new ResolutionSnapshot(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private async Task<int> ApplyResolutionToOverlayAsync(
        OverlayResolutionTarget target,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ApplyResolutionInTransactionAsync(
                target,
                new DbExecutionContext(connection, null, cancellationToken))
            .ConfigureAwait(false);
    }

    private Task<int> ApplyResolutionInTransactionAsync(
        OverlayResolutionTarget target,
        DbExecutionContext db)
        => target.Choice switch
        {
            VersionConflictResolutionChoice.TakeVersion => ApplyTakeVersionAsync(target, db),
            VersionConflictResolutionChoice.TakeDefault => ApplyTakeDefaultAsync(target, db),
            _ => ApplyTakeBaseAsync(target, db),
        };

    private Task<int> ApplyTakeVersionAsync(
        OverlayResolutionTarget target,
        DbExecutionContext db)
    {
        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);
        if (target.DefaultExisted)
        {
            // Rebase Update (2), DeleteUpdate (3), and DuplicateInsert (1 -> 2) onto DEFAULT only when
            // live DEFAULT still matches the reconciled snapshot; otherwise leave the conflict pending.
            return ExecuteResolutionCommandAsync(BuildTakeVersionRebaseSql(featuresTable), target, db);
        }

        // DEFAULT deleted the row (UpdateDelete): promote a branch update or keep a restored insert
        // when DEFAULT is still absent so post recreates the feature; post validates expected absence transactionally.
        return ExecuteResolutionCommandAsync(BuildTakeVersionPromoteSql(featuresTable), target, db);
    }

    internal static string BuildTakeVersionPromoteSql(string featuresTable) => $"""
        UPDATE honua.version_edits ve
        SET operation = 1, base_geometry = NULL, base_attributes = NULL, modified_at = now()
        WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
          AND ve.operation IN (1, 2)
          AND NOT EXISTS (
              SELECT 1 FROM {featuresTable} f
              WHERE f.layer_id = ve.layer_id AND f.objectid = ve.objectid)
        """;

    private Task<int> ApplyTakeDefaultAsync(
        OverlayResolutionTarget target,
        DbExecutionContext db)
    {
        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);
        var sql = target.DefaultExisted
            ? $"""
                UPDATE honua.version_edits ve
                SET operation = 2, geometry = f.geometry, attributes = f.attributes,
                    base_geometry = f.geometry, base_attributes = f.attributes, modified_at = now()
                FROM {featuresTable} f
                WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
                  AND f.layer_id = ve.layer_id AND f.objectid = ve.objectid
                  AND f.attributes IS NOT DISTINCT FROM @expected_default_attrs::jsonb
                  AND ST_AsText(f.geometry) IS NOT DISTINCT FROM @expected_default_geom
                """
            : $"""
                DELETE FROM honua.version_edits ve
                WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
                  AND NOT EXISTS (
                      SELECT 1 FROM {featuresTable} f
                      WHERE f.layer_id = ve.layer_id AND f.objectid = ve.objectid)
                """;
        return ExecuteResolutionCommandAsync(sql, target, db);
    }

    private Task<int> ApplyTakeBaseAsync(
        OverlayResolutionTarget target,
        DbExecutionContext db)
    {
        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);
        var sql = target.DefaultExisted
            ? $"""
                UPDATE honua.version_edits ve
                SET operation = 2,
                    geometry = ve.base_geometry,
                    attributes = ve.base_attributes,
                    base_geometry = f.geometry,
                    base_attributes = f.attributes,
                    modified_at = now()
                FROM {featuresTable} f
                WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
                  AND (ve.base_attributes IS NOT NULL OR ve.base_geometry IS NOT NULL)
                  AND f.layer_id = ve.layer_id AND f.objectid = ve.objectid
                  AND f.attributes IS NOT DISTINCT FROM @expected_default_attrs::jsonb
                  AND ST_AsText(f.geometry) IS NOT DISTINCT FROM @expected_default_geom
                """
            : $"""
                UPDATE honua.version_edits ve
                SET operation = 1,
                    geometry = ve.base_geometry,
                    attributes = ve.base_attributes,
                    base_geometry = NULL,
                    base_attributes = NULL,
                    modified_at = now()
                WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
                  AND (ve.base_attributes IS NOT NULL OR ve.base_geometry IS NOT NULL)
                  AND NOT EXISTS (
                      SELECT 1 FROM {featuresTable} f
                      WHERE f.layer_id = ve.layer_id AND f.objectid = ve.objectid)
                """;
        return ExecuteResolutionCommandAsync(sql, target, db);
    }

    private static async Task<int> ExecuteResolutionCommandAsync(
        string sql,
        OverlayResolutionTarget target,
        DbExecutionContext db)
    {
        await using var command = new NpgsqlCommand(sql, db.Connection, db.Transaction);
        command.Parameters.AddWithValue("version", target.VersionId);
        command.Parameters.AddWithValue("layer", target.LayerId);
        command.Parameters.AddWithValue("objectid", target.ObjectId);
        if (sql.Contains("@expected_default_attrs", StringComparison.Ordinal))
        {
            command.Parameters.Add(new NpgsqlParameter("expected_default_attrs", NpgsqlDbType.Text)
            {
                Value = (object?)target.ExpectedDefaultAttributesJson ?? DBNull.Value
            });
            command.Parameters.Add(new NpgsqlParameter("expected_default_geom", NpgsqlDbType.Text)
            {
                Value = (object?)target.ExpectedDefaultGeometryWkt ?? DBNull.Value
            });
        }

        return await command.ExecuteNonQueryAsync(db.CancellationToken).ConfigureAwait(false);
    }

    private async Task SetVersionStateAsync(
        Guid versionId,
        VersionState state,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "UPDATE honua.gdb_versions SET state = @state, modified_at = now() WHERE version_id = @id",
            connection);
        command.Parameters.AddWithValue("state", (short)state);
        command.Parameters.AddWithValue("id", versionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ResetVersionStateIfOwnedAsync(VersionStateResetTarget target)
    {
        if (!target.LockLostToken.IsCancellationRequested)
        {
            await ResetVersionStateCasAsync(target).ConfigureAwait(false);
            return;
        }

        // On lease loss, a successor that holds the lock owns the state. With the lock reacquired, no
        // reconcile or post is running, so a transient state is left over from this one.
        await using var reacquired = await _versionLock
            .TryAcquireAsync(_lockScope, target.VersionId, MaintenanceLockLease, CancellationToken.None)
            .ConfigureAwait(false);
        if (reacquired is null)
        {
            return;
        }

        await ResetVersionStateCasAsync(target).ConfigureAwait(false);
    }

    private async Task ResetVersionStateCasAsync(VersionStateResetTarget target)
    {
        // Restore with CancellationToken.None so caller cancellation cannot wedge the version.
        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            UPDATE honua.gdb_versions
            SET state = @active, modified_at = now()
            WHERE version_id = @id
              AND state = @expected
            """, connection);
        command.Parameters.AddWithValue("active", (short)VersionState.Active);
        command.Parameters.AddWithValue("id", target.VersionId);
        command.Parameters.AddWithValue("expected", (short)target.ExpectedState);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
