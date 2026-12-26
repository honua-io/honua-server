// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class DeployWorkflowReconcilerPostActivationObservationTests
{
    private const string AlarmHoldSince = "deployment.protection.alarm_hold_since";

    private const string AlarmHoldLastSeen = "deployment.protection.alarm_hold_last_seen";

    [UnitTest]
    public async Task Reconcile_HandoffRecommendsRollback_RollsBackAndSettlesAfterRestart()
    {
        var store = new InMemoryWorkflowOperationStore();
        var backend = new RecordingDeployBackend(
            observe: Healthy,
            completeProtection: new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                RollbackRecommended = true,
                Message = "Traffic is already back on stable."
            });
        var operation = await StoreElapsedWindowAsync(store);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var requested = (await store.GetAsync(operation.OperationId))!;
        requested.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        requested.Deploy!.Protection!.Phase.Should().Be(DeployProtectionPhase.Recovering);
        backend.RollbackCalls.Should().Be(1);

        var settled = new RecordingDeployBackend(observe: new DeployObservation { Status = WorkflowOperationStatus.RolledBack });
        await CreateReconciler(store, settled).ReconcileWorkflowOperationAsync(operation.OperationId);

        (await store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.RolledBack);
    }

    [UnitTest]
    public async Task Reconcile_AlarmBlocksHandoffPastLimitAcrossRestart_RollsBackExposedCandidate()
    {
        var store = new InMemoryWorkflowOperationStore();
        var backend = AlarmHeldHandoff();
        var operation = await StoreElapsedWindowAsync(store);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var held = (await store.GetAsync(operation.OperationId))!;
        held.Status.Should().Be(WorkflowOperationStatus.Reconciling, "one failed alarm read must not undo a healthy deploy");
        held.Deploy!.Parameters.Should().ContainKey(AlarmHoldSince);
        held.Deploy.Parameters.Should().ContainKey(AlarmHoldLastSeen);
        backend.RollbackCalls.Should().Be(0);

        await store.SetAsync(HeldSince(held, minutesAgo: 6, lastSeenSecondsAgo: 15));
        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        (await store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        backend.RollbackCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task Reconcile_AlarmBlocksHandoffAfterReadGap_RestartsHoldClock()
    {
        var store = new InMemoryWorkflowOperationStore();
        var backend = AlarmHeldHandoff();
        var operation = HeldSince(ExposedWithElapsedWindow(), minutesAgo: 6, lastSeenSecondsAgo: 120);
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var held = (await store.GetAsync(operation.OperationId))!;
        held.Status.Should().Be(WorkflowOperationStatus.Reconciling, "a gap between failed reads must restart the hold clock");
        backend.RollbackCalls.Should().Be(0);
        DateTimeOffset.Parse(held.Deploy!.Parameters[AlarmHoldSince], CultureInfo.InvariantCulture)
            .Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
        held.Deploy.Parameters.Should().ContainKey(AlarmHoldLastSeen);
    }

    [UnitTest]
    public async Task Reconcile_AlarmBlocksHandoffWithoutLastSeen_RestartsHoldClock()
    {
        var store = new InMemoryWorkflowOperationStore();
        var backend = AlarmHeldHandoff();
        var operation = HeldSince(ExposedWithElapsedWindow(), minutesAgo: 6, lastSeenSecondsAgo: null);
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var held = (await store.GetAsync(operation.OperationId))!;
        held.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        backend.RollbackCalls.Should().Be(0);
        held.Deploy!.Parameters.Should().ContainKey(AlarmHoldLastSeen);
    }

    [UnitTest]
    public async Task Reconcile_AlarmBlocksHandoffWithTelemetryGate_KeepsHolding()
    {
        var store = new InMemoryWorkflowOperationStore();
        var backend = AlarmHeldHandoff();
        var operation = HeldSince(ExposedWithElapsedWindow(), minutesAgo: 60);
        await store.TryCreateAsync(operation with
        {
            Deploy = operation.Deploy! with
            {
                Parameters = new Dictionary<string, string>(operation.Deploy.Parameters, StringComparer.Ordinal)
                {
                    ["telemetry.policy"] = "health-only",
                    ["telemetry.healthz.url"] = "https://canary.example/healthz/ready"
                }
            }
        });

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        (await store.GetAsync(operation.OperationId))!.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        backend.RollbackCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task Reconcile_AlarmClearsBeforeLimit_CompletesAndForgetsTheHold()
    {
        var store = new InMemoryWorkflowOperationStore();
        var backend = new RecordingDeployBackend(observe: Healthy);
        var operation = HeldSince(ExposedWithElapsedWindow(), minutesAgo: 3);
        await store.TryCreateAsync(operation);

        await CreateReconciler(store, backend).ReconcileWorkflowOperationAsync(operation.OperationId);

        var completed = (await store.GetAsync(operation.OperationId))!;
        completed.Status.Should().Be(WorkflowOperationStatus.Succeeded);
        completed.Deploy!.Parameters.Should().NotContainKey(AlarmHoldSince);
        completed.Deploy.Parameters.Should().NotContainKey(AlarmHoldLastSeen);
        backend.RollbackCalls.Should().Be(0);
    }

    private static DeployObservation Healthy
        => new() { Status = WorkflowOperationStatus.Reconciling, Message = "Candidate healthy." };

    private static RecordingDeployBackend AlarmHeldHandoff()
        => new(observe: Healthy)
        {
            CompleteProtectionFailure = new DeployAdmissionBlockedException(
                "A deployment alarm is firing.", DeployAdmissionHoldReason.DeploymentAlarm)
        };

    private static WorkflowOperationRecord ExposedWithElapsedWindow()
    {
        var operation = CreateOperation(
            WorkflowOperationStatus.Reconciling, CreateProtection(deadline: DateTimeOffset.UtcNow.AddSeconds(-1)));
        return operation with
        {
            Deploy = operation.Deploy! with { TrafficExposedAt = DateTimeOffset.UtcNow.AddMinutes(-5) }
        };
    }

    private static async Task<WorkflowOperationRecord> StoreElapsedWindowAsync(InMemoryWorkflowOperationStore store)
    {
        var operation = ExposedWithElapsedWindow();
        await store.TryCreateAsync(operation);
        return operation;
    }

    private static WorkflowOperationRecord HeldSince(
        WorkflowOperationRecord operation, int minutesAgo, int? lastSeenSecondsAgo = 15)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AlarmHoldSince] = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToString("O", CultureInfo.InvariantCulture)
        };
        if (lastSeenSecondsAgo is { } secondsAgo)
        {
            parameters[AlarmHoldLastSeen] = DateTimeOffset.UtcNow.AddSeconds(-secondsAgo).ToString("O", CultureInfo.InvariantCulture);
        }

        return operation with { Deploy = operation.Deploy! with { Parameters = parameters } };
    }
}
