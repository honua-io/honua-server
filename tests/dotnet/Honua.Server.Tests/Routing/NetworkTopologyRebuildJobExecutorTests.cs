// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Honua.Server.Features.Admin.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Server.Tests.Routing;

[Trait("Tier", "Fast")]
public sealed class NetworkTopologyRebuildJobExecutorTests
{
    [Fact]
    public async Task ExecuteAsync_LongRunningBuild_RenewsLeaseWithHeartbeat()
    {
        var store = new FakeRebuildStore { HeartbeatResult = true };
        var sessionFactory = new BlockingSessionFactory { Signal = store.HeartbeatReceived };
        var executor = CreateExecutor(store, sessionFactory, TimeSpan.FromMilliseconds(25));

        var result = await executor.ExecuteAsync(CreateJob(), new NoOpJobContext(), CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Succeeded, result.Status);
        Assert.True(store.HeartbeatCalls >= 1);
        Assert.Equal(store.LeasedFencingToken, store.LastHeartbeatToken);
        Assert.Equal(1, store.CompleteCalls);
    }

    [Fact]
    public async Task ExecuteAsync_HeartbeatRejected_CancelsBuildAndSkipsCompletion()
    {
        var store = new FakeRebuildStore { HeartbeatResult = false };
        var sessionFactory = new BlockingSessionFactory { WaitForCancellation = true };
        var executor = CreateExecutor(store, sessionFactory, TimeSpan.FromMilliseconds(25));

        var result = await executor.ExecuteAsync(CreateJob(), new NoOpJobContext(), CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Failed, result.Status);
        Assert.True(sessionFactory.SawCancellation);
        Assert.Equal(0, store.CompleteCalls);
    }

    private static NetworkTopologyRebuildJobExecutor CreateExecutor(
        FakeRebuildStore store,
        BlockingSessionFactory sessionFactory,
        TimeSpan heartbeatInterval)
    {
        var services = new ServiceCollection();
        services.AddScoped<INetworkTopologyRebuildStore>(_ => store);
        services.AddScoped<IDatabaseSessionFactory>(_ => sessionFactory);
        services.AddScoped<NetworkTopologyShadowTopologyBuilder>();
        var provider = services.BuildServiceProvider();

        return new NetworkTopologyRebuildJobExecutor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<NetworkTopologyRebuildJobExecutor>.Instance)
        {
            HeartbeatInterval = heartbeatInterval,
        };
    }

    private static ExecutionJobRecord CreateJob()
    {
        var spec = NetworkTopologyRebuildExecutionSpecBuilder.Build(
            new NetworkTopologyRebuildJobRequest("road-net-a", 1, 1, 1, 4326));
        return new ExecutionJobRecord
        {
            OperationId = "op-rebuild-1",
            Spec = spec,
            Status = ExecutionJobStatus.Running,
            ClaimedBy = "worker-1",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            AttemptCount = 1,
        };
    }

    private sealed class NoOpJobContext : IJobExecutionContext
    {
        public string OperationId => "op-rebuild-1";

        public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeRebuildStore : INetworkTopologyRebuildStore
    {
        public TaskCompletionSource HeartbeatReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HeartbeatResult { get; init; } = true;
        public int HeartbeatCalls { get; private set; }
        public long LeasedFencingToken { get; } = 7;
        public long LastHeartbeatToken { get; private set; }
        public int CompleteCalls { get; private set; }

        public Task<NetworkTopologyRebuildAttempt?> TryAcquireOrTakeoverLeaseAsync(
            string datasetId, long generation, long attempt, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult<NetworkTopologyRebuildAttempt?>(new NetworkTopologyRebuildAttempt(
                datasetId, generation, attempt, NetworkTopologyRebuildAttemptState.Building,
                "op-rebuild-1", 1, 1, null, null, null, null, ownerId, LeasedFencingToken,
                DateTimeOffset.UtcNow.Add(leaseDuration), DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

        public Task<bool> TryHeartbeatAsync(
            string datasetId, long generation, long attempt, long fencingToken, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        {
            HeartbeatCalls++;
            LastHeartbeatToken = fencingToken;
            HeartbeatReceived.TrySetResult();
            return Task.FromResult(HeartbeatResult);
        }

        public Task<bool> TryWriteCheckpointAsync(
            string datasetId, long generation, long attempt, long fencingToken,
            NetworkTopologyRebuildStage stage, NetworkTopologyRebuildCheckpointStatus status,
            string? detail, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task CleanupOrphanShadowArtifactsAsync(
            string datasetId, long generation, long? keepAttempt, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> TryCompleteAsync(
            string datasetId, long generation, long attempt, long fencingToken,
            string shadowEdgeTable, string shadowVertexTable, string evidenceDigest,
            CancellationToken cancellationToken = default)
        {
            CompleteCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> TryFailAsync(
            string datasetId, long generation, long attempt, long fencingToken,
            string failureCode, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> TryAbandonUnclaimedAttemptAsync(
            string datasetId, long generation, long attempt, string failureCode, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<NetworkTopologyRebuildAttempt> CreateAttemptAsync(string datasetId, long generation, long expectedRowVersion, long expectedSourceRevision, string operationId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<NetworkTopologyRebuildAttempt?> GetAttemptAsync(string datasetId, long generation, long attempt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<NetworkTopologyRebuildAttempt?> GetLatestAttemptAsync(string datasetId, long generation, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<NetworkTopologyRebuildAttempt>> ListExpiredLeasesAsync(DateTimeOffset asOf, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<NetworkTopologyRebuildCheckpoint>> ListCheckpointsAsync(string datasetId, long generation, long attempt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class BlockingSessionFactory : IDatabaseSessionFactory
    {
        public TaskCompletionSource? Signal { get; init; }
        public bool WaitForCancellation { get; init; }
        public bool SawCancellation { get; private set; }

        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IDatabaseSession>(new FakeDatabaseSession(this));

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        private sealed class FakeDatabaseSession(BlockingSessionFactory owner) : IDatabaseSession
        {
            public string ConnectionString => "unused";
            public bool IsTransactional => false;
            public Task<IDatabaseSession> BeginTransactionAsync(IsolationLevel isolationLevel = IsolationLevel.RepeatableRead, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
            public Task CommitAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            public async Task<int> ExecuteAsync(string sql, object? parameters = null, CancellationToken cancellationToken = default)
            {
                if (owner.WaitForCancellation)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        owner.SawCancellation = true;
                        throw;
                    }
                }
                else if (owner.Signal is not null)
                {
                    await owner.Signal.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                }

                return 0;
            }

            public Task<T?> QuerySingleOrDefaultAsync<T>(string sql, object? parameters = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public IAsyncEnumerable<T> QueryAsync<T>(string sql, object? parameters = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task<T?> QuerySingleOrDefaultAsync<T>(string sql, Func<IDatabaseRow, T> rowMapper, object? parameters = null, CancellationToken cancellationToken = default)
                => Task.FromResult<T?>(rowMapper(new CountsRow()));

            public IAsyncEnumerable<T> QueryAsync<T>(string sql, Func<IDatabaseRow, T> rowMapper, object? parameters = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
        }

        private sealed class CountsRow : IDatabaseRow
        {
            public int FieldCount => 3;
            public bool IsNull(int ordinal) => false;
            public T GetFieldValue<T>(int ordinal) => (T)(object)(ordinal < 2 ? 1L : 0L);
            public string GetName(int ordinal) => ordinal.ToString(CultureInfo.InvariantCulture);
            public int GetOrdinal(string name) => throw new NotSupportedException();
        }
    }
}
