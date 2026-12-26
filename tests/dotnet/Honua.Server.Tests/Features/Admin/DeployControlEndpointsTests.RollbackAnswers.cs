// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class DeployControlEndpointsTests
{
    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/deploy/operations/{operationId}/rollback")]
    [InlineData(WorkflowOperationStatus.Failed, "failed")]
    [InlineData(WorkflowOperationStatus.ManualInterventionRequired, "manual")]
    [InlineData(WorkflowOperationStatus.RolledBack, "rolled back")]
    [InlineData(WorkflowOperationStatus.RollbackRequested, "Rollback submitted.")]
    public async Task RollbackDeployOperation_WhenNoNewRollbackCanStart_ReturnsConflict(
        WorkflowOperationStatus status,
        string phase)
    {
        var operationId = await SeedDeployAsync("deploy-not-startable", status, phase);

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/admin/deploy/operations/{operationId}/rollback",
            new { reason = "repeat rollback" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("code").GetString().Should().Be("rollback-not-started");
        document.RootElement.GetProperty("status").GetString().Should().Be(status.ToString());
        document.RootElement.GetProperty("detail").GetString().Should().Contain("no new rollback was started");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/deploy/operations/{operationId}/rollback")]
    public async Task RollbackDeployOperation_WhenProviderThrowsAfterRecordingRetry_ReportsRecordedAndRetryPending()
    {
        var operationId = await SeedDeployAsync("deploy-retry-pending", WorkflowOperationStatus.Succeeded, "Live");
        var invoker = CreateRetryRecordingInvoker(operationId);
        var fixture = CreateRollbackInvokerFixture(invoker);
        try
        {
            await fixture.InitializeAsync();
            var response = await fixture.CreateAdminClient().PostAsJsonAsync(
                $"/api/v1/admin/deploy/operations/{operationId}/rollback",
                new { reason = "revert bad deploy" });

            response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("code").GetString().Should().Be("rollback-recorded-retry-pending");
            document.RootElement.GetProperty("status").GetString().Should().Be("RollbackRequested");
            document.RootElement.GetProperty("detail").GetString().Should().Contain("recorded and will be retried");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private async Task<string> SeedDeployAsync(string prefix, WorkflowOperationStatus status, string phase)
    {
        var operationId = $"{prefix}-{Guid.NewGuid():N}";
        await _workflowStore.TryCreateAsync(new WorkflowOperationRecord
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.Deploy,
            Status = status,
            CurrentPhase = phase,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new OperationAuditInfo { RequestedBy = "admin" },
            Deploy = new DeployOperationSpec
            {
                TargetId = "prod-api",
                TargetKind = DeployTargetKind.AwsEcs,
                Backend = "stub",
                Environment = "prod",
                TargetName = "prod-api",
                DesiredRevision = "sha256:rev-2",
            },
        });
        return operationId;
    }

    private IOperationInvoker CreateRetryRecordingInvoker(string operationId)
    {
        var invoker = Substitute.For<IOperationInvoker>();
        invoker.SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(async _ =>
            {
                var current = (await _workflowStore.GetAsync(operationId))!;
                await _workflowStore.TrySetAsync(current with
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    CurrentPhase = DeployWorkflowService.RollbackSubmissionRetryablePhase,
                    ErrorMessage = "Rollback provider submission was not confirmed (HttpRequestException).",
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
                throw new HttpRequestException("simulated provider failure");
            });
        return invoker;
    }

    private WebAppFixture CreateRollbackInvokerFixture(IOperationInvoker invoker)
        => new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<Honua.Core.Features.Infrastructure.Abstractions.IDatabaseMigrationRunner>();
            services.AddSingleton<Honua.Core.Features.Infrastructure.Abstractions.IDatabaseMigrationRunner>(_migrationRunner);
            services.RemoveAll<IDeployTargetRegistry>();
            services.RemoveAll<IWorkflowOperationStore>();
            services.RemoveAll<IWorkflowOperationReconciler>();
            services.RemoveAll<IOperationInvoker>();
            services.AddSingleton<IDeployTargetRegistry>(new StubDeployTargetRegistry());
            services.AddSingleton<IWorkflowOperationStore>(_workflowStore);
            services.AddSingleton<IWorkflowOperationReconciler>(_reconciler);
            services.AddSingleton(invoker);
        });
}
