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
    [InlineData("queued", true)]
    [InlineData("acting", true)]
    [InlineData(RestoreDeployAdmission.RdsRefusedPhase, true)]
    [InlineData("submitting-rds", false)]
    [InlineData("awaiting-rds", false)]
    public async Task CanReleaseOwnerAsync_FailedRestoreWithoutChild_ReleasesOnlyBeforeProviderSubmission(
        string phase, bool releasable)
    {
        var failedRestore = new WorkflowOperationRecord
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

        var released = await RestoreDeployAdmission.CanReleaseOwnerAsync(
            Substitute.For<IWorkflowOperationStore>(), failedRestore, CancellationToken.None);

        released.Should().Be(releasable);
    }

    [UnitTest]
    public async Task CanReleaseOwnerAsync_FailedRestoreReleasedByOperator_ReleasesWhateverThePhase()
    {
        var released = await RestoreDeployAdmission.CanReleaseOwnerAsync(
            Substitute.For<IWorkflowOperationStore>(), FailedRestore("submitting-rds", releasedByOperator: true), CancellationToken.None);

        released.Should().BeTrue();
    }

    [UnitTest]
    public async Task AcquireAsync_FailedRestoreHoldsTheCell_NamesTheRestoreAndTheReleaseAction()
    {
        var store = StoreWithOwner(FailedRestore("submitting-rds", releasedByOperator: false));

        var act = async () => await RestoreDeployAdmission.AcquireAsync(
            store, "deploy-1", restoreOwnerId: null, allowRestorePromotion: false, CancellationToken.None);

        var conflict = (await act.Should().ThrowAsync<ResourceConflictException>()).Which;
        conflict.Message.Should().Contain("restore-1").And.Contain(RestoreDeployAdmission.ReleaseCellAction);
        RestoreDeployAdmission.IsCellFence(conflict).Should().BeTrue();
    }

    [UnitTest]
    public async Task AcquireAsync_FailedRestoreReleasedByOperator_ClearsTheCellOwner()
    {
        var store = StoreWithOwner(FailedRestore("submitting-rds", releasedByOperator: true));

        var admission = await RestoreDeployAdmission.AcquireAsync(
            store, "deploy-1", restoreOwnerId: null, allowRestorePromotion: false, CancellationToken.None);
        await admission.DisposeAsync();

        await store.Received(1).TrySetAsync(
            Arg.Is<WorkflowOperationRecord>(owner => owner.OperationId == RestoreDeployAdmission.CellOwnerId && owner.CurrentPhase == null),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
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

    private static WorkflowOperationRecord FailedRestore(string phase, bool releasedByOperator) => new()
    {
        OperationId = "restore-1",
        Kind = WorkflowOperationKind.PreMigrationRestore,
        Status = WorkflowOperationStatus.Failed,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Audit = new OperationAuditInfo
        {
            DeployHumanApproval = releasedByOperator
                ? new DeployHumanApproval
                {
                    WorkflowId = "restore-1",
                    WorkflowVersion = 1,
                    Action = RestoreDeployAdmission.ReleaseCellAction,
                    ActorId = "operator",
                    Channel = "console",
                    SessionReference = "session",
                    CapabilityReference = "capability",
                    PlanHash = "hash",
                    ApprovedAt = DateTimeOffset.UtcNow
                }
                : null
        },
        PreMigrationRestore = new PreMigrationRestoreContext
        {
            Phase = phase,
            ApprovedBy = "approver",
            Payload = "{}"
        }
    };
}
