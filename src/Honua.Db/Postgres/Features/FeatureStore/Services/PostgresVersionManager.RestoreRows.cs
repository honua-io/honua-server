// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    private const int MaxRestoreRows = 1000;

    public Task<VersionRestoreRowsResult> RestoreRowsAsync(
        VersionRestoreRowsRequest request,
        CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        var targets = ValidateAndDedupeRestoreTargets(request);

        return RunUnderVersionLockAsync(
            request.VersionId,
            token => RestoreRowsUnderLockAsync(request, targets, token),
            cancellationToken);
    }

    private static VersionRowTarget[] ValidateAndDedupeRestoreTargets(VersionRestoreRowsRequest request)
    {
        if (request.Moment is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "moment must be non-negative.");
        }

        if (request.Rows is null || request.Rows.Count == 0)
        {
            throw new ArgumentException("At least one row target is required.", nameof(request));
        }

        if (request.Rows.Count > MaxRestoreRows)
        {
            throw new ArgumentOutOfRangeException(nameof(request), $"At most {MaxRestoreRows} rows can be restored per request.");
        }

        return request.Rows.Distinct().ToArray();
    }

    private readonly record struct RestoreContext(
        SessionTx Tx,
        string FeaturesTable,
        IReadOnlyDictionary<int, SqlFragment> WriteFilters,
        IReadOnlyDictionary<int, string>? PublicObjectIdFields);

    private readonly record struct DeleteOverlayTarget(
        VersionRowTarget Target,
        string Reason,
        short PriorOperation,
        bool HasBase);

    private async Task<VersionRestoreRowsResult> RestoreRowsUnderLockAsync(
        VersionRestoreRowsRequest request,
        VersionRowTarget[] targets,
        CancellationToken cancellationToken)
    {
        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);
        var writeFilters = await ResolveRestoreWriteFiltersAsync(targets, cancellationToken).ConfigureAwait(false);
        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        await using var txScope = txConnection;
        var connection = txConnection.RequireNpgsqlConnection();
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var transactionScope = transaction;

        var ctx = new SessionTx(connection, transaction, request.VersionId);
        var version = await PrepareRestoreTransactionAsync(ctx, request, cancellationToken).ConfigureAwait(false);
        var restore = new RestoreContext(ctx, featuresTable, writeFilters, request.PublicObjectIdFieldsByLayer);
        var (restored, outcomes) = await RestoreTargetsAsync(restore, targets, cancellationToken).ConfigureAwait(false);

        var branchGen = restored > 0
            ? await SyncBranchGenerationAsync(ctx, version.BranchGeneration, cancellationToken).ConfigureAwait(false)
            : version.BranchGeneration;

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return new VersionRestoreRowsResult(restored, branchGen, outcomes);
    }

    private async Task<Dictionary<int, SqlFragment>> ResolveRestoreWriteFiltersAsync(
        VersionRowTarget[] targets,
        CancellationToken cancellationToken)
    {
        var filters = new Dictionary<int, SqlFragment>();
        if (_readSecurity is null)
        {
            return filters;
        }

        foreach (var layerId in targets.Select(static t => t.LayerId).Distinct())
        {
            var rls = await _readSecurity.ResolveRowLevelSecurityFilterAsync(layerId, cancellationToken)
                .ConfigureAwait(false);
            if (rls is not null)
            {
                filters[layerId] = rls;
            }
        }

        return filters;
    }

    private static async Task<(long CommonAncestorGeneration, long BranchGeneration)> PrepareRestoreTransactionAsync(
        SessionTx ctx,
        VersionRestoreRowsRequest request,
        CancellationToken cancellationToken)
    {
        var version = await LockVersionForRestoreAsync(ctx, request.Moment, cancellationToken).ConfigureAwait(false);
        await EnsureNoBlockingEditSessionAsync(new SessionGuard
        {
            Connection = ctx.Connection,
            Transaction = ctx.Transaction,
            VersionId = request.VersionId,
            CallerOwner = request.CallerOwner,
        }, cancellationToken).ConfigureAwait(false);
        await SetRestoreVersionGucAsync(ctx, cancellationToken).ConfigureAwait(false);
        return version;
    }

    private static async Task<(int Restored, ImmutableArray<VersionRestoreRowOutcome> Outcomes)> RestoreTargetsAsync(
        RestoreContext restore,
        VersionRowTarget[] targets,
        CancellationToken cancellationToken)
    {
        var restored = 0;
        var outcomes = ImmutableArray.CreateBuilder<VersionRestoreRowOutcome>(targets.Length);
        foreach (var target in targets)
        {
            var outcome = await RestoreSingleRowAsync(restore, target, cancellationToken).ConfigureAwait(false);
            if (outcome.Restored)
            {
                restored++;
            }

            outcomes.Add(outcome);
        }

        return (restored, outcomes.ToImmutable());
    }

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

    private static async Task<VersionRestoreRowOutcome> RestoreSingleRowAsync(
        RestoreContext restore,
        VersionRowTarget target,
        CancellationToken cancellationToken)
    {
        var state = await ReadOverlayStateAsync(restore, target, cancellationToken).ConfigureAwait(false);
        if (state is null)
        {
            return SkippedOutcome(target, "not_modified");
        }

        var row = state.Value;
        var storageTarget = new VersionRowTarget(target.LayerId, row.StorageObjectId);
        await EnsureRestoreRowWriteAllowedAsync(restore, row, cancellationToken).ConfigureAwait(false);

        var reason = await ApplyRestoreActionAsync(restore.Tx, (storageTarget, row), cancellationToken)
            .ConfigureAwait(false);
        return RestoredOutcome(target, reason);
    }

    private static Task<string> ApplyRestoreActionAsync(
        SessionTx ctx,
        (VersionRowTarget Target, OverlayRestoreState Row) item,
        CancellationToken cancellationToken)
    {
        var (target, row) = item;
        return row.Operation switch
        {
            1 => DeleteOverlayRowAsync(ctx, new DeleteOverlayTarget(target, "removed_branch_insert", 1, row.HasBase), cancellationToken),
            3 when row.DefaultExists && row.DefaultMatchesBase
                => DeleteOverlayRowAsync(ctx, new DeleteOverlayTarget(target, "restored_delete", 3, row.HasBase), cancellationToken),
            3 when row.DefaultExists && row.HasBase
                => RewriteOverlayFromBaseAsync(ctx, new RestoreRewrite(target, 2, "restored_update"), cancellationToken),
            3 when row.HasBase
                => RewriteOverlayFromBaseAsync(ctx, new RestoreRewrite(target, 1, "restored_insert"), cancellationToken),
            3 => DeleteOverlayRowAsync(ctx, new DeleteOverlayTarget(target, "removed_branch_delete", 3, row.HasBase), cancellationToken),
            2 when row.DefaultExists && row.DefaultMatchesBase
                => DeleteOverlayRowAsync(ctx, new DeleteOverlayTarget(target, "restored_update", 2, row.HasBase), cancellationToken),
            2 when !row.DefaultExists && row.HasBase
                => RewriteOverlayFromBaseAsync(ctx, new RestoreRewrite(target, 1, "restored_insert"), cancellationToken),
            _ => RewriteOverlayFromBaseAsync(ctx, new RestoreRewrite(target, 2, "restored_update"), cancellationToken),
        };
    }

    private static async Task EnsureRestoreRowWriteAllowedAsync(
        RestoreContext restore,
        OverlayRestoreState row,
        CancellationToken cancellationToken)
    {
        if (!restore.WriteFilters.TryGetValue(row.LayerId, out var writeCheck))
        {
            return;
        }

        var check = new VersionOverlayRlsSql.OverlayRlsCheck(
            restore.Tx.Connection, restore.Tx.Transaction, restore.Tx.VersionId, row.LayerId, row.StorageObjectId);
        var checkCurrent = row.Operation is 1 or 2;
        var checkBase = row.Operation == 2 || (row.Operation == 3 && row.HasBase);
        if (checkCurrent && !await VersionOverlayRlsSql.MatchesImageAsync(
                check, new VersionOverlayRlsSql.OverlayRlsPredicate(writeCheck, OverlayImageKind.Current), cancellationToken).ConfigureAwait(false))
        {
            throw new ResourceAccessDeniedException();
        }

        if (checkBase && !await VersionOverlayRlsSql.MatchesImageAsync(
                check, new VersionOverlayRlsSql.OverlayRlsPredicate(writeCheck, OverlayImageKind.Base), cancellationToken).ConfigureAwait(false))
        {
            throw new ResourceAccessDeniedException();
        }
    }

    private static async Task<OverlayRestoreState?> ReadOverlayStateAsync(
        RestoreContext restore,
        VersionRowTarget target,
        CancellationToken cancellationToken)
    {
        var storageObjectId = await ResolveRestoreStorageObjectIdAsync(restore, target, cancellationToken)
            .ConfigureAwait(false);
        if (storageObjectId is null)
        {
            return null;
        }

        var sql = $"""
            SELECT ve.operation, (f.objectid IS NOT NULL) AS default_exists,
                   ({DefaultMatchesBaseSql}) AS default_matches_base,
                   (ve.base_geometry IS NOT NULL OR ve.base_attributes IS NOT NULL) AS has_base
            FROM honua.version_edits ve
            LEFT JOIN {restore.FeaturesTable} f ON f.layer_id = ve.layer_id AND f.objectid = ve.objectid
            WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
            FOR UPDATE OF ve
            """;
        await using var command = new NpgsqlCommand(sql, restore.Tx.Connection, restore.Tx.Transaction);
        command.Parameters.AddWithValue("version", restore.Tx.VersionId);
        command.Parameters.AddWithValue("layer", target.LayerId);
        command.Parameters.AddWithValue("objectid", storageObjectId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new OverlayRestoreState
        {
            LayerId = target.LayerId,
            StorageObjectId = storageObjectId.Value,
            Operation = reader.GetInt16(0),
            DefaultExists = reader.GetBoolean(1),
            DefaultMatchesBase = reader.GetBoolean(2),
            HasBase = reader.GetBoolean(3),
        };
    }

    private static async Task<long?> ResolveRestoreStorageObjectIdAsync(
        RestoreContext restore,
        VersionRowTarget target,
        CancellationToken cancellationToken)
    {
        if (restore.PublicObjectIdFields is null
            || !restore.PublicObjectIdFields.TryGetValue(target.LayerId, out var oidField)
            || string.IsNullOrWhiteSpace(oidField))
        {
            return target.ObjectId;
        }

        const string sql = """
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

        await using var command = new NpgsqlCommand(sql, restore.Tx.Connection, restore.Tx.Transaction);
        command.Parameters.AddWithValue("version", restore.Tx.VersionId);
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
        var inverseOp = delete.PriorOperation switch
        {
            1 => (short)3,
            2 => (short)2,
            3 when delete.HasBase => (short)1,
            _ => (short)3,
        };
        const string sql = """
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

        await using var command = new NpgsqlCommand(sql, ctx.Connection, ctx.Transaction);
        command.Parameters.AddWithValue("inverseOp", inverseOp);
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

    private static VersionRestoreRowOutcome RestoredOutcome(VersionRowTarget target, string reason) => new()
    {
        LayerId = target.LayerId,
        ObjectId = target.ObjectId,
        Restored = true,
        Reason = reason,
    };

    private static VersionRestoreRowOutcome SkippedOutcome(VersionRowTarget target, string reason) => new()
    {
        LayerId = target.LayerId,
        ObjectId = target.ObjectId,
        Restored = false,
        Reason = reason,
    };

    private readonly record struct RestoreRewrite(VersionRowTarget Target, short Operation, string Reason);

    private readonly record struct OverlayRestoreState
    {
        public required int LayerId { get; init; }
        public required long StorageObjectId { get; init; }
        public required short Operation { get; init; }
        public required bool DefaultExists { get; init; }
        public required bool DefaultMatchesBase { get; init; }
        public required bool HasBase { get; init; }
    }
}
