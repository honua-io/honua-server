// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.ControlPlane;

public sealed class DurableRestoreConnectionReturnTests
{
    private const string Original = RestoredConnectionFixture.OriginalHost;
    private const string Restored = RestoredConnectionFixture.RestoredHost;

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public Task Reconcile_ChangedConnectionIsNotConfirmed_ReturnsItToTheOriginalDatabase()
        => AssertUnconfirmedChangeIsUndoneAsync(static host => host != Restored);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public Task Reconcile_ProviderIsUnavailableAfterTheWrite_ReturnsTheConnectionToTheOriginalDatabase()
        => AssertUnconfirmedChangeIsUndoneAsync(static host => host != Restored ? true : throw Outage());

    private static async Task AssertUnconfirmedChangeIsUndoneAsync(Func<string, bool> confirm)
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDatabaseAsync();
        fixture.Secrets.AfterWrite = confirm;

        await fixture.ReconcileAsync(passes: 2);

        var restore = await fixture.GetRestoreAsync();
        fixture.Secrets.Host.Should().Be(Original);
        restore.Status.Should().Be(WorkflowOperationStatus.Failed);
        restore.ErrorMessage.Should().Be(PreMigrationRestoreCodes.ProviderFailed);
        restore.CurrentPhase.Should().Contain("was not observed on the restored database")
            .And.Contain("names the original database 'original-db' again");
        await AssertCellIsClosedAsync(fixture);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_BeforeTheConnectionChanges_SavesTheOriginalHost()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDatabaseAsync();
        string? savedAtWrite = null;
        fixture.Secrets.BeforeWrite = async () =>
            savedAtWrite ??= (await fixture.GetRestoreAsync()).PreMigrationRestore!.OriginalHost;

        await fixture.ReconcileAsync(passes: 1);

        savedAtWrite.Should().Be(Original);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_RestartAfterTheConnectionChanged_StillReturnsItToTheOriginalDatabase()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDatabaseAsync(RestoredConnectionFixture.WithChangedConnection);
        fixture.Secrets.Host = Restored;

        // The fixture has no deploy target, so the prior image cannot be submitted.
        await fixture.ReconcileAsync(passes: 2);

        fixture.Secrets.Host.Should().Be(Original);
        (await fixture.GetRestoreAsync()).PreMigrationRestore!.OriginalHost.Should().Be(Original);
    }

    [UnitTheory]
    [InlineData(WorkflowOperationStatus.Failed)]
    [InlineData(WorkflowOperationStatus.RolledBack)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_PriorImageDeployEndsUnsuccessfully_ReturnsTheConnection(WorkflowOperationStatus deployStatus)
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(deployStatus);

        await fixture.ReconcileAsync(passes: 2);

        var restore = await fixture.GetRestoreAsync();
        fixture.Secrets.Host.Should().Be(Original);
        restore.Status.Should().Be(WorkflowOperationStatus.Failed);
        restore.CurrentPhase.Should().Contain("deployment of the prior image did not complete");
        await AssertCellIsClosedAsync(fixture);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_PriorImageDeploySucceeds_KeepsTheRestoredDatabase()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(WorkflowOperationStatus.Succeeded);

        await fixture.ReconcileAsync(passes: 2);

        (await fixture.GetRestoreAsync()).Status.Should().Be(WorkflowOperationStatus.Succeeded);
        fixture.Secrets.Writes.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_FinalCheckFailsWithThePriorImageInService_KeepsTheRestoredDatabaseAndNamesIt()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(WorkflowOperationStatus.Succeeded);
        fixture.CustomerReadbackSucceeds = false;

        await fixture.ReconcileAsync(passes: 2);

        var restore = await fixture.GetRestoreAsync();
        restore.Status.Should().Be(WorkflowOperationStatus.Failed);
        restore.CurrentPhase.Should().Contain("final check")
            .And.Contain($"last pointed at the restored database '{RestoredConnectionFixture.RestoredInstance}'");
        fixture.Secrets.Writes.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ImageInServiceIsUnknown_LeavesTheConnectionForAnOperator()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(WorkflowOperationStatus.ManualInterventionRequired);

        await fixture.ReconcileAsync(passes: 2);

        var restore = await fixture.GetRestoreAsync();
        restore.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        restore.CurrentPhase.Should().Contain(RestoredConnectionFixture.RestoredInstance).And.Contain("which image is in service");
        fixture.Secrets.Writes.Should().BeEmpty();
        await AssertCellIsClosedAsync(fixture);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_PriorImageDeployIsRollingBack_LeavesTheConnectionUnchanged()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(WorkflowOperationStatus.RollbackRequested);

        await fixture.ReconcileAsync(passes: 2);

        (await fixture.GetRestoreAsync()).Status.Should().Be(WorkflowOperationStatus.Reconciling);
        fixture.Secrets.Writes.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(WorkflowOperationStatus.RolledBack, WorkflowOperationStatus.Failed, Original)]
    [InlineData(WorkflowOperationStatus.ManualInterventionRequired, WorkflowOperationStatus.ManualInterventionRequired, Restored)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_PriorImageRollbackEnds_SettlesTheConnectionByItsOutcome(
        WorkflowOperationStatus rollbackOutcome, WorkflowOperationStatus restoreStatus, string connectionHost)
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(WorkflowOperationStatus.RollbackRequested);
        await fixture.ReconcileAsync(passes: 1);

        await fixture.EndDeployAsync(rollbackOutcome);
        await fixture.ReconcileAsync(passes: 2);

        (await fixture.GetRestoreAsync()).Status.Should().Be(restoreStatus);
        fixture.Secrets.Host.Should().Be(connectionHost);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ApprovalNoLongerMatchesWhileTheDeployRuns_SettlesOnceTheDeployEnds()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(WorkflowOperationStatus.Reconciling);
        fixture.ApprovalMatches = false;

        await fixture.ReconcileAsync(passes: 1);
        (await fixture.GetRestoreAsync()).Status.Should().Be(WorkflowOperationStatus.Reconciling);
        fixture.Secrets.Host.Should().Be(Restored);

        await fixture.EndDeployAsync(WorkflowOperationStatus.RolledBack);
        await fixture.ReconcileAsync(passes: 2);

        (await fixture.GetRestoreAsync()).Status.Should().Be(WorkflowOperationStatus.Failed);
        fixture.Secrets.Host.Should().Be(Original);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ConnectionCannotBeReturned_RequiresManualInterventionAndKeepsTheCellClosed()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(WorkflowOperationStatus.Failed);
        fixture.Secrets.RefusesWrites = true;

        await fixture.ReconcileAsync(passes: 2);

        var restore = await fixture.GetRestoreAsync();
        restore.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        restore.CurrentPhase.Should().Contain("deployment of the prior image did not complete")
            .And.Contain($"still names the restored database '{RestoredConnectionFixture.RestoredInstance}'");
        fixture.Secrets.Host.Should().Be(Restored);
        await AssertCellIsClosedAsync(fixture);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ProviderIsUnavailableDuringTheReturn_RepeatsTheReturn()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDeployAsync(WorkflowOperationStatus.Failed);
        await fixture.ReconcileAsync(passes: 1);
        fixture.Secrets.ReadError = Outage();

        await fixture.ReconcileAsync(passes: 1);
        var deferred = await fixture.GetRestoreAsync();
        deferred.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        deferred.TransientFailureSince.Should().NotBeNull();

        fixture.Secrets.ReadError = null;
        await fixture.ReconcileAsync(passes: 1);

        (await fixture.GetRestoreAsync()).Status.Should().Be(WorkflowOperationStatus.Failed);
        fixture.Secrets.Host.Should().Be(Original);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ProviderStaysUnavailablePastTheLimit_RequiresManualIntervention()
    {
        using var fixture = await RestoredConnectionFixture.ReturningAsync(restore => restore with
        {
            TransientFailureSince = DateTimeOffset.UtcNow - ReleaseReconciliationTransientErrors.RetryLimit - TimeSpan.FromMinutes(1)
        });
        fixture.Secrets.ReadError = Outage();

        await fixture.ReconcileAsync(passes: 1);

        var restore = await fixture.GetRestoreAsync();
        restore.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        restore.CurrentPhase.Should().Contain(RestoredConnectionFixture.FailedStep)
            .And.Contain($"last pointed at the restored database '{RestoredConnectionFixture.RestoredInstance}'");
        await AssertCellIsClosedAsync(fixture);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_RestartAfterTheConnectionWasReturned_FinishesWithTheOriginalDatabase()
    {
        using var fixture = await RestoredConnectionFixture.ReturningAsync();
        fixture.Secrets.Host = Original;

        await fixture.ReconcileAsync(passes: 2);

        var restore = await fixture.GetRestoreAsync();
        restore.Status.Should().Be(WorkflowOperationStatus.Failed);
        restore.CurrentPhase.Should().Contain(RestoredConnectionFixture.FailedStep).And.Contain("names the original database");
        fixture.Secrets.Host.Should().Be(Original);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ConnectionNamesAnUnrelatedDatabase_LeavesItUnchanged()
    {
        using var fixture = await RestoredConnectionFixture.ReturningAsync();
        fixture.Secrets.Host = "operator-choice.internal";

        await fixture.ReconcileAsync(passes: 1);

        (await fixture.GetRestoreAsync()).Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        fixture.Secrets.Writes.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ProviderIsUnavailableBeforeTheChange_RetriesWithoutChangingTheConnection()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDatabaseAsync();
        fixture.Secrets.ReadError = Outage();

        await fixture.ReconcileAsync(passes: 1);

        var restore = await fixture.GetRestoreAsync();
        restore.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        restore.PreMigrationRestore!.Phase.Should().Be("awaiting-rds");
        fixture.Secrets.Writes.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ConnectionCannotBeReadBeforeTheChange_FailsWithoutChangingIt()
    {
        using var fixture = await RestoredConnectionFixture.AwaitingDatabaseAsync();
        fixture.Secrets.Host = null;

        await fixture.ReconcileAsync(passes: 1);

        var restore = await fixture.GetRestoreAsync();
        restore.Status.Should().Be(WorkflowOperationStatus.Failed);
        restore.CurrentPhase.Should().Contain("could not be read, so it was not changed");
        fixture.Secrets.Writes.Should().BeEmpty();
    }

    private static DeployProviderTransientException Outage()
        => new("The secret provider did not answer.", new HttpRequestException("connection reset"));

    private static async Task AssertCellIsClosedAsync(RestoredConnectionFixture fixture)
    {
        var act = async () =>
        {
            await using var admission = await RestoreDeployAdmission.AcquireAsync(
                fixture.Store, "next-deploy", restoreOwnerId: null, allowRestorePromotion: false, CancellationToken.None);
        };
        (await act.Should().ThrowAsync<ResourceConflictException>()).WithMessage($"*{RestoreDeployAdmission.ReleaseCellAction}*");
    }
}
