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
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Attachments;
using NetTopologySuite.IO;
using Npgsql;
using NpgsqlTypes;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    private static (
        ImmutableArray<EditOperationResult> createResults,
        ImmutableArray<EditOperationResult> updateResults,
        ImmutableArray<EditOperationResult> deleteResults) CreateFailedOperationResults(
        FeatureEditBatch editBatch,
        Exception failure,
        string errorMessage)
    {
        var commitOutcomeUnknown = failure is FeatureEditCommitOutcomeUnknownException;
        var errorCode = FailureCodeOf(failure);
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
                            commitOutcomeUnknown) with { ErrorCode = errorCode });
                        break;
                    case FeatureEditOperationKind.Update:
                        updateResults.Add(CreateFailedOperationResult(
                            errorMessage,
                            operation.Feature?.Id,
                            commitOutcomeUnknown) with { ErrorCode = errorCode });
                        break;
                    case FeatureEditOperationKind.Delete:
                        deleteResults.Add(CreateFailedOperationResult(
                            errorMessage,
                            operation.ObjectId,
                            commitOutcomeUnknown) with { ErrorCode = errorCode });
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
                commitOutcomeUnknown) with { ErrorCode = errorCode }).ToImmutableArray(),
            System.Linq.Enumerable.Select(editBatch.Updates, feature => CreateFailedOperationResult(errorMessage, feature.Id, commitOutcomeUnknown) with { ErrorCode = errorCode }).ToImmutableArray(),
            System.Linq.Enumerable.Select(editBatch.Deletes, id => CreateFailedOperationResult(errorMessage, id, commitOutcomeUnknown) with { ErrorCode = errorCode }).ToImmutableArray());
    }

    private const int GenericFailureCode = 1000;

    private static int FailureCodeOf(Exception failure)
        => StartupDatabaseResilience.IsTransientDatabaseConnectivityError(failure)
            ? EditOperationResult.DatabaseUnavailableErrorCode
            : GenericFailureCode;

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
}
