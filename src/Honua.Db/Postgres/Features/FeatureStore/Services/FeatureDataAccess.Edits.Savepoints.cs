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
        => IsSingleUpdate(editBatch) || editBatch.ExpectsAbsence ||
           editBatch.Preconditions.Any(p => p.ExpectedRowAbsent || p.ExpectedMaxGeneration.HasValue)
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

    internal readonly record struct EditOperationFailureContext(string Operation, int? LayerId = null, long? ObjectId = null);

    private EditOperationResult CreateLoggedFailedOperationResult(
        Exception exception,
        EditOperationFailureContext context)
        => CreateFailedOperationResult(exception, context, _logger);

    internal static EditOperationResult CreateFailedOperationResult(
        Exception exception,
        string operation,
        long? objectId = null)
        => CreateFailedOperationResult(exception, new EditOperationFailureContext(operation, ObjectId: objectId));

    internal static EditOperationResult CreateFailedOperationResult(
        Exception exception,
        EditOperationFailureContext context,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        LogEditOperationFailure(logger, exception, context);
        var errorMessage = GetSafeEditOperationError(exception, context.Operation);
        if (exception is RowSecurityWriteCheckFailedException)
        {
            // The row was rolled back before this was raised; never report it as possibly committed.
            return EditOperationResult.Failure(errorMessage, EditOperationResult.NotPermittedErrorCode, context.ObjectId);
        }

        return IsKnownNonCommitFailure(exception)
            ? EditOperationResult.Failure(errorMessage, objectId: context.ObjectId)
            : EditOperationResult.FailureWithUnknownCommitOutcome(errorMessage, objectId: context.ObjectId);
    }

    private static void LogEditOperationFailure(
        Microsoft.Extensions.Logging.ILogger? logger,
        Exception exception,
        EditOperationFailureContext context)
    {
        if (logger is null)
        {
            return;
        }

        if (IsExpectedClientEditOutcome(exception))
        {
            Log.EditRowOperationRejected(logger, context.Operation, context.LayerId, context.ObjectId, exception);
            return;
        }

        var sqlState = (exception as PostgresException)?.SqlState ?? "none";
        Log.EditRowOperationFailed(logger, context.Operation, context.LayerId, context.ObjectId, sqlState, exception);
    }

    private static bool IsExpectedClientEditOutcome(Exception exception)
        => exception is ResourceNotFoundException
            or FeatureEditPreconditionFailedException
            or ResourceConflictException
            or RowSecurityWriteCheckFailedException
            or GeometryRequiredForCreateException
            or GeometryRequiredForUpdateException
            or ValidationException
            or ArgumentException;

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
