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
}
