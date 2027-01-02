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

internal sealed class FeatureEditPreconditionFailedException : Exception
{
    public FeatureEditPreconditionFailedException(long objectId, Feature? currentFeature)
        : base($"Precondition failed for feature {objectId}: the stored row was modified or deleted by another writer.")
    {
        ObjectId = objectId;
        CurrentFeature = currentFeature;
    }

    public long ObjectId { get; }

    // Null when another writer deleted the row after the caller read it.
    public Feature? CurrentFeature { get; }
}

internal sealed class FeatureEditCommitOutcomeUnknownException : Exception
{
    public FeatureEditCommitOutcomeUnknownException(Exception innerException)
        : base("The feature edit transaction commit outcome is unknown.", innerException)
    {
    }
}

internal sealed class GeometryRequiredForCreateException : Exception
{
    public GeometryRequiredForCreateException(Exception innerException)
        : base(FeatureDataAccess.GeometryRequiredForCreateMessage, innerException)
    {
    }
}

internal sealed class GeometryRequiredForUpdateException : Exception
{
    public GeometryRequiredForUpdateException(Exception innerException)
        : base(FeatureDataAccess.GeometryRequiredForUpdateMessage, innerException)
    {
    }
}

internal sealed partial class FeatureDataAccess
{
    internal const string GeometryRequiredForCreateMessage =
        "Geometry is required for create operation on a spatial layer";

    internal const string GeometryRequiredForUpdateMessage =
        "Geometry is required for update operation on a spatial layer";

    internal static bool IsGeometryColumn(string? columnName)
    {
        if (string.IsNullOrEmpty(columnName))
        {
            return false;
        }

        return columnName.Equals("geometry", StringComparison.OrdinalIgnoreCase)
            || columnName.Equals("geom", StringComparison.OrdinalIgnoreCase)
            || columnName.Equals("shape", StringComparison.OrdinalIgnoreCase)
            || columnName.Equals("the_geom", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsGeometryNotNullViolation(PostgresException ex)
        => ex.SqlState == PostgresErrorCodes.NotNullViolation && IsGeometryColumn(ex.ColumnName);

    public Task<Feature> CreateFeatureAsync(int layerId, Feature feature, CancellationToken cancellationToken)
        => CreateFeatureAsync(new FeatureWritePolicy(layerId, null), feature, cancellationToken);

    public Task<Feature> UpdateFeatureAsync(int layerId, Feature feature, CancellationToken cancellationToken)
        => UpdateFeatureAsync(new FeatureWritePolicy(layerId, null), feature, cancellationToken);

    public Task<Feature> CreateFeatureAsync(FeatureWritePolicy policy, Feature feature, CancellationToken cancellationToken)
        => ExecuteSingleFeatureWriteAsync(new(policy, feature, "create"), cancellationToken);

    public Task<Feature> UpdateFeatureAsync(FeatureWritePolicy policy, Feature feature, CancellationToken cancellationToken)
        => ExecuteSingleFeatureWriteAsync(new(policy, feature, "update"), cancellationToken);

    private sealed record SingleFeatureWrite(FeatureWritePolicy Policy, Feature Feature, string Operation);

    private async Task<Feature> ExecuteSingleFeatureWriteAsync(SingleFeatureWrite request, CancellationToken cancellationToken)
    {
        var (policy, feature, operation) = request;
        async Task<Feature> WriteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
        {
            if (operation == "create")
            {
                return await CreateCheckedAsync(policy.LayerId, feature, policy.RowFilter, connection, transaction, ct).ConfigureAwait(false);
            }
            await EnsureExistingRowVisibleAsync(policy.RowFilter, new RowSecurityContext(connection, transaction, new(_tableName, policy.LayerId, (null, feature.Id))), ct).ConfigureAwait(false);
            var update = feature;
            if (feature.PreserveOmittedMaskedAttributes || feature.PreserveOmittedGeometry || !feature.PreservedAttributeNames.IsDefaultOrEmpty)
            {
                var current = await ReadFeatureForUpdateAsync(policy.LayerId, feature.Id, connection, transaction!, ct).ConfigureAwait(false);
                if (current.HasValue)
                {
                    update = KeepOmittedAttributes(feature, current.Value);
                }
            }
            return await UpdateCheckedAsync(policy.LayerId, update, policy.RowFilter, connection, transaction, null, ct).ConfigureAwait(false);
        }

        if (TryUseTransactionalOutbox(out var scope))
        {
            return await ExecuteSingleRowMutationWithOutboxAsync(operation, scope!, async (connection, transaction, ct) =>
            {
                var written = await WriteAsync(connection, transaction, ct).ConfigureAwait(false);
                return (written.Id, (Feature?)written);
            }, cancellationToken).ConfigureAwait(false);
        }
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var mutation = await RunRowMutationAtomicallyAsync(connection, null, WriteAsync, cancellationToken,
            requireTransaction: policy.RowFilter is not null || feature.PreserveOmittedMaskedAttributes ||
                feature.PreserveOmittedGeometry || !feature.PreservedAttributeNames.IsDefaultOrEmpty).ConfigureAwait(false);
        return mutation.Value;
    }

    public Task<bool> DeleteFeatureAsync(int layerId, long featureId, CancellationToken cancellationToken)
        => DeleteFeatureAsync(new FeatureWritePolicy(layerId, null), featureId, cancellationToken);

    public async Task<bool> DeleteFeatureAsync(FeatureWritePolicy policy, long featureId, CancellationToken cancellationToken)
    {
        var layerId = policy.LayerId;
        if (TryUseTransactionalOutbox(out var outboxScope))
        {
            // Single-row delete path with outbox: open a transaction so the DELETE ... RETURNING
            // capture and the outbox INSERT commit together. The recorder runs only when the
            // RETURNING row was actually deleted; missing rows skip the outbox write entirely.
            var (Connection, Transaction) = await _connectionProvider.OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            await using var _ = Connection;
            await using var __ = Transaction;
            var npgsql = Connection.RequireNpgsqlConnection();
            var npgsqlTransaction = (NpgsqlTransaction)Transaction;

            await EnsureExistingRowVisibleAsync(policy.RowFilter, new RowSecurityContext(npgsql, npgsqlTransaction, new(_tableName, layerId, (null, featureId))), cancellationToken).ConfigureAwait(false);
            var deleted = await DeleteWithConnectionAsync(layerId, featureId, npgsql, npgsqlTransaction, ownerGuard: null, cancellationToken).ConfigureAwait(false);
            if (deleted.Deleted)
            {
                await TryWriteOutboxRowAsync(
                    outboxScope!,
                    Connection,
                    Transaction,
                    featureId,
                    "delete",
                    deleted.Snapshot,
                    cancellationToken).ConfigureAwait(false);
                await CaptureDeletedAttachmentsAsync(
                    layerId,
                    featureId,
                    npgsql,
                    npgsqlTransaction,
                    npgsqlTransaction,
                    deleted,
                    cancellationToken).ConfigureAwait(false);
            }

            await CommitAndReleaseAttachmentBlobsAsync(npgsqlTransaction, cancellationToken).ConfigureAwait(false);
            return deleted.Deleted;
        }

        await using var conn = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (_attachmentCleanup is null && policy.RowFilter is null)
        {
            var simpleDelete = await DeleteWithConnectionAsync(layerId, featureId, conn, transaction: null, ownerGuard: null, cancellationToken).ConfigureAwait(false);
            return simpleDelete.Deleted;
        }

        // The feature row and its attachment rows commit together. Blobs follow that commit,
        // including when this delete is the only statement in the request.
        await using var rowTransaction = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        var npgsqlRowTransaction = (NpgsqlTransaction)rowTransaction;
        await EnsureExistingRowVisibleAsync(policy.RowFilter, new RowSecurityContext(conn, npgsqlRowTransaction, new(_tableName, layerId, (null, featureId))), cancellationToken).ConfigureAwait(false);
        var deletedRow = await DeleteWithConnectionAsync(layerId, featureId, conn, npgsqlRowTransaction, ownerGuard: null, cancellationToken).ConfigureAwait(false);
        if (deletedRow.Deleted)
        {
            await CaptureDeletedAttachmentsAsync(
                layerId,
                featureId,
                conn,
                npgsqlRowTransaction,
                npgsqlRowTransaction,
                deletedRow,
                cancellationToken).ConfigureAwait(false);
        }

        await CommitAndReleaseAttachmentBlobsAsync(npgsqlRowTransaction, cancellationToken).ConfigureAwait(false);
        return deletedRow.Deleted;
    }

    private bool TryUseTransactionalOutbox([NotNullWhen(true)] out FeatureMutationOutboxScopeData? scope)
    {
        scope = FeatureMutationOutboxScope.Current;
        if (scope is null)
        {
            return false;
        }

        // A scope without a registered outbox repository is a wiring error: the protocol
        // layer opened a scope expecting durable CDC intent, so falling through to the
        // autocommit fast path would silently drop the envelope the scope was set up to
        // record â€” the exact gap the transactional outbox is meant to close. Fail loud
        // instead so the misconfiguration surfaces as a mutation failure rather than as
        // silent CDC loss. Capability provider and repository must be registered together.
        if (_outboxRepository is null)
        {
            throw new InvalidOperationException(
                "Feature mutation outbox scope is active but no IFeatureChangeOutboxWriter " +
                "is registered. The Postgres feature-store DI must register both the outbox " +
                "writer and the capability provider together so an opened scope can durably " +
                "commit its CDC envelope.");
        }

        return true;
    }

    private async Task<Feature> ExecuteSingleRowMutationWithOutboxAsync(
        string operation,
        FeatureMutationOutboxScopeData scope,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<(long ObjectId, Feature? Snapshot)>> mutate,
        CancellationToken cancellationToken)
    {
        var (Connection, Transaction) = await _connectionProvider.OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await using var _ = Connection;
        await using var __ = Transaction;
        var npgsql = Connection.RequireNpgsqlConnection();
        var npgsqlTransaction = (NpgsqlTransaction)Transaction;

        var (objectId, snapshot) = await mutate(npgsql, npgsqlTransaction, cancellationToken).ConfigureAwait(false);

        await TryWriteOutboxRowAsync(
            scope,
            Connection,
            Transaction,
            objectId,
            operation,
            snapshot,
            cancellationToken).ConfigureAwait(false);

        await Transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return snapshot ?? throw new InvalidOperationException("Mutation returned no snapshot.");
    }

    private async Task TryWriteOutboxRowAsync(
        FeatureMutationOutboxScopeData scope,
        DbConnection connection,
        DbTransaction transaction,
        long objectId,
        string operation,
        Feature? snapshot,
        CancellationToken cancellationToken)
    {
        if (_outboxRepository is null)
        {
            return;
        }

        var entry = scope.EntryFactory(objectId, operation, snapshot);
        if (entry is null)
        {
            return;
        }

        await _outboxRepository.WriteOutboxRowAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
    }

    private static readonly AsyncLocal<PendingGrpcEditReceipt?> PendingGrpcReceipt = new();

    public async Task<FeatureEditApplication> ApplyEditsAsync(
        int layerId,
        FeatureEditBatch editBatch,
        FeatureEditIdempotencyReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        var pending = new PendingGrpcEditReceipt { Receipt = receipt };
        var previous = PendingGrpcReceipt.Value;
        PendingGrpcReceipt.Value = pending;
        try
        {
            var result = await ApplyEditsAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false);
            return new FeatureEditApplication
            {
                Result = result,
                ReceiptDurable = pending.Durable,
                SupersededByExistingReceipt = pending.Superseded,
            };
        }
        finally
        {
            PendingGrpcReceipt.Value = previous;
        }
    }

    public async Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken)
    {
        if (editBatch.IsEmpty)
        {
            return FeatureEditResult.Success(0, 0, 0);
        }

        // Branch-versioned edits route to the overlay write path (ADR-0051). DEFAULT
        // (null/IsDefault) falls through to the byte-identical base write path below, untouched.
        if (editBatch.VersionContext is { IsDefault: false })
        {
            return await ApplyVersionedEditsWithFreshSnapshotAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false);
        }

        // A keyed receipt has to share the edit's transaction even when the caller allows
        // partial success. Autocommit would make the receipt a second, losable write. The lock behind an
        // expected absence lasts only as long as a transaction.
        IsolationLevel? isolationLevel = editBatch.RollbackOnFailure || PendingGrpcReceipt.Value is not null || editBatch.ExpectsAbsence
            ? SelectEditIsolationLevel(editBatch)
            : null;
        await using var session = await OpenEditSessionAsync((layerId, editBatch), isolationLevel, cancellationToken).ConfigureAwait(false);
        var connection = session.Connection;
        var transaction = session.Transaction;

        var preconditions = BuildPreconditionMap(editBatch);

        // Hoist partial-result accumulators outside the try so the outer catch for
        // the non-transactional path can report already-committed rows as successes rather than
        // re-marking them as failures (which drives clients to re-submit, creating duplicates).
        var partialCreatedIds = ImmutableArray<long>.Empty;
        var partialCreateResults = ImmutableArray<EditOperationResult>.Empty;
        var partialUpdateResults = ImmutableArray<EditOperationResult>.Empty;
        var partialDeleteResults = ImmutableArray<EditOperationResult>.Empty;

        try
        {
            await ReserveExpectedAbsencesAsync(session, (layerId, editBatch), cancellationToken).ConfigureAwait(false);
            if (!editBatch.Operations.IsDefaultOrEmpty)
            {
                return await ApplyOrderedEditsAsync(
                    layerId,
                    editBatch,
                    connection,
                    transaction,
                    preconditions,
                    manageTransaction: true,
                    cancellationToken).ConfigureAwait(false);
            }

            var (createdIds, createResults) = await ProcessCreatesWithResultsAsync(
                layerId,
                editBatch.Creates,
                connection,
                transaction,
                editBatch.RowSecurityWriteCheck,
                cancellationToken);
            partialCreatedIds = createdIds;
            partialCreateResults = createResults;
            // A cancelled autocommit returns the rows already recorded. Do not start
            // the next kind; the catch below attaches the unknown tail.
            cancellationToken.ThrowIfCancellationRequested();

            var (updatedCount, updateResults) = await ProcessUpdatesWithResultsAsync(
                layerId,
                editBatch.Updates,
                connection,
                transaction,
                preconditions,
                editBatch.RowSecurityWriteCheck,
                editBatch.OwnerGuards,
                cancellationToken);
            partialUpdateResults = updateResults;
            cancellationToken.ThrowIfCancellationRequested();

            var (deletedCount, deleteResults) = await ProcessDeletesWithResultsAsync(
                new(editBatch.Deletes, (layerId, editBatch.RowSecurityWriteCheck), editBatch.OwnerGuards),
                new(connection, transaction, preconditions),
                cancellationToken);
            partialDeleteResults = deleteResults;
            cancellationToken.ThrowIfCancellationRequested();

            var hasErrors = System.Linq.Enumerable.Any(createResults, r => !r.IsSuccess) ||
                            System.Linq.Enumerable.Any(updateResults, r => !r.IsSuccess) ||
                            System.Linq.Enumerable.Any(deleteResults, r => !r.IsSuccess);

            if (hasErrors && editBatch.RollbackOnFailure)
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    DiscardPendingAttachmentBlobs(transaction);
                }
                return FeatureEditResult.Rollback(createResults, updateResults, deleteResults);
            }

            var committed = hasErrors
                ? FeatureEditResult.Success(
                    System.Linq.Enumerable.Count(createResults, r => r.IsSuccess),
                    System.Linq.Enumerable.Count(updateResults, r => r.IsSuccess),
                    System.Linq.Enumerable.Count(deleteResults, r => r.IsSuccess),
                    createdIds,
                    createResults,
                    updateResults,
                    deleteResults,
                    wasRolledBack: false)
                : FeatureEditResult.Success(
                    createdIds.Length,
                    updatedCount,
                    deletedCount,
                    createdIds,
                    createResults,
                    updateResults,
                    deleteResults,
                    wasRolledBack: false);
            if (transaction != null)
            {
                return await CommitStagedResultAsync(connection, transaction, committed, cancellationToken)
                    .ConfigureAwait(false);
            }

            return committed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && transaction != null)
        {
            // rollbackOnFailure and a keyed receipt share one transaction. Dispose rolls
            // it back, so a partial receipt would name rows that do not stay committed.
            // Autocommit (no transaction) falls through and returns the rows already
            // committed plus an unknown tail. Staged attachment blobs belong to
            // rows this dispose restores, so they must not be deleted.
            DiscardPendingAttachmentBlobs(transaction!);
            throw;
        }
        // Intentionally broad: this is the top-level edit-batch error handler; any
        // unexpected failure must still roll back the transaction (if any) and return a
        // FeatureEditResult describing which operations succeeded before the failure,
        // rather than letting the exception propagate past the batch boundary.
        catch (Exception ex) when (ex is not OutOfMemoryException and not ExpectedAbsenceException)
        {
            if (ex is AdaptiveCreatePartialFailureException partialCreateFailure)
            {
                partialCreatedIds = partialCreateFailure.CreatedIds;
                partialCreateResults = partialCreateFailure.Results;
                ex = partialCreateFailure.InnerException!;
            }

            if (ex is not OperationCanceledException)
            {
                Log.ApplyEditsFailed(_logger, layerId, editBatch.TotalOperations, ex);
            }

            if (transaction != null)
            {
                await RollbackIfNeededAsync(transaction).ConfigureAwait(false);
                // Unknown commit may have restored the feature rows. Keep their blobs.
                DiscardPendingAttachmentBlobs(transaction);
                var commitOutcomeUnknown = ex is FeatureEditCommitOutcomeUnknownException;
                var errorMessage = commitOutcomeUnknown
                    ? "Transaction commit outcome is unknown."
                    : "Transaction failed.";
                var (createResults, updateResults, deleteResults) = CreateFailedOperationResults(
                    editBatch,
                    ex,
                    errorMessage);

                return commitOutcomeUnknown
                    ? FeatureEditResult.FailureWithUnknownCommitOutcome(createResults, updateResults, deleteResults)
                    : FeatureEditResult.Rollback(createResults, updateResults, deleteResults);
            }

            // For the non-transactional path the partial accumulators above capture
            // every result that was recorded before the exception. Only operations that did
            // not yet produce a result (the unprocessed tail) should be reported as failed.
            // Reporting all as failed previously drove clients to re-submit already-committed
            // rows, creating duplicates. Cancellation uses the same shape so an autocommit
            // that already landed is not reported as a clean rollback.
            var unrecordedMessage = ex is OperationCanceledException
                ? "Edit cancelled."
                : "Edit batch failed.";
            var unrecordedCode = FailureCodeOf(ex);
            var tailCreateFailures = editBatch.Creates.Length > partialCreateResults.Length
                ? System.Linq.Enumerable
                    .Repeat(EditOperationResult.FailureWithUnknownCommitOutcome(unrecordedMessage, unrecordedCode), editBatch.Creates.Length - partialCreateResults.Length)
                    .ToImmutableArray()
                : ImmutableArray<EditOperationResult>.Empty;
            var tailUpdateFailures = editBatch.Updates.Length > partialUpdateResults.Length
                ? editBatch.Updates
                    .Skip(partialUpdateResults.Length)
                    .Select(f => EditOperationResult.FailureWithUnknownCommitOutcome(unrecordedMessage, unrecordedCode, f.Id))
                    .ToImmutableArray()
                : ImmutableArray<EditOperationResult>.Empty;
            var tailDeleteFailures = editBatch.Deletes.Length > partialDeleteResults.Length
                ? editBatch.Deletes
                    .Skip(partialDeleteResults.Length)
                    .Select(id => EditOperationResult.FailureWithUnknownCommitOutcome(unrecordedMessage, unrecordedCode, id))
                    .ToImmutableArray()
                : ImmutableArray<EditOperationResult>.Empty;

            var finalCreateResults = partialCreateResults.AddRange(tailCreateFailures);
            var finalUpdateResults = partialUpdateResults.AddRange(tailUpdateFailures);
            var finalDeleteResults = partialDeleteResults.AddRange(tailDeleteFailures);

            return FeatureEditResult.Success(
                System.Linq.Enumerable.Count(finalCreateResults, r => r.IsSuccess),
                System.Linq.Enumerable.Count(finalUpdateResults, r => r.IsSuccess),
                System.Linq.Enumerable.Count(finalDeleteResults, r => r.IsSuccess),
                partialCreatedIds,
                finalCreateResults,
                finalUpdateResults,
                finalDeleteResults,
                wasRolledBack: false);
        }
    }

    public async Task<IFeatureWriterTransaction> BeginTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken)
    {
        var (connection, transaction) = await _connectionProvider
            .OpenTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
        return new PostgresFeatureWriterTransaction(
            this,
            connection,
            (NpgsqlTransaction)transaction);
    }
}
