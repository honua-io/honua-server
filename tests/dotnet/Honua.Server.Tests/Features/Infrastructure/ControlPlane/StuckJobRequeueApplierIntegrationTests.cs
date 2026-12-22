// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.TestInfrastructure)]
public sealed class StuckJobRequeueApplierIntegrationTests(DatabaseFixtureAdapter database) : IAsyncLifetime
{
    private WebAppFixture? _fixture;

    public async Task InitializeAsync()
    {
        await database.DataSource.ClearJobSubstrateAsync();
        _fixture = new WebAppFixture().WithProductionJobSubstrate();
        await _fixture.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        if (_fixture is not null)
        {
            await _fixture.DisposeAsync();
        }

        await database.DataSource.ClearJobSubstrateAsync();
    }

    [IntegrationTest]
    public async Task ApplyAsync_RequeueStuckJob_RequeuesAuditsAndRejectsRepeat()
    {
        var fixture = _fixture!;
        var jobStore = fixture.GetService<IExecutionJobStore>();
        var jobQueue = fixture.GetService<IJobQueue>();
        var applier = fixture.GetService<IAdminConfigChangeApplier>();
        var now = fixture.GetService<TimeProvider>().GetUtcNow();

        var operationId = $"stuck-requeue-{Guid.NewGuid():N}";
        var seeded = SeededStuckJob(operationId, now);
        (await jobStore.TryCreateAsync(seeded)).Should().BeTrue();

        var payload = OpsActionExecutionPayloads.RequeueStuckJob(operationId);
        var changeId = await applier.ApplyAsync(payload);
        changeId.Should().NotBeNullOrWhiteSpace();

        var updated = await jobStore.GetAsync(operationId);
        updated.Should().NotBeNull();
        updated!.Status.Should().Be(ExecutionJobStatus.Queued);
        updated.ClaimedBy.Should().BeNull();
        updated.ClaimedAt.Should().BeNull();
        updated.LastHeartbeatAt.Should().BeNull();
        updated.NextRetryAt.Should().BeAfter(now);
        updated.ArtifactReferences.Should().Equal("effect:1");

        (await jobQueue.GetQueueDepthAsync()).Should().BeGreaterThanOrEqualTo(1);
        (await CountAuditRowsAsync(changeId!)).Should().Be(1);

        var repeat = () => applier.ApplyAsync(payload);
        await repeat.Should().ThrowAsync<OpsActionException>().WithMessage("*job-not-active*");
        (await CountAuditRowsByActionAsync()).Should().Be(1);
    }

    [IntegrationTest]
    public async Task ApplyAsync_RequeueStuckJob_UnsafeAndInvalidPayloads_FailClosed()
    {
        var fixture = _fixture!;
        var jobStore = fixture.GetService<IExecutionJobStore>();
        var applier = fixture.GetService<IAdminConfigChangeApplier>();
        var now = fixture.GetService<TimeProvider>().GetUtcNow();

        var cancelledId = $"stuck-cancel-{Guid.NewGuid():N}";
        var cancelled = SeededStuckJob(cancelledId, now) with { CancellationRequestedAt = now.AddMinutes(-1) };
        (await jobStore.TryCreateAsync(cancelled)).Should().BeTrue();

        var cancelledAttempt = () => applier.ApplyAsync(OpsActionExecutionPayloads.RequeueStuckJob(cancelledId));
        await cancelledAttempt.Should().ThrowAsync<OpsActionException>().WithMessage("*cancellation-requested*");
        (await jobStore.GetAsync(cancelledId))!.Status.Should().Be(ExecutionJobStatus.Running);

        var exhaustedId = $"stuck-exhaust-{Guid.NewGuid():N}";
        var exhausted = SeededStuckJob(exhaustedId, now) with { AttemptCount = 3 };
        (await jobStore.TryCreateAsync(exhausted)).Should().BeTrue();

        var exhaustedAttempt = () => applier.ApplyAsync(OpsActionExecutionPayloads.RequeueStuckJob(exhaustedId));
        await exhaustedAttempt.Should().ThrowAsync<OpsActionException>().WithMessage("*retry-budget-exhausted*");
        (await jobStore.GetAsync(exhaustedId))!.Status.Should().Be(ExecutionJobStatus.Running);

        var mismatch = () => applier.ApplyAsync(
            """{"action":"jobs.requeue_stuck","target":"job-a","params":{"operationId":"job-b"}}""");
        await mismatch.Should().ThrowAsync<OpsActionException>();

        var extraParam = () => applier.ApplyAsync(
            """{"action":"jobs.requeue_stuck","params":{"operationId":"job-a","force":true}}""");
        await extraParam.Should().ThrowAsync<OpsActionException>();
    }

    private static ExecutionJobRecord SeededStuckJob(string operationId, DateTimeOffset now)
        => new()
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Running,
            Version = 1,
            AttemptCount = 1,
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-20),
            ClaimedBy = "worker-stale",
            ClaimedAt = now.AddMinutes(-20),
            LastHeartbeatAt = now.AddMinutes(-20),
            CommittedEffectReferences = ["effect:1"],
            HeartbeatPolicy = new JobHeartbeatPolicy { Timeout = TimeSpan.FromMinutes(5) },
            TimeoutPolicy = new JobTimeoutPolicy { MaxDuration = TimeSpan.FromHours(2) },
            RetryPolicy = new JobRetryPolicy { MaxAttempts = 3, BaseDelay = TimeSpan.FromMinutes(5) },
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Kind = ExecutionJobKind.Geoprocessing,
                Backend = LocalBatchComputeBackend.BackendId,
                WorkloadName = "buffer",
            },
        };

    private async Task<long> CountAuditRowsAsync(string correlationId)
    {
        var dataSource = _fixture!.GetService<NpgsqlDataSource>();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM honua.audit_log WHERE action = @action AND correlation_id = @correlation_id",
            connection);
        command.Parameters.AddWithValue("action", OpsActionNames.RequeueStuckJob);
        command.Parameters.AddWithValue("correlation_id", correlationId);
        var count = await command.ExecuteScalarAsync();
        return count is long value ? value : 0;
    }

    private async Task<long> CountAuditRowsByActionAsync()
    {
        var dataSource = _fixture!.GetService<NpgsqlDataSource>();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM honua.audit_log WHERE action = @action",
            connection);
        command.Parameters.AddWithValue("action", OpsActionNames.RequeueStuckJob);
        var count = await command.ExecuteScalarAsync();
        return count is long value ? value : 0;
    }
}
