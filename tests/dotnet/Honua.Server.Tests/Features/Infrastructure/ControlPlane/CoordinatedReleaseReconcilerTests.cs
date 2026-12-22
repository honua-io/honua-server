// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class CoordinatedReleaseReconcilerTests
{
    [UnitTest]
    public async Task SRV_INF_016_ApproveGate_DuringRollback_IsRejectedWithoutChangingState()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);
        var rollingBack = operation with
        {
            Status = WorkflowOperationStatus.RollbackRequested,
            CoordinatedRelease = operation.CoordinatedRelease! with
            {
                CurrentStep = CoordinatedReleaseStep.RollingBack
            }
        };
        await store.SetAsync(rollingBack);
        var service = new CoordinatedReleaseControlService([(IWorkflowOperationStore)store]);

        var approve = () => service.ApproveGateAsync(
            operation.OperationId,
            CoordinatedReleaseStep.MetadataAndSchema,
            "operator",
            "stale approval");

        await approve.Should().ThrowAsync<InvalidOperationException>();
        var persisted = await store.GetAsync(operation.OperationId);
        persisted!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        persisted.CoordinatedRelease!.CurrentStep.Should().Be(CoordinatedReleaseStep.RollingBack);
    }

    [Fact]
    public async Task Reconcile_HappyPath_OrdersContainerThenDbMetadataThenPromotes()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);

        var container = new FakeContainerStep();
        var metadata = new FakeMetadataStep();
        var reconciler = CreateReconciler(store, container, metadata);

        // Auto-approve both gates as soon as the conductor parks at them.
        var final = await DriveAsync(store, operation.OperationId, reconciler, autoApprove: true);

        final.Status.Should().Be(WorkflowOperationStatus.Succeeded);
        final.CoordinatedRelease!.CurrentStep.Should().Be(CoordinatedReleaseStep.Complete);

        // Container ran before metadata; neither was rolled back.
        container.StartCalls.Should().Be(1);
        container.RollbackCalls.Should().Be(0);
        metadata.StartCalls.Should().Be(1);
        metadata.RollbackCalls.Should().Be(0);
        container.StartedAtTicks.Should().BeLessThan(metadata.StartedAtTicks);

        var steps = final.CoordinatedRelease.Steps;
        steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().Be(CoordinatedReleaseStepStatus.Succeeded);
        steps.Single(s => s.Step == CoordinatedReleaseStep.MetadataAndSchema).Status
            .Should().Be(CoordinatedReleaseStepStatus.Succeeded);
        steps.Single(s => s.Step == CoordinatedReleaseStep.Promote).Status
            .Should().Be(CoordinatedReleaseStepStatus.Succeeded);
    }

    [UnitTest]
    public async Task Reconcile_ContainerRolledBackDuringItsObservationWindow_UnwindsInsteadOfPromoting()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);
        var container = new FakeContainerStep { ObserveOutcome = CoordinatedStepOutcome.Observing };
        var metadata = new FakeMetadataStep();
        var reconciler = CreateReconciler(store, container, metadata);

        var held = await DriveAsync(store, operation.OperationId, reconciler, autoApprove: true);
        container.ObserveOutcome = CoordinatedStepOutcome.RolledBack;
        var final = await DriveAsync(store, operation.OperationId, reconciler, autoApprove: true);

        held.Status.Should().Be(WorkflowOperationStatus.Reconciling, "promotion waits for the container's observation window");
        held.CoordinatedRelease!.CurrentStep.Should().Be(CoordinatedReleaseStep.Smoke);
        final.Status.Should().Be(WorkflowOperationStatus.RolledBack);
        metadata.RollbackCalls.Should().Be(1, "the metadata applied on top of the rolled-back container is unwound");
        container.RollbackCalls.Should().Be(0, "the container child already rolled itself back");
    }

    [Fact]
    public async Task Reconcile_ContainerSwapGate_HoldsUntilApproved()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);

        var container = new FakeContainerStep();
        var reconciler = CreateReconciler(store, container, new FakeMetadataStep());

        // Drive without approving: the conductor must park at the container-swap gate.
        for (var i = 0; i < 6; i++)
        {
            await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);
        }

        var parked = await store.GetAsync(operation.OperationId);
        parked!.Status.Should().Be(WorkflowOperationStatus.AwaitingApproval);
        parked.CoordinatedRelease!.CurrentStep.Should().Be(CoordinatedReleaseStep.ContainerRollout);
        container.StartCalls.Should().Be(0, "the rollout must not submit before the gate is approved");

        parked.CoordinatedRelease.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().Be(CoordinatedReleaseStepStatus.AwaitingApproval);
    }

    [Fact]
    public async Task Reconcile_FaultInContainerStep_RollsBackNothingDownstream()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);

        var container = new FakeContainerStep { ObserveOutcome = CoordinatedStepOutcome.Failed };
        var metadata = new FakeMetadataStep();
        var reconciler = CreateReconciler(store, container, metadata);

        var final = await DriveAsync(store, operation.OperationId, reconciler, autoApprove: true);

        final.Status.Should().Be(WorkflowOperationStatus.RolledBack);
        // Container started then failed and was unwound; metadata never started.
        container.StartCalls.Should().Be(1);
        container.RollbackCalls.Should().Be(1);
        metadata.StartCalls.Should().Be(0);
        metadata.RollbackCalls.Should().Be(0);
    }

    [Fact]
    public async Task Reconcile_FaultInMetadataStep_UnwindsMetadataThenContainerInReverse()
    {
        // Fault-injection / rollback proof: a fault at the DB-schema + metadata step (the
        // safe-rollback path) must trigger ONE coordinated rollback that unwinds BOTH completed
        // reversible steps in reverse order — metadata/schema first (reactivate prior revision + inverse
        // script), then the already-promoted container rollout (deploy rollback).
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);

        var container = new FakeContainerStep();
        var metadata = new FakeMetadataStep { ObserveOutcome = CoordinatedStepOutcome.Failed };
        var reconciler = CreateReconciler(store, container, metadata);

        var final = await DriveAsync(store, operation.OperationId, reconciler, autoApprove: true);

        final.Status.Should().Be(WorkflowOperationStatus.RolledBack);
        final.CoordinatedRelease!.CurrentStep.Should().Be(CoordinatedReleaseStep.Failed);

        // Both reversible steps ran and were unwound; the unwind order is metadata-before-container.
        container.StartCalls.Should().Be(1);
        metadata.StartCalls.Should().Be(1);
        metadata.RollbackCalls.Should().Be(1);
        container.RollbackCalls.Should().Be(1);
        metadata.RolledBackAtTicks.Should().BeLessThan(container.RolledBackAtTicks);

        final.CoordinatedRelease.Steps.Single(s => s.Step == CoordinatedReleaseStep.MetadataAndSchema).Status
            .Should().Be(CoordinatedReleaseStepStatus.RolledBack);
        final.CoordinatedRelease.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().Be(CoordinatedReleaseStepStatus.RolledBack);
    }

    [Fact]
    public async Task Reconcile_MidUnwind_ContainerRollbackThrowsAfterMetadataReverted_SplitBrainEscalatesToManualIntervention()
    {
        // Failure-of-failure: the unwind order is metadata-first, container-second. If the
        // METADATA unwind succeeds (prior revision + inverse script applied) but the subsequent
        // CONTAINER rollback THROWS, the coordinated release is split-brained — metadata is reverted
        // but the new container image is still live. The conductor must escalate to
        // ManualInterventionRequired and the ledger must reflect the split state (metadata RolledBack,
        // container NOT RolledBack) so an operator can finish the unwind by hand.
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);

        var container = new FakeContainerStep { ThrowOnRollback = true };
        var metadata = new FakeMetadataStep { ObserveOutcome = CoordinatedStepOutcome.Failed };
        var reconciler = CreateReconciler(store, container, metadata);

        // Drive manually: the container rollback throws mid-unwind. The conductor persists a terminal
        // ManualInterventionRequired (mirroring the background service's catch) and then rethrows, so
        // the throw is expected on the cycle that attempts the container rollback. The store still
        // reflects the escalated, split-brain state.
        var final = await DriveUntilTerminalToleratingThrowAsync(store, operation.OperationId, reconciler);

        final.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        final.CoordinatedRelease!.CurrentStep.Should().Be(CoordinatedReleaseStep.Failed);

        // Metadata was unwound; the container rollback was attempted but threw.
        metadata.RollbackCalls.Should().Be(1, "the metadata step unwinds first and succeeds");
        container.RollbackCalls.Should().Be(1, "the container rollback is attempted second and throws");

        // Ledger reflects the split: metadata reverted, container still live (not rolled back).
        var metadataState = final.CoordinatedRelease.Steps.Single(s => s.Step == CoordinatedReleaseStep.MetadataAndSchema);
        var containerState = final.CoordinatedRelease.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout);
        metadataState.Status.Should().Be(CoordinatedReleaseStepStatus.RolledBack);
        containerState.Status.Should().NotBe(
            CoordinatedReleaseStepStatus.RolledBack,
            "the container rollback threw, so it must not be recorded as rolled back");
    }

    [Fact]
    public async Task Reconcile_RestartWhileContainerRollbackPending_WaitsForChildAndDoesNotRequestTwice()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);
        var container = new FakeContainerStep { RollbackPollsBeforeTerminal = 2 };
        var metadata = new FakeMetadataStep { ObserveOutcome = CoordinatedStepOutcome.Failed };
        var reconciler = CreateReconciler(store, container, metadata);

        WorkflowOperationRecord? pending = null;
        for (var i = 0; i < 30; i++)
        {
            await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);
            pending = await store.GetAsync(operation.OperationId);
            if (pending!.Status == WorkflowOperationStatus.AwaitingApproval)
            {
                await CoordinatedGateTestApproval.ApproveAsync(store, pending);
            }

            var containerState = pending.CoordinatedRelease!.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout);
            if (containerState.Status == CoordinatedReleaseStepStatus.RollbackRequested)
            {
                break;
            }
        }

        var pendingAfterDrive = pending ?? throw new InvalidOperationException("The coordinated release did not produce a pending operation.");
        pendingAfterDrive.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        pendingAfterDrive.CoordinatedRelease!.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().Be(CoordinatedReleaseStepStatus.RollbackRequested);
        container.RollbackCalls.Should().Be(1);

        var restarted = CreateReconciler(store, container, metadata);
        var final = await DriveAsync(store, operation.OperationId, restarted, autoApprove: true);

        final.Status.Should().Be(WorkflowOperationStatus.RolledBack);
        container.RollbackCalls.Should().Be(1, "restart must observe the existing child rollback rather than request it again");
        container.ObserveRollbackCalls.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Reconcile_ChildReportsWrongRolledBackRevision_EscalatesParent()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);
        var container = new FakeContainerStep { RolledBackRevision = "honua/server:wrong" };
        var metadata = new FakeMetadataStep { ObserveOutcome = CoordinatedStepOutcome.Failed };
        var reconciler = CreateReconciler(store, container, metadata);

        var final = await DriveAsync(store, operation.OperationId, reconciler, autoApprove: true);

        final.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        final.ErrorMessage.Should().Contain("expected prior image");
        final.CoordinatedRelease!.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().Be(CoordinatedReleaseStepStatus.RollbackRequested);
    }

    [Fact]
    public async Task Reconcile_AutomaticallyRolledBackChildWithWrongRevision_EscalatesParent()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);
        var container = new FakeContainerStep
        {
            ObserveOutcome = CoordinatedStepOutcome.RolledBack,
            RolledBackRevision = "honua/server:wrong"
        };
        var reconciler = CreateReconciler(store, container, new FakeMetadataStep());

        var final = await DriveAsync(store, operation.OperationId, reconciler, autoApprove: true);

        final.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        final.ErrorMessage.Should().Contain("expected prior image");
        container.RollbackCalls.Should().Be(0, "an already-rolled-back child must not receive a second rollback request");
    }

    [Fact]
    public async Task Reconcile_ContainerRollbackRequestRace_DoesNotWaitOnSucceededChild()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);
        var container = new FakeContainerStep { RollbackOutcome = CoordinatedStepOutcome.Succeeded };
        var metadata = new FakeMetadataStep { ObserveOutcome = CoordinatedStepOutcome.Failed };
        var reconciler = CreateReconciler(store, container, metadata);

        var final = await DriveAsync(store, operation.OperationId, reconciler, autoApprove: true);

        final.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        final.ErrorMessage.Should().Contain("lost a concurrency race");
        final.CoordinatedRelease!.Steps.Single(s => s.Step == CoordinatedReleaseStep.ContainerRollout).Status
            .Should().NotBe(CoordinatedReleaseStepStatus.RolledBack);
        container.RollbackCalls.Should().Be(1);
    }

    // ---- helpers ---------------------------------------------------------

    [UnitTheory]
    [InlineData(CoordinatedReleaseStep.ContainerRollout, 1)]
    [InlineData(CoordinatedReleaseStep.MetadataAndSchema, 1)]
    [InlineData(CoordinatedReleaseStep.ContainerRollout, 3)]
    [InlineData(CoordinatedReleaseStep.MetadataAndSchema, 3)]
    public async Task Reconcile_ChildStartLosesCasToRollback_RetainsTheChildForCompensation(CoordinatedReleaseStep gate, int conflicts)
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);
        operation = operation with
        {
            Status = WorkflowOperationStatus.AwaitingApproval,
            CoordinatedRelease = operation.CoordinatedRelease! with { CurrentStep = gate },
        };
        await store.SetAsync(operation);
        await CoordinatedGateTestApproval.ApproveAsync(store, operation);
        store.RollbackConflictsRemaining = conflicts;
        var container = new FakeContainerStep();
        var metadata = new FakeMetadataStep();
        var reconciler = CreateReconciler(store, container, metadata);

        if (conflicts < 3) await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);
        else await Assert.ThrowsAnyAsync<InvalidOperationException>(() => reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId));

        var checkpoint = (await store.GetAsync(operation.OperationId))!;
        checkpoint.Status.Should().Be(conflicts < 3 ? WorkflowOperationStatus.RollbackRequested : WorkflowOperationStatus.ManualInterventionRequired);
        checkpoint.CoordinatedRelease!.CurrentStep.Should().Be(conflicts < 3 ? CoordinatedReleaseStep.RollingBack : CoordinatedReleaseStep.Failed);
        (gate == CoordinatedReleaseStep.ContainerRollout ? checkpoint.CoordinatedRelease.ContainerOperationId
            : checkpoint.CoordinatedRelease.MetadataOperationId).Should().Be(gate == CoordinatedReleaseStep.ContainerRollout
                ? "deploy-child" : "metadata-child");
        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);
        (gate == CoordinatedReleaseStep.ContainerRollout ? container.RollbackCalls : metadata.RollbackCalls).Should().Be(conflicts < 3 ? 1 : 0);
        (gate == CoordinatedReleaseStep.ContainerRollout ? container.StartCalls : metadata.StartCalls).Should().Be(1);
    }

    [UnitTest]
    public async Task Reconcile_ContainerBaselineRecordedAfterStart_ObservesTheClaimedChildWithoutAnotherReview()
    {
        var store = new InMemoryWorkflowOperationStore();
        var operation = await CreateAsync(store);
        operation = operation with
        {
            Status = WorkflowOperationStatus.AwaitingApproval,
            CoordinatedRelease = operation.CoordinatedRelease! with { CurrentStep = CoordinatedReleaseStep.ContainerRollout },
        };
        await store.SetAsync(operation);
        await CoordinatedGateTestApproval.ApproveAsync(store, operation);
        var container = new FakeContainerStep { PriorRevision = "observed-baseline" };
        var reconciler = CreateReconciler(store, container, new FakeMetadataStep());

        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);
        await reconciler.ReconcileCoordinatedReleaseAsync(operation.OperationId);

        var progressed = (await store.GetAsync(operation.OperationId))!;
        progressed.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        progressed.CoordinatedRelease!.CurrentStep.Should().Be(CoordinatedReleaseStep.MetadataAndSchema);
        container.StartCalls.Should().Be(1);
    }

    private static CoordinatedReleaseReconciler CreateReconciler(
        IWorkflowOperationStore store,
        ICoordinatedContainerStepExecutor container,
        ICoordinatedMetadataStepExecutor metadata)
        => new(store, container, metadata, NullLogger<CoordinatedReleaseReconciler>.Instance);

    private static async Task<WorkflowOperationRecord> CreateAsync(InMemoryWorkflowOperationStore store)
    {
        var service = new CoordinatedReleaseControlService(new[] { (IWorkflowOperationStore)store });
        return await service.CreateAsync(
            new CoordinatedReleaseContainerSpec
            {
                TargetId = "prod-ecs",
                DesiredImage = "honua/server:v21",
                CurrentImage = "honua/server:v20",
                RequiresExplicitApproval = true
            },
            BuildMetadataPlan(),
            targetEnvironment: "production",
            requestedBy: "operator",
            reason: "Demo C coordinated upgrade",
            idempotencyKey: null,
            correlationId: null);
    }

    private static MetadataReleaseExecutionPlan BuildMetadataPlan()
        => new()
        {
            PackageId = $"pkg-democ-{Guid.NewGuid():N}",
            TargetEnvironment = "production",
            ResourceSemanticId = "parcels",
            NewFieldName = "owner_email",
            Script = new MetadataReleaseScript
            {
                ScriptId = "add-owner-email",
                Reversible = true,
                ForwardOperations =
                [
                    new MetadataReleaseScriptOperation
                    {
                        Kind = MetadataReleaseScriptOperationKind.AddColumn,
                        ResourceSemanticId = "parcels",
                        FieldName = "owner_email",
                        FieldType = "String",
                        Nullable = true
                    }
                ]
            }
        };

    private static async Task<WorkflowOperationRecord> DriveAsync(
        InMemoryWorkflowOperationStore store,
        string operationId,
        CoordinatedReleaseReconciler reconciler,
        bool autoApprove)
    {
        for (var i = 0; i < 40; i++)
        {
            await reconciler.ReconcileCoordinatedReleaseAsync(operationId);
            var op = await store.GetAsync(operationId);
            if (op is null)
            {
                break;
            }

            if (autoApprove && op.Status == WorkflowOperationStatus.AwaitingApproval)
            {
                await CoordinatedGateTestApproval.ApproveAsync(store, op);
                continue;
            }

            if (op.Status is WorkflowOperationStatus.Succeeded
                or WorkflowOperationStatus.Failed
                or WorkflowOperationStatus.RolledBack
                or WorkflowOperationStatus.ManualInterventionRequired)
            {
                return op;
            }
        }

        return (await store.GetAsync(operationId))!;
    }

    private static async Task<WorkflowOperationRecord> DriveUntilTerminalToleratingThrowAsync(
        InMemoryWorkflowOperationStore store,
        string operationId,
        CoordinatedReleaseReconciler reconciler)
    {
        for (var i = 0; i < 40; i++)
        {
            try
            {
                await reconciler.ReconcileCoordinatedReleaseAsync(operationId);
            }
            catch (InvalidOperationException)
            {
                // The conductor persists the terminal escalation before rethrowing the unwind fault;
                // mirror the background service which logs and continues.
            }

            var op = await store.GetAsync(operationId);
            if (op is null)
            {
                break;
            }

            if (op.Status == WorkflowOperationStatus.AwaitingApproval)
            {
                await CoordinatedGateTestApproval.ApproveAsync(store, op);
                continue;
            }

            if (op.Status is WorkflowOperationStatus.Succeeded
                or WorkflowOperationStatus.Failed
                or WorkflowOperationStatus.RolledBack
                or WorkflowOperationStatus.ManualInterventionRequired)
            {
                return op;
            }
        }

        return (await store.GetAsync(operationId))!;
    }

    // ---- fakes -----------------------------------------------------------

    private sealed class FakeContainerStep : ICoordinatedContainerStepExecutor
    {
        private bool _rollbackRequested;
        public int StartCalls { get; private set; }
        public int RollbackCalls { get; private set; }
        public long StartedAtTicks { get; private set; }
        public long RolledBackAtTicks { get; private set; }
        public CoordinatedStepOutcome ObserveOutcome { get; set; } = CoordinatedStepOutcome.Succeeded;
        public bool ThrowOnRollback { get; init; }
        public int RollbackPollsBeforeTerminal { get; init; }
        public int ObserveRollbackCalls { get; private set; }
        public string? PriorRevision { get; init; }
        public string RolledBackRevision { get; init; } = "honua/server:v20";
        public CoordinatedStepOutcome RollbackOutcome { get; init; } = CoordinatedStepOutcome.Pending;

        public Task<CoordinatedStepResult> StartAsync(CoordinatedReleaseContext context, WorkflowOperationRecord operation, CancellationToken cancellationToken = default)
        {
            StartCalls++;
            StartedAtTicks = DateTime.UtcNow.Ticks + StartCalls;
            return Task.FromResult(new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Pending,
                ChildOperationId = "deploy-child",
                ExpectedRevision = PriorRevision,
                Detail = "container submitted"
            });
        }

        public Task<CoordinatedStepResult> ObserveAsync(string childOperationId, CancellationToken cancellationToken = default)
        {
            if (_rollbackRequested)
            {
                ObserveRollbackCalls++;
                return Task.FromResult(new CoordinatedStepResult
                {
                    Outcome = ObserveRollbackCalls <= RollbackPollsBeforeTerminal
                        ? CoordinatedStepOutcome.Pending
                        : CoordinatedStepOutcome.RolledBack,
                    ChildOperationId = childOperationId,
                    ObservedRevision = RolledBackRevision,
                    Detail = "container rollback observation"
                });
            }

            return Task.FromResult(new CoordinatedStepResult
            {
                Outcome = ObserveOutcome,
                ChildOperationId = childOperationId,
                ObservedRevision = ObserveOutcome == CoordinatedStepOutcome.RolledBack ? RolledBackRevision : null,
                ExpectedRevision = ObserveOutcome == CoordinatedStepOutcome.RolledBack ? "honua/server:v20" : null
            });
        }

        public Task<CoordinatedStepResult> RollbackAsync(string childOperationId, CancellationToken cancellationToken = default)
        {
            RollbackCalls++;
            RolledBackAtTicks = DateTime.UtcNow.Ticks + RollbackCalls;
            if (ThrowOnRollback)
            {
                throw new InvalidOperationException("Container rollback failed: provider deploy-rollback call errored.");
            }

            _rollbackRequested = true;
            return Task.FromResult(new CoordinatedStepResult
            {
                Outcome = RollbackOutcome,
                ChildOperationId = childOperationId,
                Detail = "container rollback requested"
            });
        }
    }

    private sealed class FakeMetadataStep : ICoordinatedMetadataStepExecutor
    {
        private bool _rollbackRequested;
        public int StartCalls { get; private set; }
        public int RollbackCalls { get; private set; }
        public long StartedAtTicks { get; private set; }
        public long RolledBackAtTicks { get; private set; }
        public CoordinatedStepOutcome ObserveOutcome { get; init; } = CoordinatedStepOutcome.Succeeded;

        public Task<CoordinatedStepResult> StartAsync(CoordinatedReleaseContext context, WorkflowOperationRecord operation, CancellationToken cancellationToken = default)
        {
            StartCalls++;
            StartedAtTicks = DateTime.UtcNow.Ticks + 1_000_000 + StartCalls;
            return Task.FromResult(new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Pending,
                ChildOperationId = "metadata-child",
                Detail = "metadata submitted"
            });
        }

        public Task<CoordinatedStepResult> ObserveAsync(string childOperationId, CancellationToken cancellationToken = default)
            => Task.FromResult(new CoordinatedStepResult
            {
                Outcome = _rollbackRequested ? CoordinatedStepOutcome.RolledBack : ObserveOutcome,
                ChildOperationId = childOperationId
            });

        public Task RollbackAsync(string childOperationId, CancellationToken cancellationToken = default)
        {
            RollbackCalls++;
            RolledBackAtTicks = DateTime.UtcNow.Ticks + RollbackCalls;
            _rollbackRequested = true;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryWorkflowOperationStore : IWorkflowOperationStore
    {
        public int RollbackConflictsRemaining { get; set; }
        private readonly ConcurrentDictionary<string, WorkflowOperationRecord> _operations = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _leases = new(StringComparer.Ordinal);

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(_leases.TryAdd(operationId, ownerId));

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(_leases.TryGetValue(operationId, out var currentOwner) && currentOwner == ownerId);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
        {
            _leases.TryRemove(new KeyValuePair<string, string>(operationId, ownerId));
            return Task.CompletedTask;
        }

        public Task<bool> TryCreateAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(_operations.TryAdd(operation.OperationId, operation));

        public Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_operations.TryGetValue(operationId, out var operation) ? operation : null);

        public Task<WorkflowOperationRecord?> GetByMetadataPackageIdAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkflowOperationRecord?>(null);

        public Task SetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _operations[operation.OperationId] = operation;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            if (RollbackConflictsRemaining > 0)
            {
                RollbackConflictsRemaining--;
                var pending = _operations[operation.OperationId];
                _operations[operation.OperationId] = pending with
                {
                    Version = pending.Version + 1,
                    Status = WorkflowOperationStatus.RollbackRequested,
                    CoordinatedRelease = pending.CoordinatedRelease! with { CurrentStep = CoordinatedReleaseStep.RollingBack },
                };
                return Task.FromResult(false);
            }

            if (!_operations.TryGetValue(operation.OperationId, out var current) || current.Version != operation.Version)
                return Task.FromResult(false);
            return Task.FromResult(_operations.TryUpdate(operation.OperationId, operation with { Version = operation.Version + 1 }, current));
        }

        public Task<IReadOnlyList<WorkflowOperationRecord>> ListActiveAsync(WorkflowOperationKind? kind = null, CancellationToken cancellationToken = default)
        {
            var operations = _operations.Values
                .Where(operation => !kind.HasValue || operation.Kind == kind.Value)
                .ToArray();
            return Task.FromResult<IReadOnlyList<WorkflowOperationRecord>>(operations);
        }
    }
}
