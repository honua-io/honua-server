// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class RestoreDeployAdmissionTests
{
    [UnitTheory]
    [InlineData("queued")]
    [InlineData("acting")]
    [InlineData(RestoreDeployAdmission.RdsRefusedPhase)]
    public async Task CanReleaseOwnerAsync_FailedRestoreWithoutChild_ReleasesBeforeProviderSubmission(string phase)
    {
        var released = await RestoreDeployAdmission.CanReleaseOwnerAsync(
            Substitute.For<IWorkflowOperationStore>(), FailedRestore(phase), CancellationToken.None);

        released.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("submitting-rds")]
    [InlineData("awaiting-rds")]
    public async Task CanReleaseOwnerAsync_FailedRestoreWithoutChild_HoldsAfterProviderSubmission(string phase)
    {
        var released = await RestoreDeployAdmission.CanReleaseOwnerAsync(
            Substitute.For<IWorkflowOperationStore>(), FailedRestore(phase), CancellationToken.None);

        released.Should().BeFalse();
    }

    [UnitTest]
    public async Task CanReleaseOwnerAsync_FailedRestoreReleasedByOperator_ReleasesWhateverThePhase()
    {
        var released = await RestoreDeployAdmission.CanReleaseOwnerAsync(
            Substitute.For<IWorkflowOperationStore>(), ReleasedByOperator(FailedRestore("submitting-rds")), CancellationToken.None);

        released.Should().BeTrue();
    }

    [UnitTest]
    public async Task AcquireAsync_FailedRestoreHoldsTheCell_NamesTheRestoreAndTheReleaseAction()
    {
        var store = StoreWithOwner(FailedRestore("submitting-rds"));

        var act = async () => await RestoreDeployAdmission.AcquireAsync(
            store, "deploy-1", restoreOwnerId: null, allowRestorePromotion: false, CancellationToken.None);

        var conflict = (await act.Should().ThrowAsync<ResourceConflictException>()).Which;
        conflict.Message.Should().Contain("restore-1").And.Contain(RestoreDeployAdmission.ReleaseCellAction);
        RestoreDeployAdmission.IsCellFence(conflict).Should().BeTrue();
    }

    [UnitTest]
    public async Task AcquireAsync_FailedRestoreReleasedByOperator_ClearsTheCellOwner()
    {
        var store = StoreWithOwner(ReleasedByOperator(FailedRestore("submitting-rds")));

        var admission = await RestoreDeployAdmission.AcquireAsync(
            store, "deploy-1", restoreOwnerId: null, allowRestorePromotion: false, CancellationToken.None);
        await admission.DisposeAsync();

        await store.Received(1).TrySetAsync(
            Arg.Is<WorkflowOperationRecord>(owner => owner.OperationId == RestoreDeployAdmission.CellOwnerId && owner.CurrentPhase == null),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task CanReleaseOwnerAsync_RestoreNeedsManualIntervention_ReleasesOnlyAfterAnOperatorDoes()
    {
        var unsettled = FailedRestore("returning-connection") with { Status = WorkflowOperationStatus.ManualInterventionRequired };

        (await RestoreDeployAdmission.CanReleaseOwnerAsync(StoreWithOwner(unsettled), unsettled, CancellationToken.None)).Should().BeFalse();
        var released = ReleasedByOperator(unsettled);
        (await RestoreDeployAdmission.CanReleaseOwnerAsync(StoreWithOwner(released), released, CancellationToken.None)).Should().BeTrue();
    }

    private static IWorkflowOperationStore StoreWithOwner(WorkflowOperationRecord restore)
    {
        var store = Substitute.For<IWorkflowOperationStore>();
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        store.TrySetAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);
        store.GetAsync(RestoreDeployAdmission.CellOwnerId, Arg.Any<CancellationToken>()).Returns(new WorkflowOperationRecord
        {
            OperationId = RestoreDeployAdmission.CellOwnerId,
            Kind = WorkflowOperationKind.PreMigrationRestore,
            Status = WorkflowOperationStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = restore.OperationId
        });
        store.GetAsync(restore.OperationId, Arg.Any<CancellationToken>()).Returns(restore);
        return store;
    }

    private static WorkflowOperationRecord FailedRestore(string phase) => new()
    {
        OperationId = "restore-1",
        Kind = WorkflowOperationKind.PreMigrationRestore,
        Status = WorkflowOperationStatus.Failed,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        PreMigrationRestore = new PreMigrationRestoreContext
        {
            Phase = phase,
            ApprovedBy = "approver",
            Payload = "{}"
        }
    };

    private static WorkflowOperationRecord ReleasedByOperator(WorkflowOperationRecord restore) => restore with
    {
        Audit = restore.Audit with
        {
            DeployHumanApproval = new DeployHumanApproval
            {
                WorkflowId = restore.OperationId,
                WorkflowVersion = 1,
                Action = RestoreDeployAdmission.ReleaseCellAction,
                ActorId = "operator",
                Channel = "console",
                SessionReference = "session",
                CapabilityReference = "capability",
                PlanHash = "hash",
                ApprovedAt = DateTimeOffset.UtcNow
            }
        }
    };
}
