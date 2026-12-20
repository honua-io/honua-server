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

    private readonly record struct RestoreContext
    {
        public required SessionTx Tx { get; init; }
        public required string FeaturesTable { get; init; }
        public required Dictionary<int, SqlFragment> WriteFilters { get; init; }
        public IReadOnlyDictionary<int, string>? PublicObjectIdFields { get; init; }
    }

    private readonly record struct DeleteOverlayTarget
    {
        public required VersionRowTarget Target { get; init; }
        public required string Reason { get; init; }
        public required short InverseOperation { get; init; }
    }

    private static short ResolveInverseOperationWithBase(short priorOperation) => priorOperation switch
    {
        1 => 3,
        2 => 2,
        3 => 1,
        _ => 3,
    };

    private static short ResolveInverseOperationWithoutBase(short priorOperation) => priorOperation switch
    {
        1 => 3,
        2 => 2,
        _ => 3,
    };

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
        var restore = new RestoreContext
        {
            Tx = ctx,
            FeaturesTable = featuresTable,
            WriteFilters = writeFilters,
            PublicObjectIdFields = request.PublicObjectIdFieldsByLayer,
        };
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
        var inverseOp = row.HasBase
            ? ResolveInverseOperationWithBase(row.Operation)
            : ResolveInverseOperationWithoutBase(row.Operation);
        return row.Operation switch
        {
            1 => DeleteOverlayRowAsync(ctx, NewDeleteTarget(target, "removed_branch_insert", inverseOp), cancellationToken),
            3 when row.DefaultExists && row.DefaultMatchesBase
                => DeleteOverlayRowAsync(ctx, NewDeleteTarget(target, "restored_delete", inverseOp), cancellationToken),
            3 when row.DefaultExists && row.HasBase
                => RewriteOverlayFromBaseAsync(ctx, new RestoreRewrite(target, 2, "restored_update"), cancellationToken),
            3 when row.HasBase
                => RewriteOverlayFromBaseAsync(ctx, new RestoreRewrite(target, 1, "restored_insert"), cancellationToken),
            3 => DeleteOverlayRowAsync(ctx, NewDeleteTarget(target, "removed_branch_delete", inverseOp), cancellationToken),
            2 when row.DefaultExists && row.DefaultMatchesBase
                => DeleteOverlayRowAsync(ctx, NewDeleteTarget(target, "restored_update", inverseOp), cancellationToken),
            2 when !row.DefaultExists && row.HasBase
                => RewriteOverlayFromBaseAsync(ctx, new RestoreRewrite(target, 1, "restored_insert"), cancellationToken),
            _ => RewriteOverlayFromBaseAsync(ctx, new RestoreRewrite(target, 2, "restored_update"), cancellationToken),
        };
    }

    private static DeleteOverlayTarget NewDeleteTarget(VersionRowTarget target, string reason, short inverseOperation) => new()
    {
        Target = target,
        Reason = reason,
        InverseOperation = inverseOperation,
    };

    private static async Task EnsureRestoreRowWriteAllowedAsync(
        RestoreContext restore,
        OverlayRestoreState row,
        CancellationToken cancellationToken)
    {
        if (!restore.WriteFilters.TryGetValue(row.LayerId, out var writeCheck))
        {
            return;
        }

        var check = new VersionOverlayRlsSql.OverlayRlsCheck
        {
            Connection = restore.Tx.Connection,
            Transaction = restore.Tx.Transaction,
            VersionId = restore.Tx.VersionId,
            LayerId = row.LayerId,
            ObjectId = row.StorageObjectId,
        };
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
