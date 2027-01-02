// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Attachments;
using NetTopologySuite.IO;
using Npgsql;
using NpgsqlTypes;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    private async Task<(int updatedCount, ImmutableArray<EditOperationResult> results)> ProcessUpdatesWithResultsAsync(
        int layerId,
        ImmutableArray<Feature> features,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Dictionary<long, FeatureEditPrecondition>? preconditions,
        SqlFragment? writeCheck,
        ImmutableArray<OwnerEditGuard> ownerGuards,
        CancellationToken cancellationToken)
    {
        if (features.Length == 0)
        {
            return (0, ImmutableArray<EditOperationResult>.Empty);
        }

        var updatedCount = 0;
        var results = new List<EditOperationResult>();

        foreach (var feature in features)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (transaction != null)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                return (updatedCount, results.ToImmutableArray());
            }

            // Advance per-operation outbox metadata once per attempt; failed updates must
            // consume their queued slot so the next successful update gets its own
            // GeometryChanged / requestId rather than the failed row's.
            FeatureMutationOutboxScope.Current?.BeginRowAttempt?.Invoke("update");
            try
            {
                var updated = await ApplyBatchUpdateAsync(feature,
                    new(new(connection, transaction, new(_tableName, layerId, (null, feature.Id))),
                        (writeCheck, OwnerEditGuard.Find(ownerGuards, feature.Id)), preconditions), cancellationToken).ConfigureAwait(false);
                updatedCount++;
                results.Add(EditOperationResult.Success(updated.Value.Id, feature.Attributes.GetValueOrDefault("globalId")?.ToString()) with
                {
                    OperationEvidence = updated.Evidence,
                    WrittenStateToken = WrittenStateTokenOf(updated.Value.Id, preconditions)
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Stop the rest of the batch. An open transaction still rolls
                // back. Autocommit returns the rows already recorded.
                if (transaction != null)
                {
                    throw;
                }

                return (updatedCount, results.ToImmutableArray());
            }
            catch (FeatureEditPreconditionFailedException ex)
            {
                results.Add(EditOperationResult.PreconditionFailed(feature.Id) with { PreconditionFailureFeature = ex.CurrentFeature });
            }
            // Intentionally broad: per-row failure in the batch update path; sanitize via
            // GetSafeEditOperationError and let the rest of the batch continue.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                results.Add(CreateLoggedFailedOperationResult(ex, new("Update", layerId, feature.Id)));
            }
        }

        return (updatedCount, results.ToImmutableArray());
    }

    private sealed record DeleteBatch(
        ImmutableArray<long> FeatureIds, (int LayerId, SqlFragment? WriteCheck) Policy, ImmutableArray<OwnerEditGuard> OwnerGuards);
    private sealed record DeleteExecution(
        NpgsqlConnection Connection, NpgsqlTransaction? Transaction, Dictionary<long, FeatureEditPrecondition>? Preconditions);

    private async Task<(int deletedCount, ImmutableArray<EditOperationResult> results)> ProcessDeletesWithResultsAsync(
        DeleteBatch batch, DeleteExecution execution, CancellationToken cancellationToken)
    {
        var (featureIds, policy, ownerGuards) = batch;
        var (layerId, writeCheck) = policy;
        var (connection, transaction, preconditions) = execution;
        if (featureIds.Length == 0)
        {
            return (0, ImmutableArray<EditOperationResult>.Empty);
        }

        var deletedCount = 0;
        var results = new List<EditOperationResult>();

        foreach (var featureId in featureIds)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (transaction != null)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                return (deletedCount, results.ToImmutableArray());
            }

            FeatureEditPrecondition precondition = default;
            var hasPrecondition = preconditions?.TryGetValue(featureId, out precondition) == true;

            // Advance per-operation outbox metadata once per attempt; rows that throw or
            // miss the snapshot (no RETURNING) must consume their slot so the next
            // successful delete gets its own queued requestId.
            FeatureMutationOutboxScope.Current?.BeginRowAttempt?.Invoke("delete");
            try
            {
                var deleted = await RunRowMutationAtomicallyAsync(
                    connection,
                    transaction,
                    async (conn, tx, ct) =>
                    {
                        var preparation = new RowMutationPreparation(
                            new RowSecurityContext(conn, tx, new(_tableName, layerId, (null, featureId))),
                            hasPrecondition ? precondition : null, writeCheck);
                        if (!await PrepareCheckedDeleteAsync(preparation, ct).ConfigureAwait(false))
                        {
                            return new DeleteOutcome(Deleted: true, Snapshot: null);
                        }

                        var d = await DeleteWithConnectionAsync(
                            layerId, featureId, conn, tx, OwnerEditGuard.Find(ownerGuards, featureId), ct).ConfigureAwait(false);
                        if (d.Deleted)
                        {
                            await TryWriteOutboxRowForBatchAsync(conn, tx, featureId, "delete", d.Snapshot, ct).ConfigureAwait(false);
                            d = await CaptureDeletedAttachmentsAsync(layerId, featureId, conn, tx, transaction, d, ct).ConfigureAwait(false);
                        }
                        return d;
                    },
                    cancellationToken,
                    requireTransaction: hasPrecondition || writeCheck is not null || _attachmentCleanup is not null).ConfigureAwait(false);
                if (deleted.Value.Deleted)
                {
                    if (transaction is null)
                    {
                        // rollbackOnFailure is false: this row already committed. Remove its
                        // blobs now so a later failed edit cannot leave them behind.
                        await ReleaseCommittedAttachmentBlobsAsync(deleted.Value.AttachmentBlobs).ConfigureAwait(false);
                    }

                    deletedCount++;
                    results.Add(EditOperationResult.Success(featureId) with { OperationEvidence = deleted.Evidence });
                }
                else
                {
                    results.Add(EditOperationResult.Failure($"Feature {featureId} not found", objectId: featureId));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Stop the rest of the batch. An open transaction still rolls
                // back. Autocommit returns the rows already recorded.
                if (transaction != null)
                {
                    throw;
                }

                return (deletedCount, results.ToImmutableArray());
            }
            catch (FeatureEditPreconditionFailedException ex)
            {
                results.Add(EditOperationResult.PreconditionFailed(featureId) with { PreconditionFailureFeature = ex.CurrentFeature });
            }
            // Intentionally broad: per-row failure in the batch delete path; sanitize via
            // GetSafeEditOperationError and let the rest of the batch continue.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                results.Add(CreateLoggedFailedOperationResult(ex, new("Delete", layerId, featureId)));
            }
        }

        return (deletedCount, results.ToImmutableArray());
    }

    private async Task TryWriteOutboxRowForBatchAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long objectId,
        string operation,
        Feature? snapshot,
        CancellationToken cancellationToken)
    {
        // Use TryUseTransactionalOutbox so a scope-set/repository-missing combination
        // throws here too: the batch/ordered-edit paths can reach this helper through
        // RunRowMutationAtomicallyAsync without going through TryUseTransactionalOutbox
        // first (when the caller already holds a batch transaction), so the same guard
        // is needed to prevent the wiring error from silently dropping the outbox row.
        if (!TryUseTransactionalOutbox(out var scope))
        {
            return;
        }

        var entry = scope.EntryFactory(objectId, operation, snapshot);
        if (entry is null)
        {
            return;
        }

        if (transaction is null)
        {
            // Callers in the active-outbox batch path must wrap the row mutation and this
            // INSERT in a per-row transaction via RunRowMutationAtomicallyAsync so the two
            // commit atomically. Reaching this branch indicates a coding error; throwing
            // here surfaces it loudly rather than silently splitting the mutation and the
            // outbox row across separate connections (which would expose the CDC durability
            // gap the outbox is meant to close).
            throw new InvalidOperationException(
                "Outbox writes require an active transaction when a feature mutation scope is open.");
        }

        // TryUseTransactionalOutbox above already guaranteed _outboxRepository is non-null
        // (it throws on the scope-set/repository-missing combination). The bang!-suppress
        // is just a compiler hint; nullable analysis cannot see across the helper.
        await _outboxRepository!.WriteOutboxRowAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
    }
}
