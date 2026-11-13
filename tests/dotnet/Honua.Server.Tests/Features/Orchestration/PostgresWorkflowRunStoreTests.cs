// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Orchestration;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresWorkflowRunStoreTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task TryCreateAsync_Twice_SecondIsRefused()
    {
        await using var harness = await CreateHarnessAsync();
        var run = Run(WorkflowRunStatus.Running);

        (await harness.CreateWorkflowRunStore().TryCreateAsync(run)).Should().BeTrue();
        (await harness.CreateWorkflowRunStore().TryCreateAsync(run with { ErrorMessage = "second" })).Should().BeFalse();

        (await harness.CreateWorkflowRunStore().GetAsync(run.RunId))!.ErrorMessage.Should().BeNull();
    }

    [IntegrationTest]
    public async Task ListActiveAsync_KeepsACancelledRunUntilEveryStepIsTerminal()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateWorkflowRunStore();
        var run = Run(WorkflowRunStatus.Cancelled);
        await store.TryCreateAsync(run);

        (await store.ListActiveAsync()).Should().Contain(active => active.RunId == run.RunId);

        await store.SetAsync(run with { StepStates = [Step(WorkflowStepStatus.Cancelled)] });
        (await store.ListActiveAsync()).Should().NotContain(active => active.RunId == run.RunId);
        (await store.ListByWorkflowAsync(run.WorkflowId)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task DeleteExpiredAsync_RemovesOnlyExpiredCompleteRuns()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateWorkflowRunStore();
        var running = Run(WorkflowRunStatus.Running);
        var succeeded = Run(WorkflowRunStatus.Succeeded) with { StepStates = [Step(WorkflowStepStatus.Succeeded)] };
        await store.TryCreateAsync(running, TimeSpan.Zero);
        await store.TryCreateAsync(succeeded, TimeSpan.Zero);

        (await store.GetAsync(succeeded.RunId)).Should().BeNull("an expired complete run is gone before it is swept");
        (await store.DeleteExpiredAsync(batchSize: 100, CancellationToken.None)).Should().BeGreaterThanOrEqualTo(1);

        (await store.GetAsync(running.RunId)).Should().NotBeNull();
        (await store.TryCreateAsync(succeeded)).Should().BeTrue();
    }

    [IntegrationTest]
    public async Task WriteAsync_WithoutExplicitTtl_UsesConfiguredWorkflowRunRetention()
    {
        await using var harness = await CreateHarnessAsync();
        harness.Retention.WorkflowRuns = TimeSpan.FromDays(30);
        var store = harness.CreateWorkflowRunStore();
        var run = Run(WorkflowRunStatus.Succeeded) with { StepStates = [Step(WorkflowStepStatus.Succeeded)] };

        await store.TryCreateAsync(run);
        (await RemainingRetentionAsync()).Should().BeCloseTo(TimeSpan.FromDays(30), TimeSpan.FromSeconds(10));

        harness.Retention.WorkflowRuns = TimeSpan.FromDays(14);
        await store.SetAsync(run);
        (await RemainingRetentionAsync()).Should().BeCloseTo(TimeSpan.FromDays(14), TimeSpan.FromSeconds(10));

        await store.SetAsync(run, TimeSpan.FromHours(2));
        (await RemainingRetentionAsync()).Should().BeCloseTo(TimeSpan.FromHours(2), TimeSpan.FromSeconds(10));

        Task<TimeSpan> RemainingRetentionAsync() => harness.ScalarAsync<TimeSpan>(
            $"SELECT expires_at - now() FROM {harness.Table("workflow_runs")} WHERE run_id = @run_id",
            new NpgsqlParameter("run_id", run.RunId));
    }

    [IntegrationTest]
    public async Task TryAcquireLeaseAsync_SecondOwner_IsRefusedUntilRelease()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateWorkflowRunStore();
        var runId = $"run-{Guid.NewGuid():N}";

        (await store.TryAcquireLeaseAsync(runId, "node-a", TimeSpan.FromMinutes(1))).Should().BeTrue();
        (await harness.CreateWorkflowRunStore().TryAcquireLeaseAsync(runId, "node-b", TimeSpan.FromMinutes(1))).Should().BeFalse();

        await store.ReleaseLeaseAsync(runId, "node-a");
        (await harness.CreateWorkflowRunStore().TryAcquireLeaseAsync(runId, "node-b", TimeSpan.FromMinutes(1))).Should().BeTrue();
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresWorkflowRunStoreTests));

    private static WorkflowStepState Step(WorkflowStepStatus status) => new()
    {
        StepId = "step",
        PlanId = "plan",
        Status = status
    };

    private static WorkflowRun Run(WorkflowRunStatus status)
    {
        var now = DateTimeOffset.UtcNow;
        return new WorkflowRun
        {
            RunId = $"run-{Guid.NewGuid():N}",
            WorkflowId = $"wf-{Guid.NewGuid():N}",
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
            StepStates = [Step(WorkflowStepStatus.Running)]
        };
    }
}
