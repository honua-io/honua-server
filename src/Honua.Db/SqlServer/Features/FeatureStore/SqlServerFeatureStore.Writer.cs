// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Microsoft.Data.SqlClient;

namespace Honua.Db.SqlServer.Features.FeatureStore;

internal sealed partial class SqlServerFeatureStore
{
    private sealed class BoundWriter(SqlServerFeatureStore store) : IFeatureWriter, IOutboxCapabilityProvider
    {
        public bool SupportsTransactionalOutbox => false;
        public string CapabilityLimitationDescription => "SQL Server publishes feature changes after commit.";

        public async Task<IFeatureWriterTransaction> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead, CancellationToken cancellationToken = default)
        {
            SqlConnection? connection = null;
            try
            {
                connection = await store._dataAccess.OpenConnectionAsync(store._boundConnection!, cancellationToken);
                var transaction = (SqlTransaction)await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return new WriteTransaction(store, connection, transaction);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (connection != null)
                {
                    await connection.DisposeAsync();
                }
                throw new InvalidOperationException("The SQL Server edit transaction could not be opened.");
            }
            catch
            {
                if (connection != null)
                {
                    await connection.DisposeAsync();
                }
                throw;
            }
        }

        public async Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        {
            var result = await ApplyEditsAsync(layerId, FeatureEditBatch.Create(creates: [feature]), cancellationToken);
            return result.IsSuccess ? feature with { Id = result.CreatedIds.Single() }
                : throw new InvalidOperationException("The SQL Server feature could not be created.");
        }

        public async Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        {
            var result = await ApplyEditsAsync(layerId, FeatureEditBatch.Create(updates: [feature]), cancellationToken);
            return result.IsSuccess ? feature : throw new InvalidOperationException("The SQL Server feature could not be updated.");
        }

        public async Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
        {
            var result = await ApplyEditsAsync(layerId, FeatureEditBatch.Create(deletes: [featureId]), cancellationToken);
            return result.DeletedCount == 1;
        }

        public async Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            await using var transaction = await BeginTransactionAsync(cancellationToken: cancellationToken);
            var result = await transaction.ApplyEditsAsync(layerId, editBatch, cancellationToken);
            if (result.WasRolledBack || await transaction.CommitAsync(cancellationToken) == FeatureWriterTransactionCommitOutcome.Committed)
            {
                return result;
            }
            return FeatureEditResult.FailureWithUnknownCommitOutcome(
                MarkUnknown(result.CreateResults), MarkUnknown(result.UpdateResults), MarkUnknown(result.DeleteResults));
        }

        private static ImmutableArray<EditOperationResult> MarkUnknown(ImmutableArray<EditOperationResult> results)
            => [.. results.Select(r => r.IsSuccess
                ? EditOperationResult.FailureWithUnknownCommitOutcome("SQL Server commit outcome is unknown.", objectId: r.ObjectId)
                : r)];
    }

    private sealed class WriteTransaction(SqlServerFeatureStore store, SqlConnection connection, SqlTransaction transaction)
        : IFeatureWriterTransaction
    {
        private bool _finished;

        public async Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            if (_finished)
            {
                throw new InvalidOperationException("The SQL Server edit transaction has ended.");
            }
            try
            {
                var editor = await CreateEditorAsync(layerId, editBatch, cancellationToken);
                return await ApplyBatchAsync(editor, editBatch, cancellationToken);
            }
            catch (DbException)
            {
                await RollbackAsync(CancellationToken.None);
                throw new InvalidOperationException("The SQL Server edit transaction failed.");
            }
            catch
            {
                await RollbackAsync(CancellationToken.None);
                throw;
            }
        }

        private async Task<Services.SqlServerRowEditor> CreateEditorAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken)
        {
            await store.EnsureReadPolicyEnforceableAsync(layerId, cancellationToken);
            var (mapping, attributes) = await store.ResolveLayerAsync(layerId, cancellationToken);
            if (editBatch.VersionContext != null || editBatch.UseGlobalIds || editBatch.RowSecurityWriteCheck != null ||
                !editBatch.OwnerGuards.IsDefaultOrEmpty)
            {
                throw new NotSupportedException("The bound SQL Server writer cannot enforce the requested edit mode.");
            }
            var filter = store.PrepareQuery(new FeatureQuery(), mapping).EnforcedSqlFilter;
            return new Services.SqlServerRowEditor(transaction, new(store._dataAccess.CommandTimeout, editBatch.Preconditions), new(mapping, attributes, filter));
        }

        private async Task<FeatureEditResult> ApplyBatchAsync(Services.SqlServerRowEditor editor, FeatureEditBatch editBatch, CancellationToken cancellationToken)
        {
            var creates = ImmutableArray.CreateBuilder<EditOperationResult>();
            var updates = ImmutableArray.CreateBuilder<EditOperationResult>();
            var deletes = ImmutableArray.CreateBuilder<EditOperationResult>();
            var failed = false;
            var operations = editBatch.Operations.IsDefaultOrEmpty
                ? editBatch.Creates.Select(FeatureEditOperation.Create).Concat(editBatch.Updates.Select(FeatureEditOperation.Update))
                    .Concat(editBatch.Deletes.Select(FeatureEditOperation.Delete))
                : editBatch.Operations.AsEnumerable();

            foreach (var operation in operations)
            {
                var results = operation.Kind switch
                {
                    FeatureEditOperationKind.Create => creates,
                    FeatureEditOperationKind.Update => updates,
                    FeatureEditOperationKind.Delete => deletes,
                    _ => throw new NotSupportedException("Unsupported SQL Server edit operation.")
                };
                var result = failed && editBatch.RollbackOnFailure
                    ? EditOperationResult.Failure("Operation rolled back.")
                    : await ApplyRowAsync(editor, operation, cancellationToken);
                failed |= !result.IsSuccess;
                results.Add(result);
            }
            if (failed && editBatch.RollbackOnFailure)
            {
                await RollbackAsync(CancellationToken.None);
                return FeatureEditResult.Rollback(creates.ToImmutable(), updates.ToImmutable(), deletes.ToImmutable());
            }
            var ids = creates.Where(r => r.IsSuccess).Select(r => r.ObjectId!.Value).ToImmutableArray();
            return FeatureEditResult.Success(ids.Length, updates.Count(r => r.IsSuccess), deletes.Count(r => r.IsSuccess),
                ids, creates.ToImmutable(), updates.ToImmutable(), deletes.ToImmutable());
        }

        private async Task<EditOperationResult> ApplyRowAsync(Services.SqlServerRowEditor editor, FeatureEditOperation operation, CancellationToken cancellationToken)
        {
            await transaction.SaveAsync("honua_edit", cancellationToken);
            EditOperationResult result;
            try
            {
                result = await editor.ApplyAsync(operation, cancellationToken);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627 or 515 or 547 or 2628 or 8152)
            {
                result = EditOperationResult.Failure("The edit violates a SQL Server column or table constraint.");
            }
            if (!result.IsSuccess)
            {
                await transaction.RollbackAsync("honua_edit", cancellationToken);
            }
            return result;
        }

        public async Task<FeatureWriterTransactionCommitOutcome> CommitAsync(CancellationToken cancellationToken = default)
        {
            if (_finished)
            {
                throw new InvalidOperationException("The SQL Server edit transaction has ended.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            _finished = true;
            try
            {
                await transaction.CommitAsync(CancellationToken.None);
                return FeatureWriterTransactionCommitOutcome.Committed;
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or OperationCanceledException or TimeoutException)
            {
                return FeatureWriterTransactionCommitOutcome.Unknown;
            }
        }

        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            if (!_finished)
            {
                _finished = true;
                try
                {
                    await transaction.RollbackAsync(cancellationToken);
                }
                catch (DbException)
                {
                    throw new InvalidOperationException("SQL Server could not acknowledge the rollback.");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await transaction.DisposeAsync();
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}
