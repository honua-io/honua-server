// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureDataAccessEditIsolationTests
{
    private static readonly Feature Row = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "x"));

    [Fact]
    public void SelectEditIsolationLevel_SingleOrderedUpdate_ReadsTheLatestCommittedRow()
    {
        var batch = FeatureEditBatch.Create(operations: [FeatureEditOperation.Update(Row)], rollbackOnFailure: true);

        FeatureDataAccess.SelectEditIsolationLevel(batch).Should().Be(IsolationLevel.ReadCommitted);
    }

    [Fact]
    public void SelectEditIsolationLevel_SingleUnorderedUpdate_ReadsTheLatestCommittedRow()
    {
        var batch = FeatureEditBatch.Create(updates: [Row], rollbackOnFailure: true);

        FeatureDataAccess.SelectEditIsolationLevel(batch).Should().Be(IsolationLevel.ReadCommitted);
    }

    [Fact]
    public void SelectEditIsolationLevel_SeveralOrderedOperations_KeepOneSnapshot()
    {
        var batch = FeatureEditBatch.Create(
            operations: [FeatureEditOperation.Update(Row), FeatureEditOperation.Delete(2)],
            rollbackOnFailure: true);

        FeatureDataAccess.SelectEditIsolationLevel(batch).Should().Be(IsolationLevel.RepeatableRead);
    }

    [Fact]
    public async Task ApplyOrderedEditOperationAsync_CancelledDuringCreate_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var dataAccess = CreateCancellingDataAccess(cts);
        var createResults = ImmutableArray.CreateBuilder<EditOperationResult>();

        var act = () => InvokeOrderedOperationAsync(
            dataAccess,
            new OrderedOperationInvocation
            {
                Operation = FeatureEditOperation.Create(Row),
                CreateResults = createResults,
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        createResults.Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyOrderedEditOperationAsync_CancelledDuringUpdate_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var dataAccess = CreateCancellingDataAccess(cts);
        var updateResults = ImmutableArray.CreateBuilder<EditOperationResult>();

        var act = () => InvokeOrderedOperationAsync(
            dataAccess,
            new OrderedOperationInvocation
            {
                Operation = FeatureEditOperation.Update(Row),
                UpdateResults = updateResults,
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        updateResults.Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyOrderedEditOperationAsync_CancelledDuringDelete_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var dataAccess = CreateDataAccess();
        var deleteResults = ImmutableArray.CreateBuilder<EditOperationResult>();
        var preconditions = new Dictionary<long, FeatureEditPrecondition>
        {
            [Row.Id] = new() { ObjectId = Row.Id, ExpectedStateToken = "tok" },
        };

        var act = () => InvokeOrderedOperationAsync(
            dataAccess,
            new OrderedOperationInvocation
            {
                Operation = FeatureEditOperation.Delete(Row.Id),
                Preconditions = preconditions,
                DeleteResults = deleteResults,
            },
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        deleteResults.Should().BeEmpty();
    }

    [Fact]
    public async Task WriterTransaction_ConfirmedCommitRejection_PropagatesOriginalErrorOnDispose()
    {
        var serializationFailure = SerializationFailure();
        var connection = new StubDbConnection();
        var dbTransaction = new CompletedOnCommitRejectionTransaction(serializationFailure);
        var dataAccess = CreateDataAccess();

        var act = async () =>
        {
            await using var writerTransaction = new FeatureDataAccess.PostgresFeatureWriterTransaction(
                dataAccess,
                connection,
                dbTransaction);
            await writerTransaction.CommitAsync(CancellationToken.None);
        };

        var thrown = (await act.Should().ThrowAsync<PostgresException>()).Which;
        thrown.Should().BeSameAs(serializationFailure);
        dbTransaction.RollbackCalls.Should().Be(0);
        dbTransaction.Disposed.Should().BeTrue();
        connection.WasDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task WriterTransaction_PreCancelledCommit_StillRollsBackOnDispose()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var connection = new StubDbConnection();
        var dbTransaction = new CompletedOnCommitRejectionTransaction(SerializationFailure());
        var dataAccess = CreateDataAccess();

        var act = async () =>
        {
            await using var writerTransaction = new FeatureDataAccess.PostgresFeatureWriterTransaction(
                dataAccess,
                connection,
                dbTransaction);
            await writerTransaction.CommitAsync(cts.Token);
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
        dbTransaction.RollbackCalls.Should().Be(1);
        dbTransaction.Disposed.Should().BeTrue();
        connection.WasDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task WriterTransaction_RollbackAfterProviderCompleted_DoesNotThrow()
    {
        var connection = new StubDbConnection();
        var dbTransaction = CompletedOnCommitRejectionTransaction.AlreadyCompleted(SerializationFailure());
        var dataAccess = CreateDataAccess();

        await using var writerTransaction = new FeatureDataAccess.PostgresFeatureWriterTransaction(
            dataAccess,
            connection,
            dbTransaction);

        await writerTransaction.RollbackAsync(CancellationToken.None);
        dbTransaction.RollbackCalls.Should().Be(1);
    }

    private static FeatureDataAccess CreateCancellingDataAccess(CancellationTokenSource cts)
    {
        var cacheManager = Substitute.For<IFeatureCacheManager>();
        cacheManager.GetGeometryStorageTypeAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromException<GeometryStorageType>(new OperationCanceledException(cts.Token));
            });

        return CreateDataAccess(cacheManager);
    }

    private static FeatureDataAccess CreateDataAccess(IFeatureCacheManager? cacheManager = null)
    {
        var dependencies = new FeatureDataAccessDependencies(
            ConnectionProvider: Substitute.For<IAdoNetDatabaseConnectionProvider>(),
            GeometryProcessor: new GeometryProcessor(),
            CacheManager: cacheManager ?? Substitute.For<IFeatureCacheManager>(),
            DictionaryPool: new DefaultObjectPoolProvider().Create(new DictionaryPooledObjectPolicy()),
            StatementCache: null,
            Logger: NullLogger<FeatureDataAccess>.Instance,
            PerformanceOptions: null,
            LimitsOptions: null,
            PerformanceMonitor: null,
            SchemaName: null);

        return new FeatureDataAccess(dependencies);
    }

    private static async Task InvokeOrderedOperationAsync(
        FeatureDataAccess dataAccess,
        OrderedOperationInvocation invocation,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection();
        await dataAccess.ApplyOrderedEditOperationAsync(
            layerId: 1,
            invocation.Operation,
            connection,
            transaction: null,
            invocation.Preconditions,
            writeCheck: null,
            ImmutableArray.CreateBuilder<long>(),
            invocation.CreateResults ?? ImmutableArray.CreateBuilder<EditOperationResult>(),
            invocation.UpdateResults ?? ImmutableArray.CreateBuilder<EditOperationResult>(),
            invocation.DeleteResults ?? ImmutableArray.CreateBuilder<EditOperationResult>(),
            ImmutableArray<OwnerEditGuard>.Empty,
            cancellationToken);
    }

    private sealed class OrderedOperationInvocation
    {
        public required FeatureEditOperation Operation { get; init; }

        public Dictionary<long, FeatureEditPrecondition>? Preconditions { get; init; }

        public ImmutableArray<EditOperationResult>.Builder? CreateResults { get; init; }

        public ImmutableArray<EditOperationResult>.Builder? UpdateResults { get; init; }

        public ImmutableArray<EditOperationResult>.Builder? DeleteResults { get; init; }
    }

    private static PostgresException SerializationFailure() =>
        new(
            messageText: "could not serialize access due to read/write dependencies among transactions",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.SerializationFailure,
            detail: null,
            hint: null,
            position: 0,
            internalPosition: 0,
            internalQuery: null,
            where: null,
            schemaName: "public",
            tableName: "features",
            columnName: null,
            dataTypeName: null,
            constraintName: null,
            file: null,
            line: null,
            routine: null);

    private sealed class StubDbConnection : DbConnection
    {
        public bool WasDisposed { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "test";

        public override string DataSource => "test";

        public override string ServerVersion => "16.0";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close() { }

        public override void Open() { }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            WasDisposed = true;
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class CompletedOnCommitRejectionTransaction(
        PostgresException commitRejection) : DbTransaction
    {
        private bool _completed;

        public static CompletedOnCommitRejectionTransaction AlreadyCompleted(PostgresException commitRejection)
        {
            var transaction = new CompletedOnCommitRejectionTransaction(commitRejection);
            transaction._completed = true;
            return transaction;
        }

        public int RollbackCalls { get; private set; }

        public bool Disposed { get; private set; }

        public override IsolationLevel IsolationLevel => IsolationLevel.Serializable;

        protected override DbConnection? DbConnection => null;

        public override void Commit() => throw new NotSupportedException();

        public override Task CommitAsync(CancellationToken cancellationToken = default)
        {
            _completed = true;
            return Task.FromException(commitRejection);
        }

        public override void Rollback() => throw new NotSupportedException();

        public override Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RollbackCalls++;
            if (_completed)
            {
                return Task.FromException(new InvalidOperationException(
                    "This NpgsqlTransaction has completed; it is no longer usable."));
            }

            _completed = true;
            return Task.CompletedTask;
        }

        public override async ValueTask DisposeAsync()
        {
            Disposed = true;
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
