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
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Routing;

[Trait("Tier", "Fast")]
public sealed class NetworkTopologyRebuildJobExecutorTests
{
    private const long LeasedFencingToken = 7;

    [Fact]
    public async Task ExecuteAsync_LongRunningBuild_RenewsLeaseWithHeartbeat()
    {
        var state = new RebuildStoreState { HeartbeatResult = true };
        var sessionFactory = CreateSessionFactory(new SessionBehavior { Signal = state.HeartbeatReceived });
        var executor = CreateExecutor(CreateRebuildStore(state), sessionFactory, TimeSpan.FromMilliseconds(25));

        var result = await executor.ExecuteAsync(CreateJob(), CreateJobContext(), CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Succeeded, result.Status);
        Assert.True(state.HeartbeatCalls >= 1);
        Assert.Equal(LeasedFencingToken, state.LastHeartbeatToken);
        Assert.Equal(1, state.CompleteCalls);
    }

    [Fact]
    public async Task ExecuteAsync_HeartbeatRejected_CancelsBuildAndSkipsCompletion()
    {
        var state = new RebuildStoreState { HeartbeatResult = false };
        var behavior = new SessionBehavior { WaitForCancellation = true };
        var executor = CreateExecutor(CreateRebuildStore(state), CreateSessionFactory(behavior), TimeSpan.FromMilliseconds(25));

        var result = await executor.ExecuteAsync(CreateJob(), CreateJobContext(), CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Failed, result.Status);
        Assert.True(behavior.SawCancellation);
        Assert.Equal(0, state.CompleteCalls);
    }

    [Fact]
    public async Task ExecuteAsync_HeartbeatRejectedAfterCompletion_ReportsSucceeded()
    {
        var state = new RebuildStoreState { HeartbeatResult = false, DelayHeartbeatBeforeReject = true };
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-rebuild-1");
        context.ReportProgressAsync(Arg.Any<double?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (call.ArgAt<string?>(1) == "ready")
                {
                    call.ArgAt<CancellationToken>(2).ThrowIfCancellationRequested();
                }

                return Task.CompletedTask;
            });
        var executor = CreateExecutor(CreateRebuildStore(state), CreateSessionFactory(new SessionBehavior()), TimeSpan.FromMilliseconds(15));

        var result = await executor.ExecuteAsync(CreateJob(), context, CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Succeeded, result.Status);
        Assert.Equal(1, state.CompleteCalls);
        Assert.True(state.HeartbeatCalls >= 1);
    }

    [Fact]
    public async Task ExecuteAsync_Build_RaisesTheServingTimeoutsBeforeTouchingTheNetwork()
    {
        var session = CreateSession(new SessionBehavior());
        var executor = CreateExecutor(CreateRebuildStore(new RebuildStoreState()), CreateSessionFactory(session), TimeSpan.FromMinutes(1));

        await executor.ExecuteAsync(CreateJob(), CreateJobContext(), CancellationToken.None);

        Assert.Equal(NetworkTopologyShadowTopologyBuilder.StatementBudget, session.CommandTimeout);
        var statements = session.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDatabaseSession.ExecuteAsync))
            .Select(call => (string)call.GetArguments()[0]!)
            .ToArray();
        Assert.Contains("set_config('statement_timeout'", statements[0], StringComparison.Ordinal);
        Assert.Contains(statements[1..], sql => sql.Contains("CREATE TABLE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_Build_ReadsTheNetworkFromOneSnapshot()
    {
        var session = CreateSession(new SessionBehavior());
        var executor = CreateExecutor(CreateRebuildStore(new RebuildStoreState()), CreateSessionFactory(session), TimeSpan.FromMinutes(1));

        await executor.ExecuteAsync(CreateJob(), CreateJobContext(), CancellationToken.None);

        await session.Received(1).BeginTransactionAsync(IsolationLevel.RepeatableRead, Arg.Any<CancellationToken>());
    }

    private static NetworkTopologyRebuildJobExecutor CreateExecutor(
        INetworkTopologyRebuildStore store, IDatabaseSessionFactory sessionFactory, TimeSpan heartbeatInterval)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => store);
        services.AddScoped(_ => sessionFactory);
        services.AddScoped<NetworkTopologyShadowTopologyBuilder>();
        var provider = services.BuildServiceProvider();
        return new NetworkTopologyRebuildJobExecutor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<NetworkTopologyRebuildJobExecutor>.Instance)
        {
            HeartbeatInterval = heartbeatInterval,
        };
    }

    private static INetworkTopologyRebuildStore CreateRebuildStore(RebuildStoreState state)
    {
        var store = Substitute.For<INetworkTopologyRebuildStore>();
        store.TryAcquireOrTakeoverLeaseAsync(
                Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call => CreateAttempt(call.ArgAt<string>(0), call.ArgAt<long>(1), call.ArgAt<long>(2)));
        store.TryHeartbeatAsync(
                Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call => HandleHeartbeatAsync(state, call.ArgAt<long>(3)));
        store.TryWriteCheckpointAsync(
                Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<long>(),
                Arg.Any<NetworkTopologyRebuildStage>(), Arg.Any<NetworkTopologyRebuildCheckpointStatus>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        store.TryCompleteAsync(
                Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<long>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                state.CompleteCalls++;
                state.CompleteCommitted.TrySetResult();
                if (state.DelayHeartbeatBeforeReject)
                {
                    // Simulate a heartbeat that was already running when TryCompleteAsync committed.
                    await state.HeartbeatRejected.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }

                return true;
            });
        store.TryFailAsync(
                Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<long>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        return store;
    }

    private static NetworkTopologyRebuildAttempt CreateAttempt(string datasetId, long generation, long attempt) => new(
        datasetId, generation, attempt, NetworkTopologyRebuildAttemptState.Building,
        "op-rebuild-1", 1, 1, null, null, null, null, "worker-1", LeasedFencingToken,
        DateTimeOffset.UtcNow.AddMinutes(2), DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static async Task<bool> HandleHeartbeatAsync(RebuildStoreState state, long fencingToken)
    {
        state.HeartbeatCalls++;
        state.LastHeartbeatToken = fencingToken;
        state.HeartbeatReceived.TrySetResult();
        if (state.DelayHeartbeatBeforeReject)
        {
            await state.CompleteCommitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        if (!state.HeartbeatResult)
        {
            state.HeartbeatRejected.TrySetResult();
        }

        return state.HeartbeatResult;
    }

    private static IDatabaseSessionFactory CreateSessionFactory(SessionBehavior behavior) => CreateSessionFactory(CreateSession(behavior));

    private static IDatabaseSession CreateSession(SessionBehavior behavior)
    {
        var session = Substitute.For<IDatabaseSession>();
        session.ExecuteAsync(Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var token = call.ArgAt<CancellationToken>(2);
                if (behavior.WaitForCancellation)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        behavior.SawCancellation = true;
                        throw;
                    }
                }
                else if (behavior.Signal is not null)
                {
                    await behavior.Signal.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                }

                return 0;
            });
        session.QuerySingleOrDefaultAsync(Arg.Any<string>(), Arg.Any<Func<IDatabaseRow, (long, long, long)>>(), Arg.Any<object?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<IDatabaseRow, (long, long, long)>>(1)(new CountsRow()));
        session.QuerySingleOrDefaultAsync(Arg.Any<string>(), Arg.Any<Func<IDatabaseRow, NetworkTopologyBaseNetwork>>(), Arg.Any<object?>(), Arg.Any<CancellationToken>())
            .Returns(new NetworkTopologyBaseNetwork("public.ways", "public.ways_vertices_pgr"));
        session.BeginTransactionAsync(Arg.Any<IsolationLevel>(), Arg.Any<CancellationToken>()).Returns(session);
        return session;
    }

    private static IDatabaseSessionFactory CreateSessionFactory(IDatabaseSession session)
    {
        var factory = Substitute.For<IDatabaseSessionFactory>();
        factory.OpenAsync(Arg.Any<CancellationToken>()).Returns(session);
        return factory;
    }

    private static IJobExecutionContext CreateJobContext()
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-rebuild-1");
        return context;
    }

    private static ExecutionJobRecord CreateJob() => new()
    {
        OperationId = "op-rebuild-1",
        Spec = NetworkTopologyRebuildExecutionSpecBuilder.Build(new NetworkTopologyRebuildJobRequest("road-net-a", 1, 1, 1, 4326)),
        Status = ExecutionJobStatus.Running,
        ClaimedBy = "worker-1",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        AttemptCount = 1,
    };

    private sealed class RebuildStoreState
    {
        public TaskCompletionSource HeartbeatReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteCommitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource HeartbeatRejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HeartbeatResult { get; init; } = true;
        public bool DelayHeartbeatBeforeReject { get; init; }
        public int HeartbeatCalls { get; set; }
        public long LastHeartbeatToken { get; set; }
        public int CompleteCalls { get; set; }
    }

    private sealed class SessionBehavior
    {
        public TaskCompletionSource? Signal { get; init; }
        public bool WaitForCancellation { get; init; }
        public bool SawCancellation { get; set; }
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
