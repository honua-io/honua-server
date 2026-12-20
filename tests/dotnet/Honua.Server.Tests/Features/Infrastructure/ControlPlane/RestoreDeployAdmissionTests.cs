// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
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
}
