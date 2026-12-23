// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
[Collection("Database")]
public sealed class OpsHeartbeatTests : IAsyncLifetime
{
    private readonly PostgresFixture _postgres = new();

    public Task InitializeAsync() => _postgres.InitializeAsync();

    public Task DisposeAsync() => _postgres.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_ConcurrentReplicasAndRestart_OnlyOneHeartbeatPerLeaseWindow()
    {
        var stack = $"heartbeat-{Guid.NewGuid():N}";
        var publisher = new RecordingPublisher();
        var store = CreateStore();

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            new OpsHeartbeatCoordinator(store, publisher).PublishAsync(stack, CancellationToken.None)));
        await new OpsHeartbeatCoordinator(CreateStore(), publisher).PublishAsync(stack, CancellationToken.None);

        publisher.Count.Should().Be(1);
        await ExpireLeaseAsync(stack);
        await new OpsHeartbeatCoordinator(CreateStore(), publisher).PublishAsync(stack, CancellationToken.None);
        publisher.Count.Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_DifferentStacks_HaveIndependentHeartbeatWindows()
    {
        var publisher = new RecordingPublisher();
        var coordinator = new OpsHeartbeatCoordinator(CreateStore(), publisher);

        await coordinator.PublishAsync($"heartbeat-{Guid.NewGuid():N}", CancellationToken.None);
        await coordinator.PublishAsync($"heartbeat-{Guid.NewGuid():N}", CancellationToken.None);

        publisher.Count.Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_PublicationFails_ReleasesLeaseSoRetryCanPublish()
    {
        var stack = $"heartbeat-{Guid.NewGuid():N}";
        var publisher = new RecordingPublisher { Fail = true };
        var publish = () => new OpsHeartbeatCoordinator(CreateStore(), publisher)
            .PublishAsync(stack, CancellationToken.None);

        await publish.Should().ThrowAsync<InvalidOperationException>();
        publisher.Fail = false;
        await new OpsHeartbeatCoordinator(CreateStore(), publisher).PublishAsync(stack, CancellationToken.None);

        publisher.Count.Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_NotReadyReplicaReportsFirst_ReadyReplicaStillPublishesItsHeartbeat()
    {
        var stack = $"heartbeat-{Guid.NewGuid():N}";
        var publisher = new RecordingPublisher();
        await using var notReady = new OpsHeartbeatReplica(CreateStore(), publisher) { IsReady = false };
        await using var ready = new OpsHeartbeatReplica(CreateStore(), publisher);

        await notReady.PublishAsync(stack);
        await ready.PublishAsync(stack);

        publisher.ReportedReadiness.Should().Equal(false, true);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_EveryReplicaNotReady_OneOfThemReportsTheStackNotReadyPerWindow()
    {
        var stack = $"heartbeat-{Guid.NewGuid():N}";
        var publisher = new RecordingPublisher();
        await using var first = new OpsHeartbeatReplica(CreateStore(), publisher) { IsReady = false };
        await using var second = new OpsHeartbeatReplica(CreateStore(), publisher) { IsReady = false };

        await first.PublishAsync(stack);
        await second.PublishAsync(stack);
        await ExpireLeaseAsync($"{stack}:not-ready");
        await second.PublishAsync(stack);

        publisher.ReportedReadiness.Should().Equal(false, false);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_NotReadyReplicaBesideAReadyOne_ReportsOnlyItsFailedMigration()
    {
        var stack = $"heartbeat-{Guid.NewGuid():N}";
        var publisher = new RecordingPublisher();
        await using var ready = new OpsHeartbeatReplica(CreateStore(), publisher);
        await using var starting = new OpsHeartbeatReplica(CreateStore(), publisher) { IsReady = false };
        await using var failed = new OpsHeartbeatReplica(CreateStore(), publisher) { IsReady = false };
        failed.Migrations.MarkFailed("schema");
        await ready.PublishAsync(stack);
        await ExpireLeaseAsync(stack);

        await starting.PublishAsync(stack);
        publisher.Reports.Should().ContainSingle("the ready replica speaks for the stack");
        await ExpireLeaseAsync($"{stack}:not-ready");
        await failed.PublishAsync(stack);
        await ready.PublishAsync(stack);

        publisher.ReportedReadiness.Should().Equal(true, null, true);
        publisher.Reports[1].MigrationFailed.Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_LastReadyReplicaIsGone_NotReadyReplicaReportsTheStackNotReady()
    {
        var stack = $"heartbeat-{Guid.NewGuid():N}";
        var publisher = new RecordingPublisher();
        await using var replica = new OpsHeartbeatReplica(CreateStore(), publisher);
        await using var other = new OpsHeartbeatReplica(CreateStore(), publisher) { IsReady = false };
        await replica.PublishAsync(stack);
        await ExpireLeaseAsync($"{stack}:ready-task");

        await other.PublishAsync(stack);

        publisher.ReportedReadiness.Should().Equal(true, false);
    }

    private PostgresExecutionJobStore CreateStore() => new(
        new JobStoreDatabase(_postgres.DataSource),
        Options.Create(new JobStoreOptions()),
        NullLogger<PostgresExecutionJobStore>.Instance);

    private async Task ExpireLeaseAsync(string stack)
    {
        await using var command = _postgres.DataSource.CreateCommand(
            "UPDATE honua.leases SET expires_at = now() - interval '1 second' WHERE lease_key = @key");
        command.Parameters.AddWithValue("key", $"ops-heartbeat:{stack}");
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private sealed class RecordingPublisher : IOpsHeartbeatPublisher
    {
        private int _count;
        internal bool Fail { get; set; }
        internal List<OpsHeartbeatHealthMetrics> Reports { get; } = [];
        internal IEnumerable<bool?> ReportedReadiness => Reports.Select(report => report.ReadinessHealthy);
        public int Count => Volatile.Read(ref _count);

        public Task PublishAsync(string stackName, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            if (Fail)
            {
                throw new InvalidOperationException("CloudWatch unavailable");
            }

            return Task.CompletedTask;
        }

        public Task PublishAsync(string stackName, OpsHeartbeatHealthMetrics metrics, CancellationToken cancellationToken)
        {
            Reports.Add(metrics);
            return Task.CompletedTask;
        }
    }
}
