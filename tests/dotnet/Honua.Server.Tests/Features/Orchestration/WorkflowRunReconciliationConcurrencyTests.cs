// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using FluentAssertions.Execution;
using Honua.ControlPlane;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Server.Features.Orchestration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Server.Tests.Features.Orchestration;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.TestInfrastructure)]
public sealed class WorkflowRunReconciliationConcurrencyTests
{
    [IntegrationTest]
    public async Task ReconcileWorkflowRunAsync_OverlappingCallsOnSameEngine_AdmitsOnlyOneReconciler()
    {
        await using var host = new WebAppFixture().WithProductionJobSubstrate()
            .ConfigureWebHost(builder => builder.UseSetting("ConnectionStrings:redis", string.Empty));
        await host.InitializeAsync();
        var durable = host.GetService<IWorkflowRunStore>();
        var run = new WorkflowRun
        {
            RunId = Guid.NewGuid().ToString("N"),
            WorkflowId = Guid.NewGuid().ToString("N"),
            Status = WorkflowRunStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            StepStates = [new WorkflowStepState { StepId = "extract", PlanId = "plan", Status = WorkflowStepStatus.Pending }]
        };
        (await durable.TryCreateAsync(run)).Should().BeTrue();
        var store = new PausedReadStore(durable);
        var engine = new WorkflowOrchestrationEngine(store, new FakeWorkflowDefinitionStore(),
            new FakeWorkflowJobExecutor(), new FakeProgressStore(), TimeProvider.System,
            NullLogger<WorkflowOrchestrationEngine>.Instance);

        var first = engine.ReconcileWorkflowRunAsync(run.RunId);
        try
        {
            await store.FirstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await engine.ReconcileWorkflowRunAsync(run.RunId).WaitAsync(TimeSpan.FromSeconds(10));

            store.ReadCount.Should().Be(1, "an overlapping invocation must not enter the leased reconciliation");
            (await durable.GetAsync(run.RunId))!.Status.Should().Be(WorkflowRunStatus.Pending);
        }
        finally
        {
            store.ResumeFirstRead.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
        }

        (await durable.GetAsync(run.RunId))!.Status.Should().Be(WorkflowRunStatus.Failed,
            "the admitted reconciler finalizes the run whose definition is absent");
    }

    [IntegrationTest]
    public async Task ReconcileWorkflowRunAsync_ExpiredInvocation_CannotWriteOrReleaseSuccessorLease()
    {
        await using var host = new WebAppFixture().WithProductionJobSubstrate()
            .ConfigureWebHost(builder => builder.UseSetting("ConnectionStrings:redis", string.Empty));
        await host.InitializeAsync();
        var durable = host.GetService<IWorkflowRunStore>();
        var run = new WorkflowRun
        {
            RunId = Guid.NewGuid().ToString("N"),
            WorkflowId = Guid.NewGuid().ToString("N"),
            Status = WorkflowRunStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            StepStates = [new WorkflowStepState { StepId = "extract", PlanId = "plan", Status = WorkflowStepStatus.Pending }]
        };
        (await durable.TryCreateAsync(run)).Should().BeTrue();
        var store = new PausedReadStore(durable, pauseSecondRead: true);
        var progress = new FakeProgressStore();
        var engine = new WorkflowOrchestrationEngine(store, new FakeWorkflowDefinitionStore(),
            new FakeWorkflowJobExecutor(), progress, TimeProvider.System,
            NullLogger<WorkflowOrchestrationEngine>.Instance);
        var first = engine.ReconcileWorkflowRunAsync(run.RunId);
        Task? successor = null;
        try
        {
            await store.FirstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var database = host.GetService<ControlPlaneStorage>().Database;
            var expired = await database.ExecuteAsync(async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"UPDATE {database.Table("leases")} SET expires_at = clock_timestamp() - interval '1 second' WHERE lease_key = @key",
                    connection);
                command.Parameters.AddWithValue("key", "workflow-run:" + run.RunId);
                return await command.ExecuteNonQueryAsync(token);
            }, StatementRepeat.NotAfterSend, CancellationToken.None);
            expired.Should().Be(1);

            successor = engine.ReconcileWorkflowRunAsync(run.RunId);
            await store.SecondReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var successorOwner = store.LastAcquiredOwner!;
            store.ResumeFirstRead.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(10));

            using var assertions = new AssertionScope();
            (await durable.RenewLeaseAsync(run.RunId, successorOwner, TimeSpan.FromMinutes(1)))
                .Should().BeTrue("an expired invocation must not release the successor's acquisition");
            (await durable.GetAsync(run.RunId)).Should().BeEquivalentTo(run,
                "the expired invocation must not commit its stale snapshot");
            progress.Snapshot.Should().BeEmpty("uncommitted state must not replace the progress projection");
        }
        finally
        {
            store.ResumeFirstRead.TrySetResult();
            store.ResumeSecondRead.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
            if (successor is not null)
            {
                await successor.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private sealed class PausedReadStore(IWorkflowRunStore inner, bool pauseSecondRead = false) : IWorkflowRunStore
    {
        private int _reads;
        public int ReadCount => Volatile.Read(ref _reads);
        public TaskCompletionSource FirstReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeFirstRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeSecondRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? LastAcquiredOwner { get; private set; }

        public async Task<WorkflowRun?> GetAsync(string runId, CancellationToken cancellationToken = default)
        {
            var run = await inner.GetAsync(runId, cancellationToken);
            var read = Interlocked.Increment(ref _reads);
            if (read == 1)
            {
                FirstReadStarted.TrySetResult();
                await ResumeFirstRead.Task.WaitAsync(cancellationToken);
            }
            else if (read == 2 && pauseSecondRead)
            {
                SecondReadStarted.TrySetResult();
                await ResumeSecondRead.Task.WaitAsync(cancellationToken);
            }
            return run;
        }

        public async Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        {
            var acquired = await inner.TryAcquireLeaseAsync(operationId, ownerId, leaseDuration, cancellationToken);
            if (acquired)
            {
                LastAcquiredOwner = ownerId;
            }
            return acquired;
        }

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => inner.RenewLeaseAsync(operationId, ownerId, leaseDuration, cancellationToken);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
            => inner.ReleaseLeaseAsync(operationId, ownerId, cancellationToken);

        public Task<bool> TryCreateAsync(WorkflowRun run, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => inner.TryCreateAsync(run, ttl, cancellationToken);

        public Task SetAsync(WorkflowRun run, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => inner.SetAsync(run, ttl, cancellationToken);

        public Task<IReadOnlyList<WorkflowRun>> ListActiveAsync(CancellationToken cancellationToken = default)
            => inner.ListActiveAsync(cancellationToken);

        public Task<IReadOnlyList<WorkflowRun>> ListByWorkflowAsync(string workflowId, CancellationToken cancellationToken = default)
            => inner.ListByWorkflowAsync(workflowId, cancellationToken);
    }
}
