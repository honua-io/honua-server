// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static Honua.Server.Tests.Features.Infrastructure.ControlPlane.ReleaseRecoveryTestFixtures;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class DeployWorkflowReconcilerStoreErrorTests
{
    private const string OperationId = "dep-store-error";
    private const string TargetId = "api";
    private const string BackendName = "aws-ecs-alb";

    private readonly RecordingWorkflowHarness _harness = new();
    private readonly IDeployBackend _backend = CreateBackend();

    private ICheckpointedDeployBackend Checkpoints => (ICheckpointedDeployBackend)_backend;

    public enum StoreError
    {
        TransientDatabaseError,
        Timeout
    }

    [UnitTheory]
    [InlineData(StoreError.TransientDatabaseError)]
    [InlineData(StoreError.Timeout)]
    public async Task Reconcile_TransientErrorDuringAStep_KeepsTheStepForRetry(StoreError error)
    {
        FailActivationWith(CreateError(error));

        var deferred = await ReconcileAsync(ICheckpointedDeployBackend.PreparedPhase);

        deferred.Status.Should().Be(WorkflowOperationStatus.Submitted);
        deferred.CurrentPhase.Should().Be(ICheckpointedDeployBackend.PreparedPhase);
        deferred.CompletedAt.Should().BeNull();
        deferred.Deploy!.Parameters.Should().ContainKey(DeployWorkflowReconciler.TransientFailureSinceParameterKey);
        deferred.ErrorMessage.Should().Contain("Retrying").And.NotContain("db.internal");
    }

    [UnitTheory]
    [InlineData(StoreError.TransientDatabaseError, nameof(TransientDatabaseException))]
    [InlineData(StoreError.Timeout, nameof(TimeoutException))]
    public async Task Reconcile_TransientErrorPastTheRetryLimit_RequiresManualInterventionWithTheLastError(
        StoreError error, string errorName)
    {
        FailActivationWith(CreateError(error));

        var escalated = await ReconcileAsync(
            ICheckpointedDeployBackend.PreparedPhase, failingSince: DateTimeOffset.UtcNow.AddMinutes(-31));

        escalated.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        escalated.CompletedAt.Should().NotBeNull();
        escalated.CurrentPhase.Should().Contain("retry limit");
        escalated.ErrorMessage.Should().Contain(errorName);
    }

    [UnitTest]
    public async Task Reconcile_PermanentDatabaseError_RequiresManualInterventionAtOnce()
    {
        FailActivationWith(new PermanentDatabaseException());

        var act = () => ReconcileAsync(ICheckpointedDeployBackend.PreparedPhase);

        await act.Should().ThrowAsync<PermanentDatabaseException>();
        (await _harness.Store.GetAsync(OperationId))!.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
    }

    [UnitTest]
    public async Task Reconcile_OutcomeOfAStepCannotBeSavedOnce_RecordsItWithoutRepeatingTheStep()
    {
        FailSave(number: 1);

        var activated = await ReconcileAsync(ICheckpointedDeployBackend.PreparedPhase);

        activated.CurrentPhase.Should().Be(ICheckpointedDeployBackend.ActivatedPhase);
        activated.Status.Should().Be(WorkflowOperationStatus.Submitted);
        await Checkpoints.Received(1).ActivateCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Reconcile_PreparationOutcomeCannotBeSavedOnce_RunsThePreparationOnce()
    {
        const int PreparationOutcome = 2;
        FailSave(PreparationOutcome);

        var prepared = await ReconcileAsync(ICheckpointedDeployBackend.PendingPhase);

        prepared.CurrentPhase.Should().Be(ICheckpointedDeployBackend.PreparedPhase);
        prepared.ProviderOperationId.Should().Be("candidate:2");
        await AssertPreparedOnceAsync();
    }

    [UnitTest]
    public async Task Reconcile_PreparationInterruptedByATimeout_IsNeverRepeated()
    {
        Checkpoints.PrepareCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeployCheckpoint>>(_ => throw new TimeoutException());
        await ReconcileAsync(ICheckpointedDeployBackend.PendingPhase);

        await CreateReconciler().ReconcileWorkflowOperationAsync(OperationId);

        (await _harness.Store.GetAsync(OperationId))!.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        await AssertPreparedOnceAsync();
    }

    private async Task AssertPreparedOnceAsync()
        => await Checkpoints.Received(1).PrepareCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>());

    private void FailActivationWith(Exception error)
        => Checkpoints.ActivateCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeployObservation>>(_ => throw error);

    private void FailSave(int number)
    {
        var saves = 0;
        _harness.OnBeforeTrySet = () => ++saves == number ? throw new TransientDatabaseException() : Task.CompletedTask;
    }

    private async Task<WorkflowOperationRecord> ReconcileAsync(string phase, DateTimeOffset? failingSince = null)
    {
        var operation = CreateDeployOperation(new DeploySeed
        {
            OperationId = OperationId,
            TargetId = TargetId,
            Kind = DeployTargetKind.AwsEcs,
            Backend = BackendName,
            Status = WorkflowOperationStatus.Submitted
        }) with
        { CurrentPhase = phase };
        if (failingSince is { } since)
        {
            operation = operation with
            {
                Deploy = operation.Deploy! with
                {
                    Parameters = new Dictionary<string, string>
                    {
                        [DeployWorkflowReconciler.TransientFailureSinceParameterKey] = since.ToString("O", CultureInfo.InvariantCulture)
                    }
                }
            };
        }

        await _harness.Store.TryCreateAsync(operation);
        await CreateReconciler().ReconcileWorkflowOperationAsync(OperationId);
        return (await _harness.Store.GetAsync(OperationId))!;
    }

    private DeployWorkflowReconciler CreateReconciler()
        => new(
            _harness.Store,
            CreateTargetRegistry(TargetId, DeployTargetKind.AwsEcs, BackendName),
            [_backend],
            Substitute.For<IDeployTelemetrySignalEvaluator>(),
            NullLogger<DeployWorkflowReconciler>.Instance)
        {
            StepOutcomeSaveRetryDelay = TimeSpan.Zero
        };

    private static IDeployBackend CreateBackend()
    {
        var backend = Substitute.For<IDeployBackend, ICheckpointedDeployBackend>();
        backend.BackendName.Returns(BackendName);
        backend.TargetKind.Returns(DeployTargetKind.AwsEcs);
        var checkpoints = (ICheckpointedDeployBackend)backend;
        checkpoints.RequiresCheckpoint(Arg.Any<WorkflowOperationRecord>()).Returns(true);
        checkpoints.PrepareCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>()).Returns(
            new DeployCheckpoint { CandidateRevision = "candidate:2", StableRevision = "stable:1", OriginalServiceRevision = "stable:1" });
        checkpoints.ActivateCheckpointAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation { Status = WorkflowOperationStatus.Submitted });
        return backend;
    }

    private static Exception CreateError(StoreError error)
        => error == StoreError.Timeout ? new TimeoutException("no answer from db.internal") : new TransientDatabaseException();

    private sealed class TransientDatabaseException() : DbException("connection to db.internal lost")
    {
        public override bool IsTransient => true;
    }

    private sealed class PermanentDatabaseException() : DbException("relation does not exist")
    {
        public override bool IsTransient => false;
    }
}
