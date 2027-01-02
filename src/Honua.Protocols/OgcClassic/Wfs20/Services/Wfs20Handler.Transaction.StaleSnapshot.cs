// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private readonly record struct StaleSnapshotReplay(XElement Root, TransactionPreparationResult Prepared)
    {
        public bool RollbackOnFailure { get; init; }
    }

    private readonly record struct StaleSnapshotOutcome(
        TransactionPreparationResult Prepared,
        FeatureEditResult Result,
        IResult? Refusal);

    // Every Update and Replace is guarded by the snapshot it was merged from. A transaction that only
    // changes rows of one layer is read, merged and written again when another writer commits first,
    // under the same stale-snapshot policy as GeoServices and gRPC.
    private async Task<StaleSnapshotOutcome> ApplyReplayingStaleSnapshotsAsync(
        HttpContext context,
        StaleSnapshotReplay replay,
        CancellationToken cancellationToken)
    {
        var (root, prepared) = replay;
        var rollbackOnFailure = replay.RollbackOnFailure;
        var editResult = await ApplyPreparedTransactionAsync(context, prepared, rollbackOnFailure, cancellationToken)
            .ConfigureAwait(false);
        for (var attempt = 1; ReplaysStaleSnapshot(prepared) && StaleSnapshotRetry.ShouldRetry(attempt, editResult); attempt++)
        {
            await StaleSnapshotRetry.DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
            prepared = await PrepareTransactionAsync(context, root, cancellationToken).ConfigureAwait(false);
            if (!prepared.IsValid)
            {
                return new(prepared, editResult, prepared.ErrorResult);
            }

            editResult = prepared.Operations.IsDefaultOrEmpty
                ? FeatureEditResult.Success(0, 0, 0)
                : await ApplyPreparedTransactionAsync(context, prepared, rollbackOnFailure, cancellationToken).ConfigureAwait(false);
        }

        if (editResult.WasRolledBack && EditOperationResult.AnyPreconditionFailure(editResult.UpdateResults))
        {
            Wfs20Log.TransactionRolledBack(_logger, EditOperationResult.ConcurrentChangeMessage);
            return new(prepared, editResult, Wfs20ErrorResults.CreateTransactionConflict(context, EditOperationResult.ConcurrentChangeMessage));
        }

        return new(prepared, AsConcurrentChanges(editResult), null);
    }

    private static bool ReplaysStaleSnapshot(TransactionPreparationResult prepared)
        => prepared.InsertCount == 0 && prepared.ParsedDeleteActions == 0 && prepared.TargetsOneStorageLayer;

    // WFS carries no client precondition, so a failed one is the server's snapshot guard losing a race.
    private static FeatureEditResult AsConcurrentChanges(FeatureEditResult editResult)
        => EditOperationResult.AnyPreconditionFailure(editResult.UpdateResults)
            ? editResult with
            {
                UpdateResults = [.. editResult.UpdateResults.Select(static result =>
                    result.IsPreconditionFailure || result.ErrorCode == EditOperationResult.PreconditionFailedErrorCode
                        ? EditOperationResult.Failure(
                            EditOperationResult.ConcurrentChangeMessage,
                            EditOperationResult.ConcurrentChangeErrorCode,
                            result.ObjectId)
                        : result)],
            }
            : editResult;
}
