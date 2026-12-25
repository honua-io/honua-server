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
                    errorMessage,
                    commitOutcomeUnknown);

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
            var tailCreateFailures = editBatch.Creates.Length > partialCreateResults.Length
                ? System.Linq.Enumerable
                    .Repeat(EditOperationResult.FailureWithUnknownCommitOutcome(unrecordedMessage), editBatch.Creates.Length - partialCreateResults.Length)
                    .ToImmutableArray()
                : ImmutableArray<EditOperationResult>.Empty;
            var tailUpdateFailures = editBatch.Updates.Length > partialUpdateResults.Length
                ? editBatch.Updates
                    .Skip(partialUpdateResults.Length)
                    .Select(f => EditOperationResult.FailureWithUnknownCommitOutcome(unrecordedMessage, objectId: f.Id))
                    .ToImmutableArray()
                : ImmutableArray<EditOperationResult>.Empty;
            var tailDeleteFailures = editBatch.Deletes.Length > partialDeleteResults.Length
                ? editBatch.Deletes
                    .Skip(partialDeleteResults.Length)
                    .Select(id => EditOperationResult.FailureWithUnknownCommitOutcome(unrecordedMessage, objectId: id))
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

    private static Dictionary<long, FeatureEditPrecondition>? BuildPreconditionMap(FeatureEditBatch editBatch)
    {
        if (editBatch.Preconditions.IsDefaultOrEmpty)
        {
            return null;
        }

        var map = new Dictionary<long, FeatureEditPrecondition>(editBatch.Preconditions.Length);
        foreach (var precondition in editBatch.Preconditions.Where(
                     p => p.ExpectedRowAbsent || !string.IsNullOrEmpty(p.ExpectedStateToken) || p.ExpectedMaxGeneration.HasValue))
        {
            map[precondition.ObjectId] = precondition;
        }

        return map.Count == 0 ? null : map;
    }

    private async Task<Feature?> EnsurePreconditionSatisfiedAsync(
        RowSecurityContext row,
        FeatureEditPrecondition precondition,
        CancellationToken cancellationToken)
    {
        var layerId = row.Target.LayerId;
        var objectId = row.Target.Row.ObjectId;
        if (precondition.ExpectedRowAbsent)
        {
            await ReserveExpectedAbsenceKeyAsync(row, cancellationToken).ConfigureAwait(false);
        }

        var current = await ReadFeatureForUpdateAsync(
            layerId,
            objectId,
            row.Connection,
            row.Transaction!,
            cancellationToken).ConfigureAwait(false);
        var checkedRow = ValidatePreconditionAgainstRow(objectId, current, precondition);
        if (precondition.ExpectedMaxGeneration is { } expectedMaxGeneration)
        {
            var currentGeneration = await ReadRowChangeGenerationAsync(
                layerId, objectId, row.Connection, row.Transaction!, cancellationToken).ConfigureAwait(false);
            if (currentGeneration > expectedMaxGeneration)
            {
                throw new FeatureEditPreconditionFailedException(
                    objectId, MaskConflictFeature(checkedRow, precondition));
            }
        }

        return checkedRow;
    }

    private async Task<long> ReadRowChangeGenerationAsync(
        int layerId,
        long objectId,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COALESCE(MAX(generation), 0)::bigint
            FROM honua.feature_changes
            WHERE layer_id = $1 AND objectid = $2 AND version_id IS NULL
            """;
        await using var command = new NpgsqlCommand(sql, connection) { Transaction = transaction };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(objectId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long generation
            ? generation
            : 0L;
    }

    private static Feature? MaskConflictFeature(Feature? current, FeatureEditPrecondition precondition)
    {
        if (!current.HasValue || precondition.MaskedFields.IsDefaultOrEmpty)
        {
            return current;
        }

        var masked = precondition.MaskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return current.Value with
        {
            Attributes = current.Value.Attributes.RemoveRange(current.Value.Attributes.Keys.Where(masked.Contains))
        };
    }

    internal static Feature? ValidatePreconditionAgainstRow(
        long objectId,
        Feature? current,
        FeatureEditPrecondition precondition)
    {
        if (!current.HasValue)
        {
            if (precondition.ExpectedRowAbsent)
            {
                return null;
            }

            throw new FeatureEditPreconditionFailedException(objectId, currentFeature: null);
        }

        if (precondition.ExpectedRowAbsent ||
            (!string.IsNullOrEmpty(precondition.ExpectedStateToken) &&
             !string.Equals(
                 FeatureStateToken.Compute(current.Value),
                 precondition.ExpectedStateToken,
                 StringComparison.Ordinal)))
        {
            throw new FeatureEditPreconditionFailedException(objectId, MaskConflictFeature(current, precondition));
        }

        return current;
    }

    private async Task<Feature?> ReadFeatureForUpdateAsync(
        int layerId,
        long objectId,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());
        var sql = $@"
            SELECT objectid, {geometrySelect}, attributes
            FROM {_tableName}
            WHERE layer_id = $1 AND objectid = $2
            FOR UPDATE";

        await using (var command = new NpgsqlCommand(sql, connection) { Transaction = transaction })
        {
            ApplyCommandTimeout(command, _queryTimeoutSeconds);
            command.Parameters.AddWithValue(layerId);
            command.Parameters.AddWithValue(objectId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return ReadFeature(reader);
        }
    }

    private sealed record BatchUpdateExecution(
        RowSecurityContext Row, (SqlFragment? Filter, OwnerEditGuard? Owner) Policy,
        Dictionary<long, FeatureEditPrecondition>? Preconditions);

    private async Task<RowMutationResult<Feature>> ApplyBatchUpdateAsync(
        Feature feature, BatchUpdateExecution execution, CancellationToken cancellationToken)
    {
        var (row, policy, preconditions) = execution;
        FeatureEditPrecondition precondition = default;
        var hasPrecondition = preconditions?.TryGetValue(feature.Id, out precondition) == true;
        var updated = await RunRowMutationAtomicallyAsync(row.Connection, row.Transaction,
            async (connection, transaction, token) =>
            {
                var preparation = new RowMutationPreparation(row with { Connection = connection, Transaction = transaction },
                    hasPrecondition ? precondition : null, policy.Filter);
                var update = await PrepareCheckedUpdateAsync(feature, preparation, token).ConfigureAwait(false);
                var written = await UpdateCheckedAsync(row.Target.LayerId, update, policy.Filter,
                    connection, transaction, policy.Owner, token).ConfigureAwait(false);
                await TryWriteOutboxRowForBatchAsync(connection, transaction, written.Id, "update", written, token).ConfigureAwait(false);
                return written;
            }, cancellationToken,
            requireTransaction: hasPrecondition || feature.PreserveOmittedMaskedAttributes ||
                !feature.PreservedAttributeNames.IsDefaultOrEmpty || feature.PreserveOmittedGeometry || policy.Filter is not null).ConfigureAwait(false);
        if (hasPrecondition)
        {
            preconditions![updated.Value.Id] = precondition with
            {
                ExpectedStateToken = ComputeWrittenStateToken(updated.Value),
                ExpectedMaxGeneration = null
            };
        }
        return updated;
    }

    private async Task ReserveExpectedAbsenceKeyAsync(RowSecurityContext row, CancellationToken cancellationToken)
    {
        if (row.Transaction is null)
        {
            throw new InvalidOperationException("Edit preconditions require an active transaction.");
        }
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended($1::text || ':' || $2::text, 0))", row.Connection)
        {
            Transaction = row.Transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(row.Target.LayerId);
        command.Parameters.AddWithValue(row.Target.Row.ObjectId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> PrepareCheckedDeleteAsync(RowMutationPreparation preparation, CancellationToken cancellationToken)
    {
        var (row, precondition, rowPolicy) = preparation;
        if (precondition is { ExpectedRowAbsent: true })
        {
            await ReserveExpectedAbsenceKeyAsync(row, cancellationToken).ConfigureAwait(false);
            if (!await IsRowVisibleAndLockedAsync(new SqlFragment("TRUE", []), row, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        await EnsureExistingRowVisibleAsync(rowPolicy, row, cancellationToken).ConfigureAwait(false);
        if (!precondition.HasValue)
        {
            return true;
        }
        var current = await EnsurePreconditionSatisfiedAsync(row, precondition.Value, cancellationToken).ConfigureAwait(false);
        return current.HasValue;
    }

    private sealed record RowMutationPreparation(RowSecurityContext Row, FeatureEditPrecondition? Precondition, SqlFragment? RowPolicy);

    private async Task<Feature> PrepareCheckedUpdateAsync(
        Feature update, RowMutationPreparation preparation, CancellationToken cancellationToken)
    {
        var (row, precondition, rowPolicy) = preparation;
        await EnsureExistingRowVisibleAsync(rowPolicy, row, cancellationToken).ConfigureAwait(false);
        Feature? current = null;
        if (precondition.HasValue)
        {
            var targetRow = row with { Target = new(_tableName, row.Target.LayerId, (null, update.Id)) };
            current = await EnsurePreconditionSatisfiedAsync(targetRow, precondition.Value, cancellationToken).ConfigureAwait(false);
        }
        else if (update.PreserveOmittedMaskedAttributes || !update.PreservedAttributeNames.IsDefaultOrEmpty || update.PreserveOmittedGeometry)
        {
            current = await ReadFeatureForUpdateAsync(row.Target.LayerId, update.Id,
                row.Connection, row.Transaction!, cancellationToken).ConfigureAwait(false);
        }
        return current.HasValue ? KeepOmittedAttributes(update, current.Value) : update;
    }

    // Lists the stored attributes the update keeps. Their values stay in the database: a value read into
    // .NET and written back would round every number that Int64 and double cannot hold.
    internal static Feature KeepOmittedAttributes(Feature update, Feature current)
    {
        // A partial update that omitted geometry takes it from the row locked in this
        // transaction, not from the caller's earlier unlocked read.
        if (update.PreserveOmittedGeometry)
        {
            update = update with { Geometry = current.Geometry };
        }

        if (!update.PreserveOmittedMaskedAttributes && update.PreservedAttributeNames.IsDefaultOrEmpty)
        {
            return update;
        }

        var preserved = ToNameSet(update.PreservedAttributeNames);
        var supplied = update.Attributes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removals = ToNameSet(update.ExplicitAttributeRemovals);

        // Reads project the physical feature ID into attributes. It is not
        // an omitted JSON property to persist during a partial update.
        return update with
        {
            PreservedAttributeNames = [.. current.Attributes.Keys.Where(name =>
                !name.Equals("objectid", StringComparison.OrdinalIgnoreCase) && !supplied.Contains(name) &&
                (preserved.Contains(name) || (update.PreserveOmittedMaskedAttributes && !removals.Contains(name))))]
        };
    }

    private static HashSet<string> ToNameSet(ImmutableArray<string> names)
        => (names.IsDefault ? [] : names).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string KeptAttributesExpression(string storedAttributes, int namesParameter)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"COALESCE((SELECT jsonb_object_agg(kept.key, kept.value) FROM jsonb_each({storedAttributes}) AS kept(key, value) WHERE kept.key = ANY(${namesParameter})), '{{}}'::jsonb)");

    private static NpgsqlParameter KeptAttributeNames(Feature? update)
        => new()
        {
            Value = update is { PreservedAttributeNames: { IsDefault: false } names } ? names.ToArray() : Array.Empty<string>(),
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text
        };

    private async Task<FeatureEditResult> ApplyOrderedEditsAsync(
        int layerId,
        FeatureEditBatch editBatch,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Dictionary<long, FeatureEditPrecondition>? preconditions,
        bool manageTransaction,
        CancellationToken cancellationToken)
    {
        var createdIds = ImmutableArray.CreateBuilder<long>();
        var createResults = ImmutableArray.CreateBuilder<EditOperationResult>();
        var updateResults = ImmutableArray.CreateBuilder<EditOperationResult>();
        var deleteResults = ImmutableArray.CreateBuilder<EditOperationResult>();
        var operations = editBatch.Operations;

        for (var index = 0; index < operations.Length; index++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var operationSucceeded = await ApplyOrderedEditOperationAsync(
                    layerId,
                    operations[index],
                    connection,
                    transaction,
                    preconditions,
                    editBatch.RowSecurityWriteCheck,
                    createdIds,
                    createResults,
                    updateResults,
                    deleteResults,
                    editBatch.OwnerGuards,
                    cancellationToken).ConfigureAwait(false);

                if (!operationSucceeded && editBatch.RollbackOnFailure)
                {
                    if (manageTransaction && transaction != null)
                    {
                        await RollbackIfNeededAsync(transaction).ConfigureAwait(false);
                        DiscardPendingAttachmentBlobs(transaction);
                    }

                    return FeatureEditResult.Rollback(
                        createResults.ToImmutable(),
                        updateResults.ToImmutable(),
                        deleteResults.ToImmutable());
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // An open transaction, including ApplyEditsWithinTransactionAsync, still
                // rolls back. Autocommit keeps the rows already recorded.
                if (transaction != null)
                {
                    throw;
                }

                return CancelledAutocommitOrderedResult(
                    editBatch,
                    index,
                    createdIds.ToImmutable(),
                    createResults.ToImmutable(),
                    updateResults.ToImmutable(),
                    deleteResults.ToImmutable());
            }
        }

        var immutableCreatedIds = createdIds.ToImmutable();
        var immutableCreateResults = createResults.ToImmutable();
        var immutableUpdateResults = updateResults.ToImmutable();
        var immutableDeleteResults = deleteResults.ToImmutable();
        var orderedResult = FeatureEditResult.Success(
            immutableCreatedIds.Length,
            immutableUpdateResults.Count(static result => result.IsSuccess),
            immutableDeleteResults.Count(static result => result.IsSuccess),
            immutableCreatedIds,
            immutableCreateResults,
            immutableUpdateResults,
            immutableDeleteResults,
            wasRolledBack: false);
        if (manageTransaction && transaction != null)
        {
            return await CommitStagedResultAsync(connection, transaction, orderedResult, cancellationToken)
                .ConfigureAwait(false);
        }

        return orderedResult;
    }

    internal static FeatureEditResult CancelledAutocommitOrderedResult(
        FeatureEditBatch editBatch,
        int firstUnrecordedIndex,
        ImmutableArray<long> createdIds,
        ImmutableArray<EditOperationResult> createResults,
        ImmutableArray<EditOperationResult> updateResults,
        ImmutableArray<EditOperationResult> deleteResults)
    {
        const string message = "Edit cancelled.";
        var creates = createResults.IsDefault
            ? ImmutableArray.CreateBuilder<EditOperationResult>()
            : createResults.ToBuilder();
        var updates = updateResults.IsDefault
            ? ImmutableArray.CreateBuilder<EditOperationResult>()
            : updateResults.ToBuilder();
        var deletes = deleteResults.IsDefault
            ? ImmutableArray.CreateBuilder<EditOperationResult>()
            : deleteResults.ToBuilder();

        var start = Math.Max(0, firstUnrecordedIndex);
        for (var index = start; index < editBatch.Operations.Length; index++)
        {
            var operation = editBatch.Operations[index];
            switch (operation.Kind)
            {
                case FeatureEditOperationKind.Create:
                    creates.Add(EditOperationResult.FailureWithUnknownCommitOutcome(message));
                    break;
                case FeatureEditOperationKind.Update:
                    updates.Add(EditOperationResult.FailureWithUnknownCommitOutcome(
                        message,
                        objectId: operation.Feature?.Id));
                    break;
                case FeatureEditOperationKind.Delete:
                    deletes.Add(EditOperationResult.FailureWithUnknownCommitOutcome(
                        message,
                        objectId: operation.ObjectId));
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported ordered edit operation kind '{operation.Kind}'.");
            }
        }

        var createArray = creates.ToImmutable();
        var updateArray = updates.ToImmutable();
        var deleteArray = deletes.ToImmutable();
        return FeatureEditResult.Success(
            createArray.Count(static result => result.IsSuccess),
            updateArray.Count(static result => result.IsSuccess),
            deleteArray.Count(static result => result.IsSuccess),
            createdIds.IsDefault ? ImmutableArray<long>.Empty : createdIds,
            createArray,
            updateArray,
            deleteArray,
            wasRolledBack: false);
    }

    private async Task<FeatureEditResult> ApplyEditsWithinTransactionAsync(
        int layerId,
        FeatureEditBatch editBatch,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (editBatch.VersionContext is { IsDefault: false })
        {
            throw new NotSupportedException("Cross-layer transactions do not support branch-versioned edits.");
        }

        // The caller's transaction may already read from an older snapshot than the search needs.
        if (editBatch.ExpectsAbsence)
        {
            throw new NotSupportedException("A caller's transaction cannot check for rows expected to be absent.");
        }

        // Ordered batches keep request sequence. Unordered creates, updates, and deletes use the
        // same processors as a committing ApplyEditsAsync, but this caller owns the transaction:
        // a later batch can still roll the earlier ones back.
        if (!editBatch.Operations.IsDefaultOrEmpty)
        {
            return await ApplyOrderedEditsAsync(
                layerId,
                editBatch,
                connection,
                transaction,
                BuildPreconditionMap(editBatch),
                manageTransaction: false,
                cancellationToken).ConfigureAwait(false);
        }

        return await ApplyUnorderedEditsWithinCallerTransactionAsync(
            layerId,
            editBatch,
            connection,
            transaction,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<FeatureEditResult> ApplyUnorderedEditsWithinCallerTransactionAsync(
        int layerId,
        FeatureEditBatch editBatch,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var preconditions = BuildPreconditionMap(editBatch);
        var (createdIds, createResults) = await ProcessCreatesWithResultsAsync(
            layerId,
            editBatch.Creates,
            connection,
            transaction,
            editBatch.RowSecurityWriteCheck,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var (updatedCount, updateResults) = await ProcessUpdatesWithResultsAsync(
            layerId,
            editBatch.Updates,
            connection,
            transaction,
            preconditions,
            editBatch.RowSecurityWriteCheck,
            editBatch.OwnerGuards,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var (deletedCount, deleteResults) = await ProcessDeletesWithResultsAsync(
            new(editBatch.Deletes, (layerId, editBatch.RowSecurityWriteCheck), editBatch.OwnerGuards),
            new(connection, transaction, preconditions),
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var hasErrors = System.Linq.Enumerable.Any(createResults, static result => !result.IsSuccess) ||
                        System.Linq.Enumerable.Any(updateResults, static result => !result.IsSuccess) ||
                        System.Linq.Enumerable.Any(deleteResults, static result => !result.IsSuccess);
        if (hasErrors && editBatch.RollbackOnFailure)
        {
            return FeatureEditResult.Rollback(createResults, updateResults, deleteResults);
        }

        return hasErrors
            ? FeatureEditResult.Success(
                System.Linq.Enumerable.Count(createResults, static result => result.IsSuccess),
                System.Linq.Enumerable.Count(updateResults, static result => result.IsSuccess),
                System.Linq.Enumerable.Count(deleteResults, static result => result.IsSuccess),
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
    }

    private sealed class PostgresFeatureWriterTransaction(
        FeatureDataAccess owner,
        DbConnection connection,
        NpgsqlTransaction transaction) : IFeatureWriterTransaction
    {
        private readonly FeatureDataAccess _owner = owner;
        private readonly DbConnection _connectionLease = connection;
        private readonly NpgsqlConnection _connection = connection.RequireNpgsqlConnection();
        private readonly NpgsqlTransaction _transaction = transaction;
        private bool _completed;
        private bool _disposed;

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            EnsureActive();

            return _owner.ApplyEditsWithinTransactionAsync(
                layerId,
                editBatch,
                _connection,
                _transaction,
                cancellationToken);
        }

        // Serializable can fail for unrelated scopes; only snapshot conflicts on the same receipt
        // may be classified as an existing winner by the shared receipt writer.
        public bool SupportsDurableReceipts =>
            _transaction.IsolationLevel is IsolationLevel.ReadCommitted or IsolationLevel.RepeatableRead;

        public async Task<FeatureWriterTransactionCommitOutcome> CommitAsync(
            FeatureWriterTransactionReceipt receipt,
            CancellationToken cancellationToken = default)
        {
            EnsureActive();
            if (!SupportsDurableReceipts)
            {
                throw new NotSupportedException("Durable transaction receipts require read committed or repeatable read isolation.");
            }

            PostgresGrpcApplyEditsReceipt.ValidatePayload(receipt.Scope, receipt.Payload);
            if (receipt.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                throw new ArgumentException("The transaction receipt must expire in the future.", nameof(receipt));
            }

            var inserted = await PostgresGrpcApplyEditsReceipt.TryWriteAsync(
                _connection, _transaction, _owner._grpcEditReceiptTable,
                receipt.Scope, receipt.Payload, receipt.ExpiresAt.ToUniversalTime(),
                _owner._queryTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            if (!inserted)
            {
                await RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return FeatureWriterTransactionCommitOutcome.SupersededByExistingReceipt;
            }

            return await CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        private void EnsureActive()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed)
            {
                throw new InvalidOperationException("The feature writer transaction has already completed.");
            }
        }

        public async Task<FeatureWriterTransactionCommitOutcome> CommitAsync(
            CancellationToken cancellationToken = default)
        {
            EnsureActive();

            try
            {
                await CommitEditTransactionAsync(_transaction, cancellationToken).ConfigureAwait(false);
                _completed = true;
                await _owner.FlushPendingAttachmentBlobsAsync(_transaction).ConfigureAwait(false);
                return FeatureWriterTransactionCommitOutcome.Committed;
            }
            catch (FeatureEditCommitOutcomeUnknownException)
            {
                // COMMIT may already be durable. Do not let disposal attempt a rollback and
                // mask the explicit unknown outcome (or imply that the writes were undone).
                // Do not delete blobs: a rolled-back commit would still reference them.
                _completed = true;
                _owner.DiscardPendingAttachmentBlobs(_transaction);
                return FeatureWriterTransactionCommitOutcome.Unknown;
            }
        }

        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed)
            {
                return;
            }

            _owner.DiscardPendingAttachmentBlobs(_transaction);
            await _transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            _completed = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (!_completed)
                {
                    await RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                _disposed = true;
                await _transaction.DisposeAsync().ConfigureAwait(false);
                await _connectionLease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ApplyOrderedEditOperationAsync(
        int layerId,
        FeatureEditOperation operation,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Dictionary<long, FeatureEditPrecondition>? preconditions,
        SqlFragment? writeCheck,
        ImmutableArray<long>.Builder createdIds,
        ImmutableArray<EditOperationResult>.Builder createResults,
        ImmutableArray<EditOperationResult>.Builder updateResults,
        ImmutableArray<EditOperationResult>.Builder deleteResults,
        ImmutableArray<OwnerEditGuard> ownerGuards,
        CancellationToken cancellationToken)
    {
        switch (operation.Kind)
        {
            case FeatureEditOperationKind.Create:
                {
                    var feature = operation.Feature
                        ?? throw new InvalidOperationException("Ordered create operation is missing the feature payload.");

                    // Advance per-operation outbox metadata once per attempt so a failed
                    // mutation consumes its queued row context even if the EntryFactory is
                    // never reached. Without this, the next successful row of the same kind
                    // would inherit the failed row's GeometryChanged / requestId.
                    FeatureMutationOutboxScope.Current?.BeginRowAttempt?.Invoke("create");
                    try
                    {
                        var created = await RunRowMutationAtomicallyAsync(
                            connection,
                            transaction,
                            async (conn, tx, ct) =>
                            {
                                var c = await CreateCheckedAsync(layerId, feature, writeCheck, conn, tx, ct).ConfigureAwait(false);
                                await TryWriteOutboxRowForBatchAsync(conn, tx, c.Id, "create", c, ct).ConfigureAwait(false);
                                return c;
                            },
                            cancellationToken,
                            requireTransaction: writeCheck is not null).ConfigureAwait(false);
                        createdIds.Add(created.Value.Id);
                        var createdResult = EditOperationResult.Success(
                            created.Value.Id,
                            feature.Attributes.GetValueOrDefault("globalId")?.ToString());
                        createResults.Add(createdResult with { OperationEvidence = created.Evidence });
                        return true;
                    }
                    // Intentionally broad: per-operation failure in an ordered batch; sanitize via
                    // GetSafeEditOperationError (avoids leaking SQL/provider internals) and let the
                    // rest of the batch continue.
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        createResults.Add(CreateFailedOperationResult(ex, "Create"));
                        return false;
                    }
                }

            case FeatureEditOperationKind.Update:
                {
                    var feature = operation.Feature
                        ?? throw new InvalidOperationException("Ordered update operation is missing the feature payload.");

                    FeatureMutationOutboxScope.Current?.BeginRowAttempt?.Invoke("update");
                    try
                    {
                        var updated = await ApplyBatchUpdateAsync(feature,
                            new(new(connection, transaction, new(_tableName, layerId, (null, feature.Id))),
                                (writeCheck, OwnerEditGuard.Find(ownerGuards, feature.Id)), preconditions), cancellationToken).ConfigureAwait(false);
                        var updatedResult = EditOperationResult.Success(
                            updated.Value.Id,
                            feature.Attributes.GetValueOrDefault("globalId")?.ToString());
                        updateResults.Add(updatedResult with { OperationEvidence = updated.Evidence });
                        return true;
                    }
                    catch (FeatureEditPreconditionFailedException ex)
                    {
                        updateResults.Add(EditOperationResult.PreconditionFailed(feature.Id) with { PreconditionFailureFeature = ex.CurrentFeature });
                        return false;
                    }
                    // Intentionally broad: per-operation failure in an ordered batch; sanitize via
                    // GetSafeEditOperationError and let the rest of the batch continue.
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        updateResults.Add(CreateFailedOperationResult(ex, "Update", feature.Id));
                        return false;
                    }
                }

            case FeatureEditOperationKind.Delete:
                {
                    var objectId = operation.ObjectId
                        ?? throw new InvalidOperationException("Ordered delete operation is missing the target object ID.");

                    FeatureEditPrecondition precondition = default;
                    var hasPrecondition = preconditions?.TryGetValue(objectId, out precondition) == true;

                    FeatureMutationOutboxScope.Current?.BeginRowAttempt?.Invoke("delete");
                    try
                    {
                        var deleted = await RunRowMutationAtomicallyAsync(
                            connection,
                            transaction,
                            async (conn, tx, ct) =>
                            {
                                var preparation = new RowMutationPreparation(
                                    new RowSecurityContext(conn, tx, new(_tableName, layerId, (null, objectId))),
                                    hasPrecondition ? precondition : null, writeCheck);
                                if (!await PrepareCheckedDeleteAsync(preparation, ct).ConfigureAwait(false))
                                {
                                    return new DeleteOutcome(Deleted: true, Snapshot: null);
                                }

                                var d = await DeleteWithConnectionAsync(
                                    layerId, objectId, conn, tx, OwnerEditGuard.Find(ownerGuards, objectId), ct).ConfigureAwait(false);
                                if (d.Deleted)
                                {
                                    await TryWriteOutboxRowForBatchAsync(conn, tx, objectId, "delete", d.Snapshot, ct).ConfigureAwait(false);
                                    d = await CaptureDeletedAttachmentsAsync(layerId, objectId, conn, tx, transaction, d, ct).ConfigureAwait(false);
                                }
                                return d;
                            },
                            cancellationToken,
                            requireTransaction: hasPrecondition || writeCheck is not null || _attachmentCleanup is not null).ConfigureAwait(false);
                        if (deleted.Value.Deleted)
                        {
                            if (transaction is null)
                            {
                                await ReleaseCommittedAttachmentBlobsAsync(deleted.Value.AttachmentBlobs).ConfigureAwait(false);
                            }

                            deleteResults.Add(EditOperationResult.Success(objectId) with { OperationEvidence = deleted.Evidence });
                            return true;
                        }

                        deleteResults.Add(EditOperationResult.Failure($"Feature {objectId} not found", objectId: objectId));
                        return false;
                    }
                    catch (FeatureEditPreconditionFailedException ex)
                    {
                        deleteResults.Add(EditOperationResult.PreconditionFailed(objectId) with { PreconditionFailureFeature = ex.CurrentFeature });
                        return false;
                    }
                    // Intentionally broad: per-operation failure in an ordered batch; sanitize via
                    // GetSafeEditOperationError and let the rest of the batch continue.
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        deleteResults.Add(CreateFailedOperationResult(ex, "Delete", objectId));
                        return false;
                    }
                }

            default:
                throw new InvalidOperationException($"Unsupported ordered edit operation kind '{operation.Kind}'.");
        }
    }

    private static (
        ImmutableArray<EditOperationResult> createResults,
        ImmutableArray<EditOperationResult> updateResults,
        ImmutableArray<EditOperationResult> deleteResults) CreateFailedOperationResults(
        FeatureEditBatch editBatch,
        string errorMessage,
        bool commitOutcomeUnknown = false)
    {
        if (!editBatch.Operations.IsDefaultOrEmpty)
        {
            var createResults = ImmutableArray.CreateBuilder<EditOperationResult>();
            var updateResults = ImmutableArray.CreateBuilder<EditOperationResult>();
            var deleteResults = ImmutableArray.CreateBuilder<EditOperationResult>();

            foreach (var operation in editBatch.Operations)
            {
                switch (operation.Kind)
                {
                    case FeatureEditOperationKind.Create:
                        createResults.Add(CreateFailedOperationResult(
                            errorMessage,
                            objectId: null,
                            commitOutcomeUnknown: commitOutcomeUnknown));
                        break;
                    case FeatureEditOperationKind.Update:
                        updateResults.Add(CreateFailedOperationResult(
                            errorMessage,
                            operation.Feature?.Id,
                            commitOutcomeUnknown));
                        break;
                    case FeatureEditOperationKind.Delete:
                        deleteResults.Add(CreateFailedOperationResult(
                            errorMessage,
                            operation.ObjectId,
                            commitOutcomeUnknown));
                        break;
                }
            }

            return (
                createResults.ToImmutable(),
                updateResults.ToImmutable(),
                deleteResults.ToImmutable());
        }

        return (
            System.Linq.Enumerable.Select(editBatch.Creates, _ => CreateFailedOperationResult(
                errorMessage,
                objectId: null,
                commitOutcomeUnknown: commitOutcomeUnknown)).ToImmutableArray(),
            System.Linq.Enumerable.Select(editBatch.Updates, feature => CreateFailedOperationResult(errorMessage, feature.Id, commitOutcomeUnknown)).ToImmutableArray(),
            System.Linq.Enumerable.Select(editBatch.Deletes, id => CreateFailedOperationResult(errorMessage, id, commitOutcomeUnknown)).ToImmutableArray());
    }

    private static EditOperationResult CreateFailedOperationResult(
        string errorMessage,
        long? objectId,
        bool commitOutcomeUnknown)
        => commitOutcomeUnknown
            ? EditOperationResult.FailureWithUnknownCommitOutcome(errorMessage, objectId: objectId)
            : EditOperationResult.Failure(errorMessage, objectId: objectId);

    private sealed class PendingGrpcEditReceipt
    {
        public required FeatureEditIdempotencyReceipt Receipt { get; init; }

        public bool Durable { get; set; }

        public bool Superseded { get; set; }
    }

    internal readonly record struct StagedEditCommit(bool ReceiptDurable, bool SupersededByExistingReceipt);

    internal static async Task<StagedEditCommit> CommitStagedEditAsync(
        DbTransaction transaction,
        FeatureEditResult result,
        FeatureEditIdempotencyReceipt? receipt,
        Func<DbTransaction, string, ReadOnlyMemory<byte>, DateTimeOffset, CancellationToken, Task<bool>> writeReceipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(writeReceipt);

        var written = false;
        if (receipt is { } claim && (!claim.OnlyWhenRowsCommitted || HasWrittenRows(result)))
        {
            if (result.WasRolledBack)
            {
                throw new InvalidOperationException("A rolled-back edit cannot commit an idempotency receipt.");
            }

            if (string.IsNullOrWhiteSpace(claim.Scope) || claim.Scope.Length > PostgresGrpcApplyEditsReceipt.MaxScopeLength)
            {
                throw new ArgumentException(
                    $"Idempotency receipt scope must be 1 to {PostgresGrpcApplyEditsReceipt.MaxScopeLength} characters.",
                    nameof(receipt));
            }

            if (claim.Payload is null)
            {
                throw new ArgumentException("Idempotency receipt payload factory is required.", nameof(receipt));
            }

            var payload = claim.Payload(result);
            if (payload.Length == 0 || payload.Length > PostgresGrpcApplyEditsReceipt.MaxReceiptBytes)
            {
                throw new ArgumentException(
                    $"Idempotency receipt payload must be between 1 byte and {PostgresGrpcApplyEditsReceipt.MaxReceiptBytes} bytes.",
                    nameof(receipt));
            }

            var inserted = await writeReceipt(transaction, claim.Scope, payload, claim.ExpiresAt, cancellationToken)
                .ConfigureAwait(false);
            if (!inserted)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new StagedEditCommit(ReceiptDurable: false, SupersededByExistingReceipt: true);
            }

            written = true;
        }

        await CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        return new StagedEditCommit(written, SupersededByExistingReceipt: false);
    }

    private static bool HasWrittenRows(FeatureEditResult result)
        => result.CreatedCount + result.UpdatedCount + result.DeletedCount > 0;

    private async Task<FeatureEditResult> CommitStagedResultAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FeatureEditResult result,
        CancellationToken cancellationToken)
    {
        var pending = PendingGrpcReceipt.Value;
        var staged = await CommitStagedEditAsync(
            transaction,
            result,
            pending?.Receipt,
            (editTransaction, scope, payload, expiresAt, token) =>
            {
                if (!ReferenceEquals(editTransaction, transaction))
                {
                    throw new InvalidOperationException("The idempotency receipt must use the edit transaction.");
                }

                return PostgresGrpcApplyEditsReceipt.TryWriteWithEvidenceAsync(
                    new PostgresGrpcApplyEditsReceipt.EvidenceContext
                    {
                        Connection = connection,
                        Transaction = transaction,
                        Table = _grpcEditReceiptTable,
                        TimeoutSeconds = _queryTimeoutSeconds
                    },
                    new PostgresGrpcApplyEditsReceipt.EvidencePublication
                    {
                        Scope = scope,
                        Payload = payload,
                        Result = result,
                        ExpiresAt = expiresAt
                    }, token);
            },
            cancellationToken).ConfigureAwait(false);

        if (pending is not null)
        {
            pending.Durable = staged.ReceiptDurable;
            pending.Superseded = staged.SupersededByExistingReceipt;
        }

        if (staged.SupersededByExistingReceipt)
        {
            // The receipt conflict rolled the edit back, including attachment rows.
            DiscardPendingAttachmentBlobs(transaction);
            return FeatureEditResult.Rollback();
        }

        await FlushPendingAttachmentBlobsAsync(transaction).ConfigureAwait(false);
        return result;
    }

    internal static async Task CommitEditTransactionAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        // Do not start COMMIT after caller cancellation, and never pass a live token once it does
        // start. A non-terminal ERROR response outside the connection and operator-intervention
        // classes proves PostgreSQL rejected the commit. FATAL/PANIC responses and connection-class
        // errors can instead arrive while the server or connection is terminating, after the commit
        // became durable but before its acknowledgement reached the client.
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsConfirmedCommitRejection(ex))
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new FeatureEditCommitOutcomeUnknownException(ex);
        }
    }

    private static bool IsConfirmedCommitRejection(PostgresException exception)
        => string.Equals(exception.InvariantSeverity, "ERROR", StringComparison.Ordinal) &&
            !string.Equals(exception.SqlState, PostgresErrorCodes.StatementCompletionUnknown, StringComparison.Ordinal) &&
            !exception.SqlState.StartsWith("08", StringComparison.Ordinal) &&
            !exception.SqlState.StartsWith("57", StringComparison.Ordinal);

    private static async Task RollbackIfNeededAsync(NpgsqlTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("has completed", StringComparison.Ordinal))
        {
            // The provider has already completed the transaction, so there is nothing left to
            // roll back. Commit-time callers retain their separate unknown-outcome classification.
        }
    }

    private async Task<Feature> CreateWithConnectionAsync(
        int layerId,
        Feature feature,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var layerSrid = await _cacheManager.GetLayerSridAsync(layerId, cancellationToken).ConfigureAwait(false);
        ValidateGeometrySrid(feature.Geometry, layerSrid);
        var geometryValueExpression = _geometryProcessor.GetGeometryWriteExpression(geometryStorageType, "$2", layerSrid);

        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());
        var (idColumn, idValue) = feature.CreateUnderOwnId ? (", objectid", ", $4") : (string.Empty, string.Empty);
        var sql = $@"
            WITH inserted AS (
                INSERT INTO {_tableName} (layer_id, geometry, attributes{idColumn})
                VALUES ($1, {geometryValueExpression}, $3{idValue})
                RETURNING objectid, {geometrySelect}, attributes
            )
            SELECT objectid, geometry, attributes,
                   pg_advisory_xact_lock(
                       hashtextextended($1::text || ':' || objectid::text, 0)) AS feature_lock
            FROM inserted";

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        var geometryParam = new NpgsqlParameter
        {
            Value = feature.Geometry ?? (object)DBNull.Value,
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea
        };
        command.Parameters.Add(geometryParam);

        // Serialize to JSON string and pass as JSONB parameter (AOT-compatible with source generators)
        var attributesDictionary = feature.Attributes.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        var attributesJson = SerializeToJsonString(attributesDictionary);
        var attributesParam = new NpgsqlParameter { Value = attributesJson, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb };
        command.Parameters.Add(attributesParam);
        if (feature.CreateUnderOwnId)
        {
            command.Parameters.AddWithValue(feature.Id);
        }

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Failed to create feature: no result returned");
            }

            return ReadFeature(reader, _writtenRow);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ResourceConflictException("Feature creation conflicted with existing data.", ex);
        }
        catch (PostgresException ex) when (IsGeometryNotNullViolation(ex))
        {
            // A null-geometry create against a non-nullable geometry column surfaces as
            // a clean validation error rather than a raw provider constraint violation.
            // This maps only the database's own decision (the NOT NULL constraint
            // actually fired), so nullable geometry columns still accept valid
            // attribute-only creates with no client-side gate.
            throw new GeometryRequiredForCreateException(ex);
        }
    }

    private static string? OwnerMatchExpression(OwnerEditGuard? guard, string attributesSql, int fieldParameter, int valueParameter)
    {
        if (guard is null)
        {
            return null;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"lower(coalesce((SELECT owner_attr.value FROM jsonb_each_text({attributesSql}) AS owner_attr(key, value) WHERE lower(owner_attr.key) = lower(${fieldParameter}) LIMIT 1), '')) = lower(${valueParameter})");
    }

    private static void AddOwnerGuardParameters(NpgsqlCommand command, OwnerEditGuard? guard)
    {
        if (guard is null)
        {
            return;
        }

        command.Parameters.AddWithValue(guard.Value.Field);
        command.Parameters.AddWithValue(guard.Value.Expected);
    }

    private async Task<Feature> UpdateWithConnectionAsync(
        int layerId,
        Feature feature,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        OwnerEditGuard? ownerGuard,
        CancellationToken cancellationToken)
    {
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var layerSrid = await _cacheManager.GetLayerSridAsync(layerId, cancellationToken).ConfigureAwait(false);
        ValidateGeometrySrid(feature.Geometry, layerSrid);
        var geometryValueExpression = _geometryProcessor.GetGeometryWriteExpression(geometryStorageType, "$3", layerSrid);
        if (geometryStorageType == GeometryStorageType.Geometry && !layerSrid.HasValue)
        {
            // ST_AsBinary omits the SRID from a pre-read geometry. When an update reuses that
            // geometry, retain the stored row's SRID instead of writing SRID 0; expression indexes
            // may evaluate ST_Transform as part of the UPDATE even though the geometry is unchanged.
            const string inputGeometry = "ST_GeomFromEWKB($3)";
            geometryValueExpression = $"ST_SetSRID({inputGeometry}, COALESCE(NULLIF(ST_SRID({inputGeometry}), 0), NULLIF(ST_SRID(geometry), 0), 0))";
        }

        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());
        var ownerMatch = OwnerMatchExpression(ownerGuard, "attributes", 6, 7);
        var ownerClause = ownerMatch is null ? string.Empty : " AND " + ownerMatch;
        var sql = $@"
            UPDATE {_tableName}
            SET geometry = {geometryValueExpression}, attributes = {KeptAttributesExpression("attributes", 5)} || $4
            WHERE layer_id = $1 AND objectid = $2{ownerClause}
            RETURNING objectid, {geometrySelect}, attributes";

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(feature.Id);
        var geometryParam = new NpgsqlParameter
        {
            Value = feature.Geometry ?? (object)DBNull.Value,
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea
        };
        command.Parameters.Add(geometryParam);

        var attributesDictionary = feature.Attributes.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        var attributesJson = SerializeToJsonString(attributesDictionary);
        var attributesParam = new NpgsqlParameter { Value = attributesJson, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb };
        command.Parameters.Add(attributesParam);
        command.Parameters.Add(KeptAttributeNames(feature));
        AddOwnerGuardParameters(command, ownerGuard);

        return await ExecuteUpdateCommandAsync(
                command,
                new UpdateCommandTarget { LayerId = layerId, FeatureId = feature.Id },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private readonly struct UpdateCommandTarget
    {
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
    }

    private async Task<Feature> ExecuteUpdateCommandAsync(
        NpgsqlCommand command,
        UpdateCommandTarget target,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new ResourceNotFoundException($"Feature with ID {target.FeatureId} not found in layer {target.LayerId}");
            }

            return ReadFeature(reader, _writtenRow);
        }
        catch (PostgresException ex) when (IsGeometryNotNullViolation(ex))
        {
            // A null-geometry update against a non-nullable geometry column surfaces as
            // a clean validation error rather than a raw provider constraint violation.
            // This maps only the database's own decision (the NOT NULL constraint
            // actually fired), so nullable geometry columns can still clear geometry.
            throw new GeometryRequiredForUpdateException(ex);
        }
    }

    private async Task<DeleteOutcome> DeleteWithConnectionAsync(
        int layerId,
        long featureId,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        OwnerEditGuard? ownerGuard,
        CancellationToken cancellationToken)
    {
        // When an outbox scope is active we use DELETE ... RETURNING to capture
        // the pre-delete snapshot inside the same statement so the dispatcher can
        // emit a delete event whose payload reflects the row that actually existed.
        // This avoids a second round-trip and removes the TOCTOU window where a
        // concurrent vacuum or a follow-up delete could erase the snapshot.
        // TryUseTransactionalOutbox throws when scope is active but the repository is
        // missing so the wiring error surfaces here instead of silently downgrading to
        // a no-snapshot DELETE that would still skip the outbox row.
        var captureSnapshot = TryUseTransactionalOutbox(out _);

        if (captureSnapshot)
        {
            var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
            var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());
            var ownerMatch = OwnerMatchExpression(ownerGuard, "attributes", 3, 4);
            var ownerClause = ownerMatch is null ? string.Empty : " AND " + ownerMatch;
            var sqlReturning = $@"
                DELETE FROM {_tableName}
                WHERE layer_id = $1 AND objectid = $2{ownerClause}
                RETURNING objectid, {geometrySelect}, attributes";

            await using var commandReturning = new NpgsqlCommand(sqlReturning, connection)
            {
                Transaction = transaction
            };
            ApplyCommandTimeout(commandReturning, _queryTimeoutSeconds);
            commandReturning.Parameters.AddWithValue(layerId);
            commandReturning.Parameters.AddWithValue(featureId);
            AddOwnerGuardParameters(commandReturning, ownerGuard);

            await using var reader = await commandReturning.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new DeleteOutcome(false, null);
            }

            var snapshot = ReadFeature(reader, _writtenRow);
            return new DeleteOutcome(true, snapshot);
        }

        var deleteOwnerMatch = OwnerMatchExpression(ownerGuard, "attributes", 3, 4);
        var deleteOwnerClause = deleteOwnerMatch is null ? string.Empty : " AND " + deleteOwnerMatch;
        var sql = $@"
            DELETE FROM {_tableName}
            WHERE layer_id = $1 AND objectid = $2{deleteOwnerClause}";

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(featureId);
        AddOwnerGuardParameters(command, ownerGuard);

        var rowsAffected = await command.ExecuteNonQueryAsync(cancellationToken);
        return new DeleteOutcome(rowsAffected > 0, null);
    }

    private readonly record struct DeleteOutcome(
        bool Deleted,
        Feature? Snapshot,
        IReadOnlyList<DeletedAttachmentBlob>? AttachmentBlobs = null);

    private async Task<DeleteOutcome> CaptureDeletedAttachmentsAsync(
        int layerId,
        long featureId,
        NpgsqlConnection connection,
        NpgsqlTransaction? statementTransaction,
        NpgsqlTransaction? batchTransaction,
        DeleteOutcome deleted,
        CancellationToken cancellationToken)
    {
        if (!deleted.Deleted || _attachmentCleanup is null)
        {
            return deleted;
        }

        var blobs = await _attachmentCleanup.DeleteRowsAsync(
            connection,
            statementTransaction,
            layerId,
            featureId,
            cancellationToken).ConfigureAwait(false);
        if (batchTransaction is not null)
        {
            StageAttachmentBlobs(batchTransaction, blobs);
            return deleted;
        }

        return blobs.Count == 0 ? deleted : deleted with { AttachmentBlobs = blobs };
    }

    internal void StageAttachmentBlobs(NpgsqlTransaction batchTransaction, IReadOnlyList<DeletedAttachmentBlob> blobs)
    {
        if (blobs.Count == 0)
        {
            return;
        }

        if (_attachmentBlobTransaction is not null && !ReferenceEquals(_attachmentBlobTransaction, batchTransaction))
        {
            throw new InvalidOperationException(
                "Attachment cleanup is already staged for a different edit transaction.");
        }

        _attachmentBlobTransaction = batchTransaction;
        _pendingAttachmentBlobs.Hold(blobs, batchTransactionOpen: true);
    }

    private Task ReleaseCommittedAttachmentBlobsAsync(IReadOnlyList<DeletedAttachmentBlob>? blobs)
    {
        if (blobs is not { Count: > 0 } || _attachmentCleanup is null)
        {
            return Task.CompletedTask;
        }

        // The feature row and attachment rows are already durable. Blob failure is an orphan,
        // not an edit failure, and must not replace a partial autocommit receipt.
        return _attachmentCleanup.DeleteBlobsAsync(blobs, CancellationToken.None);
    }

    private Task FlushPendingAttachmentBlobsAsync(NpgsqlTransaction transaction)
    {
        if (!ReferenceEquals(_attachmentBlobTransaction, transaction))
        {
            return Task.CompletedTask;
        }

        _attachmentBlobTransaction = null;
        return ReleaseCommittedAttachmentBlobsAsync(_pendingAttachmentBlobs.TakeForConfirmedCommit());
    }

    private void DiscardPendingAttachmentBlobs(NpgsqlTransaction transaction)
    {
        if (!ReferenceEquals(_attachmentBlobTransaction, transaction))
        {
            return;
        }

        _attachmentBlobTransaction = null;
        _pendingAttachmentBlobs.Discard();
    }

    private async Task CommitAndReleaseAttachmentBlobsAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var committed = false;
        try
        {
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                DiscardPendingAttachmentBlobs(transaction);
            }
        }

        await FlushPendingAttachmentBlobsAsync(transaction).ConfigureAwait(false);
    }

    private static void ValidateGeometrySrid(byte[]? geometry, int? layerSrid)
    {
        if (geometry == null || geometry.Length == 0 || !layerSrid.HasValue || layerSrid.Value <= 0)
        {
            return;
        }

        var srid = GetGeometrySrid(geometry);
        if (!srid.HasValue || srid.Value == 0)
        {
            return;
        }

        if (srid.Value != layerSrid.Value)
        {
            throw new ArgumentException(
                $"Geometry SRID {srid.Value} does not match layer SRID {layerSrid.Value}.");
        }
    }

    private static int? GetGeometrySrid(byte[] geometry)
    {
        try
        {
            var reader = new WKBReader();
            var parsed = reader.Read(geometry);
            return parsed.SRID > 0 ? parsed.SRID : 0;
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            throw new ArgumentException("Invalid geometry WKB.", ex);
        }
    }

    private async Task<(ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results)> ProcessCreatesWithResultsAsync(
        int layerId,
        ImmutableArray<Feature> features,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        SqlFragment? writeCheck,
        CancellationToken cancellationToken)
    {
        if (features.Length == 0)
        {
            return (ImmutableArray<long>.Empty, ImmutableArray<EditOperationResult>.Empty);
        }

        // When an outbox scope is active we serialize creates so the per-row snapshot
        // returned by CreateWithConnectionAsync can drive the outbox factory. The fast
        // bulk INSERT path returns ids only and would force a second projection just to
        // satisfy the outbox payload â€” single-row inserts give us the snapshot directly
        // and remain inside the same connection/transaction so atomicity is preserved.
        // TryUseTransactionalOutbox throws when scope is active but the repository is
        // missing so the wiring error surfaces here instead of silently picking the bulk
        // path that would skip the outbox writes.
        var outboxActive = TryUseTransactionalOutbox(out _);

        // Replica uploads also require the row transaction so provenance is stamped atomically.
        // A row-level security write check does too: each row is re-selected with the
        // caller's predicate and rolled back when it falls outside it, which the autocommit
        // bulk INSERT cannot do. Creates carrying explicit object IDs (CreateUnderOwnId) also
        // stay on the single-row path because CreateBatchWithConnectionAsync omits objectid.
        if (transaction == null
            && features.Length > 1
            && !outboxActive
            && !FeatureOperationEvidenceScope.IsActive
            && ReplicaUploadOriginScope.Current is null
            && writeCheck is null
            && !features.Any(static feature => feature.CreateUnderOwnId))
        {
            return await ExecuteAdaptiveNonTransactionalCreateBatchAsync(
                features,
                (batch, ct) => CreateBatchWithConnectionAsync(layerId, batch, connection, transaction, ct),
                async (feature, ct) =>
                {
                    try
                    {
                        var created = await CreateWithConnectionAsync(layerId, feature, connection, transaction, ct).ConfigureAwait(false);
                        return (
                            created.Id,
                            EditOperationResult.Success(
                                created.Id,
                                feature.Attributes.GetValueOrDefault("globalId")?.ToString()));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // Let the adaptive splitter keep the committed prefix and stop.
                        throw;
                    }
                    // Intentionally broad: per-feature failure in an adaptive batch; sanitize via
                    // GetSafeEditOperationError and let the remaining features in the batch continue.
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        return (null, CreateFailedOperationResult(ex, "Create"));
                    }
                },
                (feature, createdId) => EditOperationResult.Success(
                    createdId,
                    feature.Attributes.GetValueOrDefault("globalId")?.ToString()),
                cancellationToken).ConfigureAwait(false);
        }

        var createdIds = new List<long>();
        var results = new List<EditOperationResult>();

        foreach (var feature in features)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (transaction != null)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                return (createdIds.ToImmutableArray(), results.ToImmutableArray());
            }

            // Advance per-operation outbox metadata once per attempt; a failed mutation
            // must consume its slot so the next successful row of the same kind picks
            // up its own GeometryChanged / requestId, not the failed row's.
            FeatureMutationOutboxScope.Current?.BeginRowAttempt?.Invoke("create");
            try
            {
                var created = await RunRowMutationAtomicallyAsync(
                    connection,
                    transaction,
                    async (conn, tx, ct) =>
                    {
                        var c = await CreateCheckedAsync(layerId, feature, writeCheck, conn, tx, ct).ConfigureAwait(false);
                        await TryWriteOutboxRowForBatchAsync(conn, tx, c.Id, "create", c, ct).ConfigureAwait(false);
                        return c;
                    },
                    cancellationToken,
                    requireTransaction: writeCheck is not null).ConfigureAwait(false);
                createdIds.Add(created.Value.Id);
                results.Add(EditOperationResult.Success(created.Value.Id, feature.Attributes.GetValueOrDefault("globalId")?.ToString()) with { OperationEvidence = created.Evidence });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Stop the rest of the batch. An open transaction still rolls
                // back, so that cancellation propagates. Autocommit returns the rows
                // already recorded; the in-flight row stays in the unknown tail.
                if (transaction != null)
                {
                    throw;
                }

                return (createdIds.ToImmutableArray(), results.ToImmutableArray());
            }
            // Intentionally broad: per-feature failure in the row-by-row create path; sanitize
            // via GetSafeEditOperationError and let the rest of the batch continue.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                results.Add(CreateFailedOperationResult(ex, "Create"));
            }
        }

        return (createdIds.ToImmutableArray(), results.ToImmutableArray());
    }

    internal static async Task<(ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results)> ExecuteAdaptiveNonTransactionalCreateBatchAsync<TFeature>(
        ImmutableArray<TFeature> features,
        Func<ImmutableArray<TFeature>, CancellationToken, Task<ImmutableArray<long>>> batchCreateAsync,
        Func<TFeature, CancellationToken, Task<(long? createdId, EditOperationResult result)>> singleCreateAsync,
        Func<TFeature, long, EditOperationResult> createSuccessResult,
        CancellationToken cancellationToken)
    {
        if (features.Length == 0)
        {
            return (ImmutableArray<long>.Empty, ImmutableArray<EditOperationResult>.Empty);
        }

        if (features.Length == 1)
        {
            var singleOutcome = await singleCreateAsync(features[0], cancellationToken).ConfigureAwait(false);
            return singleOutcome.createdId.HasValue
                ? ([singleOutcome.createdId.Value], [singleOutcome.result])
                : (ImmutableArray<long>.Empty, [singleOutcome.result]);
        }

        try
        {
            var batchCreatedIds = await batchCreateAsync(features, cancellationToken).ConfigureAwait(false);
            var batchResults = new EditOperationResult[batchCreatedIds.Length];
            for (var i = 0; i < batchCreatedIds.Length; i++)
            {
                batchResults[i] = createSuccessResult(features[i], batchCreatedIds[i]);
            }

            return (batchCreatedIds, batchResults.ToImmutableArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // One autocommit statement: its ids were not observed. Splitting would
            // insert the same rows again if the statement had already committed.
            throw;
        }
        // Intentionally broad: adaptive bisection only on confirmed non-commit failures so a
        // single bad row can't fail the whole batch. Unknown-outcome and connection errors are
        // rethrown without splitting because retrying could duplicate committed rows.
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            if (!IsKnownNonCommitFailure(caughtException))
            {
                throw;
            }

            var midpoint = features.Length / 2;
            var left = Slice(features, 0, midpoint);
            var right = Slice(features, midpoint, features.Length - midpoint);

            var leftOutcome = await ExecuteAdaptiveNonTransactionalCreateBatchAsync(
                left,
                batchCreateAsync,
                singleCreateAsync,
                createSuccessResult,
                cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || leftOutcome.results.Length < left.Length)
            {
                return leftOutcome;
            }

            return await AppendAdaptiveRightHalfAsync(
                leftOutcome,
                () => ExecuteAdaptiveNonTransactionalCreateBatchAsync(
                    right,
                    batchCreateAsync,
                    singleCreateAsync,
                    createSuccessResult,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<(ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results)> AppendAdaptiveRightHalfAsync(
        (ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results) leftOutcome,
        Func<Task<(ImmutableArray<long> createdIds, ImmutableArray<EditOperationResult> results)>> runRightAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            var rightOutcome = await runRightAsync().ConfigureAwait(false);
            return (
                leftOutcome.createdIds.AddRange(rightOutcome.createdIds),
                leftOutcome.results.AddRange(rightOutcome.results));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return leftOutcome;
        }
        catch (AdaptiveCreatePartialFailureException partial)
        {
            throw new AdaptiveCreatePartialFailureException(
                leftOutcome.createdIds.AddRange(partial.CreatedIds),
                leftOutcome.results.AddRange(partial.Results),
                partial.InnerException!);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !IsKnownNonCommitFailure(ex))
        {
            throw new AdaptiveCreatePartialFailureException(
                leftOutcome.createdIds,
                leftOutcome.results,
                ex);
        }
    }

    internal sealed class AdaptiveCreatePartialFailureException(
        ImmutableArray<long> createdIds,
        ImmutableArray<EditOperationResult> results,
        Exception innerException)
        : Exception("Adaptive create batch failed after committing earlier rows.", innerException)
    {
        public ImmutableArray<long> CreatedIds { get; } = createdIds;

        public ImmutableArray<EditOperationResult> Results { get; } = results;
    }

    private static ImmutableArray<T> Slice<T>(ImmutableArray<T> source, int start, int length)
    {
        var builder = ImmutableArray.CreateBuilder<T>(length);
        for (var index = start; index < start + length; index++)
        {
            builder.Add(source[index]);
        }

        return builder.MoveToImmutable();
    }

    private async Task<ImmutableArray<long>> CreateBatchWithConnectionAsync(
        int layerId,
        ImmutableArray<Feature> features,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var layerSrid = await _cacheManager.GetLayerSridAsync(layerId, cancellationToken).ConfigureAwait(false);
        var geometryPayload = new byte[]?[features.Length];
        var attributesPayload = new string[features.Length];

        for (var i = 0; i < features.Length; i++)
        {
            var feature = features[i];
            ValidateGeometrySrid(feature.Geometry, layerSrid);
            geometryPayload[i] = feature.Geometry;

            var attributesDictionary = feature.Attributes.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            attributesPayload[i] = SerializeToJsonString(attributesDictionary);
        }

        var geometryValueExpression = _geometryProcessor.GetGeometryWriteExpression(geometryStorageType, "payload.geometry", layerSrid);
        var sql = $@"
            WITH payload(geometry, attributes, ordinality) AS (
                SELECT source.geometry, source.attributes, source.ordinality
                FROM unnest($2::bytea[], $3::jsonb[]) WITH ORDINALITY AS source(geometry, attributes, ordinality)
            ),
            inserted AS (
                INSERT INTO {_tableName} (layer_id, geometry, attributes)
                SELECT $1, {geometryValueExpression}, payload.attributes
                FROM payload
                ORDER BY payload.ordinality
                RETURNING objectid
            ),
            numbered AS (
                -- BH3-020: ORDER BY ctid diverges from insertion order on tables with
                -- free pages from prior deletes. Use ROW_NUMBER() OVER () instead:
                -- PostgreSQL returns RETURNING rows in insertion order, which we control
                -- via ORDER BY payload.ordinality above, so row numbers map 1:1 to input
                -- feature array indices.
                SELECT objectid, ROW_NUMBER() OVER () AS rn
                FROM inserted
            )
            SELECT objectid,
                   pg_advisory_xact_lock(
                       hashtextextended($1::text || ':' || objectid::text, 0)) AS feature_lock
            FROM numbered
            ORDER BY rn";

        await using var command = new NpgsqlCommand(sql, connection)
        {
            Transaction = transaction
        };
        ApplyCommandTimeout(command, _queryTimeoutSeconds);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = geometryPayload,
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea
        });
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = attributesPayload,
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb
        });

        var createdIds = ImmutableArray.CreateBuilder<long>(features.Length);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            createdIds.Add(reader.GetInt64(0));
        }

        if (createdIds.Count != features.Length)
        {
            throw new InvalidOperationException("Failed to create all features in batch.");
        }

        return createdIds.MoveToImmutable();
    }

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
                results.Add(EditOperationResult.Success(updated.Value.Id, feature.Attributes.GetValueOrDefault("globalId")?.ToString()) with { OperationEvidence = updated.Evidence });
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
                results.Add(CreateFailedOperationResult(ex, "Update", feature.Id));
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
                results.Add(CreateFailedOperationResult(ex, "Delete", featureId));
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

    private async Task<RowMutationResult<TResult>> RunRowMutationAtomicallyAsync<TResult>(
        NpgsqlConnection connection,
        NpgsqlTransaction? batchTransaction,
        Func<NpgsqlConnection, NpgsqlTransaction?, CancellationToken, Task<TResult>> mutateAndAppendOutbox,
        CancellationToken cancellationToken,
        bool requireTransaction = false)
    {
        var origin = ReplicaUploadOriginScope.Current;
        if (batchTransaction is not null)
        {
            return await RunRowMutationWithSavepointAsync(
                new(connection, batchTransaction), mutateAndAppendOutbox, cancellationToken).ConfigureAwait(false);
        }
        if (origin is null && !requireTransaction && !FeatureOperationEvidenceScope.IsActive && !TryUseTransactionalOutbox(out _))
        {
            return await ExecuteEvidenceMutationAsync(new(connection, null), mutateAndAppendOutbox, cancellationToken).ConfigureAwait(false);
        }

        await using var rowTransaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        if (origin is not null)
        {
            await SetReplicaUploadOriginAsync(connection, rowTransaction, origin, cancellationToken).ConfigureAwait(false);
        }
        var result = await ExecuteEvidenceMutationAsync(new(connection, rowTransaction), mutateAndAppendOutbox, cancellationToken).ConfigureAwait(false);
        await CommitEditTransactionAsync(rowTransaction, cancellationToken).ConfigureAwait(false);
        return result;
    }

    internal async Task<RowMutationResult<TResult>> RunRowMutationWithSavepointAsync<TResult>(
        EvidenceMutationContext context,
        Func<NpgsqlConnection, NpgsqlTransaction?, CancellationToken, Task<TResult>> mutateAndAppendOutbox,
        CancellationToken cancellationToken)
    {
        // A savepoint per row keeps one failed row from aborting the caller's batch
        // transaction (multi-layer service edits report per-row errors).
        const string savepoint = "honua_edit_row";
        var batchTransaction = context.Transaction!;
        var origin = ReplicaUploadOriginScope.Current;
        var pendingBlobCount = _pendingAttachmentBlobs.Count;
        await batchTransaction.SaveAsync(savepoint, cancellationToken).ConfigureAwait(false);
        try
        {
            if (origin is not null)
            {
                await SetReplicaUploadOriginAsync(context.Connection, batchTransaction, origin, cancellationToken).ConfigureAwait(false);
            }
            var row = await ExecuteEvidenceMutationAsync(context, mutateAndAppendOutbox, cancellationToken).ConfigureAwait(false);
            await batchTransaction.ReleaseAsync(savepoint, cancellationToken).ConfigureAwait(false);
            return row;
        }
        catch
        {
            await RollbackRowSavepointAsync(batchTransaction, savepoint, pendingBlobCount).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RollbackRowSavepointAsync(
        NpgsqlTransaction batchTransaction,
        string savepoint,
        int pendingBlobCount)
    {
        _pendingAttachmentBlobs.DiscardAfter(pendingBlobCount);
        if (_pendingAttachmentBlobs.Count == 0 && ReferenceEquals(_attachmentBlobTransaction, batchTransaction))
        {
            _attachmentBlobTransaction = null;
        }

        try
        {
            await batchTransaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            await batchTransaction.ReleaseAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackEx) when (rollbackEx is not OutOfMemoryException)
        {
            Log.SavepointRollbackFailed(_logger, savepoint, rollbackEx);
        }
    }

    private static async Task SetReplicaUploadOriginAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string replicaId, CancellationToken cancellationToken)
    {
        // Transaction-local provenance cannot leak to another request on a pooled connection.
        await using var command = new NpgsqlCommand("SELECT set_config('honua.origin_replica_id', @replica, true)", connection, transaction);
        command.Parameters.AddWithValue("replica", replicaId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Expected absence uses a key-level advisory reservation shared with INSERTs. Read
    // Committed is intentional for that case: if the reservation waits for an inserting
    // transaction, the following SELECT must observe the inserter's commit. A search that found no row
    // is repeated after the same kind of wait. Ordinary feature
    // batches retain RepeatableRead to prevent phantom reads during batch operations.
    // A single UPDATE has no cross-operation snapshot to preserve. ReadCommitted
    // lets its locked precondition read observe the latest committed row and report
    // a stale token instead of SQLSTATE 40001. The protocol can then re-read and merge
    // a partial request without overwriting unrelated concurrent changes.
    internal static IsolationLevel SelectEditIsolationLevel(FeatureEditBatch editBatch)
        => IsSingleUpdate(editBatch) || editBatch.ExpectsAbsence || editBatch.Preconditions.Any(p => p.ExpectedRowAbsent)
            ? IsolationLevel.ReadCommitted
            : IsolationLevel.RepeatableRead;

    // Ordered operations (WFS-T) carry the same single update as an unordered batch.
    private static bool IsSingleUpdate(FeatureEditBatch editBatch)
        => editBatch.Operations.IsDefaultOrEmpty
            ? editBatch.Updates.Length == 1 && editBatch.Creates.IsDefaultOrEmpty && editBatch.Deletes.IsDefaultOrEmpty
            : editBatch.Operations is [{ Kind: FeatureEditOperationKind.Update }]
                && editBatch.Updates.IsDefaultOrEmpty && editBatch.Creates.IsDefaultOrEmpty && editBatch.Deletes.IsDefaultOrEmpty;

    internal static string GetSafeEditOperationError(Exception ex, string operation)
    {
        return ex switch
        {
            ResourceNotFoundException => "Feature not found.",
            FeatureEditPreconditionFailedException => "The feature was modified by another writer; the supplied precondition no longer matches.",
            ResourceConflictException => "The operation conflicted with existing data.",
            // GeometryRequiredForCreateException and GeometryRequiredForUpdateException carry
            // fixed, client-safe messages (no provider internals) so they are surfaced verbatim.
            GeometryRequiredForCreateException => GeometryRequiredForCreateMessage,
            GeometryRequiredForUpdateException => GeometryRequiredForUpdateMessage,
            RowSecurityWriteCheckFailedException => RowSecurityWriteCheckFailedMessage,
            ValidationException => "Invalid feature data.",
            ArgumentException => "Invalid feature data.",
            // InvalidOperationException messages raised by this writer are fixed sentences.
            // Surface one when it cannot carry a secret or a stack, so a certification
            // failure names the guard that fired instead of a generic refusal.
            InvalidOperationException => SafeInvalidOperationMessage(ex.Message),
            _ => $"{operation} failed."
        };
    }

    private static string SafeInvalidOperationMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message) ||
            message.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("System.", StringComparison.Ordinal) ||
            message.Contains("Exception", StringComparison.Ordinal) ||
            message.Contains("Npgsql", StringComparison.Ordinal) ||
            message.Contains('\n') ||
            message.Contains('\r'))
        {
            return "Invalid feature data.";
        }

        return message.Length <= 160 ? message : message[..160];
    }

    internal static EditOperationResult CreateFailedOperationResult(
        Exception exception,
        string operation,
        long? objectId = null)
    {
        var errorMessage = GetSafeEditOperationError(exception, operation);
        if (exception is RowSecurityWriteCheckFailedException)
        {
            // The row was rolled back before this was raised; never report it as possibly committed.
            return EditOperationResult.Failure(errorMessage, EditOperationResult.NotPermittedErrorCode, objectId);
        }

        return IsKnownNonCommitFailure(exception)
            ? EditOperationResult.Failure(errorMessage, objectId: objectId)
            : EditOperationResult.FailureWithUnknownCommitOutcome(errorMessage, objectId: objectId);
    }

    private static bool IsKnownNonCommitFailure(Exception exception)
        => (exception is PostgresException postgresException && IsConfirmedCommitRejection(postgresException))
            || exception is ResourceNotFoundException
            || exception is FeatureEditPreconditionFailedException
            || exception is ResourceConflictException
            || exception is GeometryRequiredForCreateException
            || exception is GeometryRequiredForUpdateException
            || exception is ValidationException
            || exception is ArgumentException;
}
