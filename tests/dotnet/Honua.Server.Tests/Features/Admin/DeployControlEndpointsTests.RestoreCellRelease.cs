// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class DeployControlEndpointsTests
{
    private const string FailedRestoreId = "restore-failed-at-submission";

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/deploy/operations")]
    [Endpoint("GET /api/v1/admin/deploy/operations/{operationId}/approval-review/{action}")]
    [Endpoint("POST /api/v1/admin/deploy/operations/{operationId}/release-cell")]
    public Task ReleaseRestoreCell_FailedRestoreHoldsTheCell_HumanReleaseReopensDeployAdmission()
        => WithRestoreFencedCellAsync(WorkflowOperationStatus.Failed, static async cell =>
        {
            using var unapproved = await cell.Machine.PostAsJsonAsync(
                $"/api/v1/admin/deploy/operations/{FailedRestoreId}/release-cell", new { reason = "Cell is quiet" });
            unapproved.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            await AssertHumanReleaseReopensDeployAdmissionAsync(cell);
        });

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/deploy/operations")]
    [Endpoint("GET /api/v1/admin/deploy/operations/{operationId}/approval-review/{action}")]
    [Endpoint("POST /api/v1/admin/deploy/operations/{operationId}/release-cell")]
    public Task ReleaseRestoreCell_RestoreRequiresManualIntervention_HumanReleaseReopensDeployAdmission()
        => WithRestoreFencedCellAsync(
            WorkflowOperationStatus.ManualInterventionRequired, AssertHumanReleaseReopensDeployAdmissionAsync);

    private sealed record RestoreFencedCell(
        InMemoryWorkflowOperationStore Store, HttpClient Machine, HumanApprovalHttpClient Human);

    private async Task WithRestoreFencedCellAsync(WorkflowOperationStatus restoreStatus, Func<RestoreFencedCell, Task> assertAsync)
    {
        var store = new InMemoryWorkflowOperationStore();
        await store.TryCreateAsync(CellOwner(FailedRestoreId));
        await store.TryCreateAsync(FailedRestore(FailedRestoreId) with { Status = restoreStatus });
        using var identityProvider = AdminAuthEndpointsTests.CreateStubFactory();
        var fixture = CreateRestoreFencedFixture(store, identityProvider);

        try
        {
            await fixture.InitializeAsync();
            using var machine = fixture.CreateAdminClient();
            using var human = await HumanApprovalHttpClient.AuthenticateAsync(fixture, identityProvider);

            await AssertDeployFencedByFailedRestoreAsync(machine);
            await assertAsync(new RestoreFencedCell(store, machine, human));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task AssertHumanReleaseReopensDeployAdmissionAsync(RestoreFencedCell cell)
    {
        var store = cell.Store;
        var review = await cell.Human.OpenDeployReviewAsync(FailedRestoreId, RestoreDeployAdmission.ReleaseCellAction);
        using var released = await cell.Human.SubmitDeployReviewAsync(FailedRestoreId, RestoreDeployAdmission.ReleaseCellAction, review);
        released.StatusCode.Should().Be(HttpStatusCode.OK);
        (await store.GetAsync(FailedRestoreId))!.Audit.DeployHumanApproval!.Action
            .Should().Be(RestoreDeployAdmission.ReleaseCellAction);
        store.RequestedRetention[FailedRestoreId].Should().Be(TimeSpan.FromDays(365), "the cell stays fenced until an admission reads the release");

        using var admitted = await CreatePlannedDeployAsync(cell.Machine);
        admitted.StatusCode.Should().Be(HttpStatusCode.Created);
        (await store.GetAsync(RestoreDeployAdmission.CellOwnerId))!.CurrentPhase.Should().BeNull();

        await AssertReleaseRefusedForDeployAsync(cell.Human.Client, admitted);
    }

    private static async Task AssertDeployFencedByFailedRestoreAsync(HttpClient client)
    {
        using var fenced = await CreatePlannedDeployAsync(client);
        fenced.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var detail = await ReadProblemDetailAsync(fenced);
        detail.Should().Contain(FailedRestoreId).And.Contain(RestoreDeployAdmission.ReleaseCellAction);
    }

    private static async Task AssertReleaseRefusedForDeployAsync(HttpClient client, HttpResponseMessage createdDeploy)
    {
        using var createdDocument = JsonDocument.Parse(await createdDeploy.Content.ReadAsStringAsync());
        var deployId = createdDocument.RootElement.GetProperty("operationId").GetString();
        using var notARestore = await client.PostAsJsonAsync(
            $"/api/v1/admin/deploy/operations/{deployId}/release-cell", new { reason = "Not a restore" });
        notARestore.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    private WebAppFixture CreateRestoreFencedFixture(
        InMemoryWorkflowOperationStore store, AdminAuthEndpointsTests.StubHttpClientFactory identityProvider)
        => HumanApprovalHttpClient.Configure(new WebAppFixture(), identityProvider)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IDatabaseMigrationRunner>();
                services.AddSingleton<IDatabaseMigrationRunner>(_migrationRunner);
                services.RemoveAll<IDeployTargetRegistry>();
                services.RemoveAll<IWorkflowOperationStore>();
                services.RemoveAll<IWorkflowOperationReconciler>();
                services.AddSingleton<IDeployTargetRegistry>(new StubDeployTargetRegistry());
                services.AddSingleton<IWorkflowOperationStore>(store);
                services.AddSingleton<IWorkflowOperationReconciler>(new StubWorkflowOperationReconciler());
                services.Configure<RestoreCellOptions>(options => options.CellPrefix = "restore-cell");
            });

    private static Task<HttpResponseMessage> CreatePlannedDeployAsync(HttpClient client)
        => client.PostAsJsonAsync("/api/v1/admin/deploy/operations", new
        {
            targetId = "prod-api",
            desiredRevision = $"sha256:{Guid.NewGuid():N}",
            reason = "Deploy after a failed restore",
            submitImmediately = false
        });

    private static async Task<string> ReadProblemDetailAsync(HttpResponseMessage response)
    {
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return problem.RootElement.GetProperty("detail").GetString() ?? string.Empty;
    }

    private static WorkflowOperationRecord CellOwner(string restoreId) => new()
    {
        OperationId = RestoreDeployAdmission.CellOwnerId,
        Kind = WorkflowOperationKind.PreMigrationRestore,
        Status = WorkflowOperationStatus.Succeeded,
        CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
        UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
        CurrentPhase = restoreId
    };

    private static WorkflowOperationRecord FailedRestore(string restoreId) => new()
    {
        OperationId = restoreId,
        Kind = WorkflowOperationKind.PreMigrationRestore,
        Status = WorkflowOperationStatus.Failed,
        CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
        UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
        ErrorMessage = "The database restore request was not confirmed.",
        Audit = new OperationAuditInfo { RequestedBy = "alice", Reason = "Roll back a reader-incompatible migration" },
        PreMigrationRestore = new PreMigrationRestoreContext
        {
            Phase = "submitting-rds",
            ApprovedBy = "alice",
            Payload = "{}"
        }
    };
}
