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
    internal sealed class PostgresFeatureWriterTransaction(
        FeatureDataAccess owner,
        DbConnection connection,
        DbTransaction transaction) : IFeatureWriterTransaction
    {
        private readonly FeatureDataAccess _owner = owner;
        private readonly DbConnection _connectionLease = connection;
        private readonly NpgsqlConnection? _connection = transaction is NpgsqlTransaction
            ? connection.RequireNpgsqlConnection()
            : null;
        private readonly DbTransaction _transaction = transaction;
        private bool _completed;
        private bool _disposed;

        private NpgsqlConnection RequireNpgsqlConnection()
            => _connection ?? _connectionLease.RequireNpgsqlConnection();

        private NpgsqlTransaction RequireNpgsqlTransaction()
            => _transaction as NpgsqlTransaction
                ?? throw new InvalidOperationException("Feature writer operations require an NpgsqlTransaction.");

        private void DiscardStagedBlobs()
        {
            if (_transaction is NpgsqlTransaction npgsqlTransaction)
            {
                _owner.DiscardPendingAttachmentBlobs(npgsqlTransaction);
            }
        }

        private Task FlushStagedBlobsAsync()
            => _transaction is NpgsqlTransaction npgsqlTransaction
                ? _owner.FlushPendingAttachmentBlobsAsync(npgsqlTransaction)
                : Task.CompletedTask;

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            EnsureActive();

            return _owner.ApplyEditsWithinTransactionAsync(
                layerId,
                editBatch,
                RequireNpgsqlConnection(),
                RequireNpgsqlTransaction(),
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
                RequireNpgsqlConnection(), RequireNpgsqlTransaction(), _owner._grpcEditReceiptTable,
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
                await FlushStagedBlobsAsync().ConfigureAwait(false);
                return FeatureWriterTransactionCommitOutcome.Committed;
            }
            catch (FeatureEditCommitOutcomeUnknownException)
            {
                // COMMIT may already be durable. Do not let disposal attempt a rollback and
                // mask the explicit unknown outcome (or imply that the writes were undone).
                // Do not delete blobs: a rolled-back commit would still reference them.
                _completed = true;
                DiscardStagedBlobs();
                return FeatureWriterTransactionCommitOutcome.Unknown;
            }
            catch (PostgresException)
            {
                // CommitEditTransactionAsync only rethrows confirmed server rejections,
                // for which PostgreSQL has already rolled back and completed the transaction.
                _completed = true;
                DiscardStagedBlobs();
                throw;
            }
        }

        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed)
            {
                return;
            }

            DiscardStagedBlobs();
            try
            {
                await _transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("has completed", StringComparison.Ordinal))
            {
                // The provider has already completed the transaction; nothing remains to roll back.
            }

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

    internal async Task<bool> ApplyOrderedEditOperationAsync(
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
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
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

                    return await ApplyOrderedUpdateAsync(
                        feature,
                        new OrderedUpdateContext
                        {
                            LayerId = layerId,
                            Connection = connection,
                            Transaction = transaction,
                            Preconditions = preconditions,
                            WriteCheck = writeCheck,
                            OwnerGuards = ownerGuards,
                            UpdateResults = updateResults,
                        },
                        cancellationToken).ConfigureAwait(false);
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
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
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

    private readonly struct OrderedUpdateContext
    {
        public required int LayerId { get; init; }
        public required NpgsqlConnection Connection { get; init; }
        public NpgsqlTransaction? Transaction { get; init; }
        public Dictionary<long, FeatureEditPrecondition>? Preconditions { get; init; }
        public SqlFragment? WriteCheck { get; init; }
        public ImmutableArray<OwnerEditGuard> OwnerGuards { get; init; }
        public required ImmutableArray<EditOperationResult>.Builder UpdateResults { get; init; }
    }

    private async Task<bool> ApplyOrderedUpdateAsync(
        Feature feature,
        OrderedUpdateContext context,
        CancellationToken cancellationToken)
    {
        FeatureMutationOutboxScope.Current?.BeginRowAttempt?.Invoke("update");
        try
        {
            var updated = await ApplyBatchUpdateAsync(
                feature,
                new(new(context.Connection, context.Transaction, new(_tableName, context.LayerId, (null, feature.Id))),
                    (context.WriteCheck, OwnerEditGuard.Find(context.OwnerGuards, feature.Id)), context.Preconditions),
                cancellationToken).ConfigureAwait(false);
            var updatedResult = EditOperationResult.Success(
                updated.Value.Id,
                feature.Attributes.GetValueOrDefault("globalId")?.ToString());
            context.UpdateResults.Add(updatedResult with
            {
                OperationEvidence = updated.Evidence,
                WrittenStateToken = WrittenStateTokenOf(updated.Value.Id, context.Preconditions)
            });
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FeatureEditPreconditionFailedException ex)
        {
            context.UpdateResults.Add(EditOperationResult.PreconditionFailed(feature.Id) with { PreconditionFailureFeature = ex.CurrentFeature });
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            context.UpdateResults.Add(CreateFailedOperationResult(ex, "Update", feature.Id));
            return false;
        }
    }
}
