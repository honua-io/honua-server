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
            AgentFeatureWriteGuard.EnsureAllowed();
            SqlConnection? connection = null;
            try
            {
                connection = await store._dataAccess.OpenConnectionAsync(store._connectionTarget.Connection!, cancellationToken);
                var transaction = (SqlTransaction)await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return new WriteTransaction(store, connection, transaction);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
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
            AgentFeatureWriteGuard.EnsureAllowed();
            var result = await ApplyEditsAsync(layerId, FeatureEditBatch.Create(creates: [feature]), cancellationToken);
            return result.IsSuccess ? feature with { Id = result.CreatedIds.Single() }
                : throw new InvalidOperationException("The SQL Server feature could not be created.");
        }

        public async Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        {
            AgentFeatureWriteGuard.EnsureAllowed();
            var result = await ApplyEditsAsync(layerId, FeatureEditBatch.Create(updates: [feature]), cancellationToken);
            return result.IsSuccess ? feature : throw new InvalidOperationException("The SQL Server feature could not be updated.");
        }

        public async Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
        {
            AgentFeatureWriteGuard.EnsureAllowed();
            var result = await ApplyEditsAsync(layerId, FeatureEditBatch.Create(deletes: [featureId]), cancellationToken);
            return result.DeletedCount == 1;
        }

        public async Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            AgentFeatureWriteGuard.EnsureAllowed();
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
            AgentFeatureWriteGuard.EnsureAllowed();
            if (_finished)
            {
                throw new InvalidOperationException("The SQL Server edit transaction has ended.");
            }
            try
            {
                var editor = await CreateEditorAsync(layerId, editBatch, cancellationToken);
                return await ExecuteBatchAsync(new TransactionEditSession(this, editor), editBatch, cancellationToken);
            }
            catch (DbException)
            {
                await RollbackAbortedAsync();
                throw new InvalidOperationException("The SQL Server edit transaction failed.");
            }
            catch
            {
                await RollbackAbortedAsync();
                throw;
            }
        }

        private async Task<Services.SqlServerRowEditor> CreateEditorAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken)
        {
            await store.EnsureReadPolicyEnforceableAsync(layerId, cancellationToken);
            var (mapping, attributes) = await store.ResolveLayerAsync(layerId, cancellationToken);
            if (editBatch.VersionContext != null || editBatch.UseGlobalIds || editBatch.RowSecurityWriteCheck != null ||
                !editBatch.OwnerGuards.IsDefaultOrEmpty || !editBatch.ExpectedAbsences.IsDefaultOrEmpty)
            {
                throw new NotSupportedException("The bound SQL Server writer cannot enforce the requested edit mode.");
            }
            var filter = (await store.PrepareQueryAsync(new FeatureQuery(), mapping, cancellationToken)).EnforcedSqlFilter;
            return new Services.SqlServerRowEditor(transaction, new(store._dataAccess.CommandTimeout, editBatch.Preconditions), new(mapping, attributes, filter));
        }

        private sealed class TransactionEditSession(WriteTransaction owner, Services.SqlServerRowEditor editor) : ISqlServerEditSession
        {
            public bool IsTransactionAborted => owner._finished;
            public Task SaveAsync(string name, CancellationToken cancellationToken) => owner.SavePointAsync(name, cancellationToken);
            public Task<EditOperationResult> ExecuteRowAsync(FeatureEditOperation operation, CancellationToken cancellationToken) => editor.ApplyAsync(operation, cancellationToken);
            public Task RollbackSavepointAsync(string name, CancellationToken cancellationToken) => owner.RollbackSavepointAsync(name, cancellationToken);
            public Task RollbackTransactionAsync(CancellationToken cancellationToken) => owner.RollbackAbortedAsync();
        }

        private Task SavePointAsync(string name, CancellationToken cancellationToken)
            => transaction.SaveAsync(name, cancellationToken);

        private Task RollbackSavepointAsync(string name, CancellationToken cancellationToken)
            => transaction.RollbackAsync(name, cancellationToken);

        private async Task RollbackAbortedAsync()
        {
            if (!_finished)
            {
                _finished = true;
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (SqlException ex) when (IsUncommittableSavepointError(ex.Number))
                {
                    // Transaction was already rolled back by SQL Server (XACT_STATE() == 0).
                }
                catch (InvalidOperationException)
                {
                    // SqlTransaction has already completed on the server.
                }
                catch (DbException)
                {
                    throw new InvalidOperationException("SQL Server could not acknowledge the rollback.");
                }
            }
        }

        public async Task<FeatureWriterTransactionCommitOutcome> CommitAsync(CancellationToken cancellationToken = default)
        {
            AgentFeatureWriteGuard.EnsureAllowed();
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

    internal interface ISqlServerEditSession
    {
        bool IsTransactionAborted { get; }
        Task SaveAsync(string name, CancellationToken cancellationToken);
        Task<EditOperationResult> ExecuteRowAsync(FeatureEditOperation operation, CancellationToken cancellationToken);
        Task RollbackSavepointAsync(string name, CancellationToken cancellationToken);
        Task RollbackTransactionAsync(CancellationToken cancellationToken);
        int? ExtractSqlErrorNumber(Exception ex) => ex is SqlException sqlEx ? sqlEx.Number : null;
    }

    internal static bool IsPerRowSqlError(int number) => number is
        241 or 242 or 245 or 257 or
        515 or 544 or 547 or
        2601 or 2627 or 2628 or
        6522 or
        8114 or 8115 or 8152;

    internal static bool IsUncommittableSavepointError(int number) => number is 3930 or 3903 or 6401;

    internal static async Task<FeatureEditResult> ExecuteBatchAsync(
        ISqlServerEditSession session, FeatureEditBatch editBatch, CancellationToken cancellationToken)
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
            var result = session.IsTransactionAborted || (failed && editBatch.RollbackOnFailure)
                ? EditOperationResult.Failure("Operation rolled back.")
                : await ApplyRowAsync(session, operation, cancellationToken);
            failed |= !result.IsSuccess;
            results.Add(result);
        }
        if (session.IsTransactionAborted || (failed && editBatch.RollbackOnFailure))
        {
            await session.RollbackTransactionAsync(CancellationToken.None);
            return FeatureEditResult.Rollback(creates.ToImmutable(), updates.ToImmutable(), deletes.ToImmutable());
        }
        var ids = creates.Where(r => r.IsSuccess).Select(r => r.ObjectId!.Value).ToImmutableArray();
        return FeatureEditResult.Success(ids.Length, updates.Count(r => r.IsSuccess), deletes.Count(r => r.IsSuccess),
            ids, creates.ToImmutable(), updates.ToImmutable(), deletes.ToImmutable());
    }

    private static async Task<EditOperationResult> ApplyRowAsync(
        ISqlServerEditSession session, FeatureEditOperation operation, CancellationToken cancellationToken)
    {
        await session.SaveAsync("honua_edit", cancellationToken);
        EditOperationResult result;
        try
        {
            result = await session.ExecuteRowAsync(operation, cancellationToken);
        }
        catch (Exception ex) when (session.ExtractSqlErrorNumber(ex) is { } number && IsPerRowSqlError(number))
        {
            result = EditOperationResult.Failure("The edit violates a SQL Server column or table constraint.");
        }
        if (!result.IsSuccess)
        {
            try
            {
                await session.RollbackSavepointAsync("honua_edit", cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException ||
                (session.ExtractSqlErrorNumber(ex) is { } number && IsUncommittableSavepointError(number)))
            {
                await session.RollbackTransactionAsync(CancellationToken.None);
            }
        }
        return result;
    }
}
