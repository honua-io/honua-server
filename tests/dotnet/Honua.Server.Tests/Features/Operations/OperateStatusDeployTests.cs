// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.OperationsToolset;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.HealthCheck)]
public sealed class OperateStatusDeployTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>, IAsyncLifetime
{
    private const string TargetId = "api";
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10);

    private ControlPlaneStateHarness _harness = null!;
    private WebAppFixture _fixture = null!;
    private HttpClient _client = null!;
    private PostgresWorkflowOperationStore _store = null!;

    public async Task InitializeAsync()
    {
        _harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OperateStatusDeployTests));
        _store = _harness.CreateWorkflowOperationStore();
        _fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IWorkflowOperationStore>();
            services.AddSingleton<IWorkflowOperationStore>(_store);
        });
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        await _harness.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/operate/status")]
    public async Task GetStatus_NoDeploys_ReportsNoOutcome()
        => await AssertDeploysAsync(parked: 0, lastOutcome: null);

    [IntegrationTest]
    [Endpoint("GET /api/v1/operate/status")]
    public async Task GetStatus_ParkedDeploy_IsCountedUntilALaterDeployOfTheTarget()
    {
        await AddDeployAsync(WorkflowOperationStatus.ManualInterventionRequired, minute: 0);
        await AssertDeploysAsync(parked: 1, lastOutcome: nameof(WorkflowOperationStatus.ManualInterventionRequired));

        await AddDeployAsync(WorkflowOperationStatus.Succeeded, minute: 1);
        await AssertDeploysAsync(parked: 0, lastOutcome: nameof(WorkflowOperationStatus.Succeeded));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/operate/status")]
    public async Task GetStatus_DeployStillRunning_KeepsTheLastFinishedOutcome()
    {
        await AddDeployAsync(WorkflowOperationStatus.RolledBack, minute: 0);
        await AddDeployAsync(WorkflowOperationStatus.Reconciling, minute: 1);

        var deploys = await AssertDeploysAsync(parked: 0, lastOutcome: nameof(WorkflowOperationStatus.RolledBack));
        deploys.GetProperty("active").GetInt32().Should().Be(1);
    }

    private async Task<JsonElement> AssertDeploysAsync(int parked, string? lastOutcome)
    {
        var status = await _client.GetFromJsonAsync<JsonElement>("/api/v1/operate/status");
        var deploys = status.GetProperty("domains").GetProperty("deploys");
        deploys.GetProperty("parked").GetInt32().Should().Be(parked);
        (deploys.TryGetProperty("lastOutcome", out var outcome) ? outcome.GetString() : null).Should().Be(lastOutcome);
        return deploys;
    }

    private async Task AddDeployAsync(WorkflowOperationStatus status, int minute)
    {
        var at = StartedAt.AddMinutes(minute);
        var created = await _store.TryCreateAsync(new WorkflowOperationRecord
        {
            OperationId = $"deploy-{Guid.NewGuid():N}",
            Kind = WorkflowOperationKind.Deploy,
            Status = status,
            CreatedAt = at,
            UpdatedAt = at,
            CompletedAt = status == WorkflowOperationStatus.Reconciling ? null : at,
            Deploy = new DeployOperationSpec
            {
                TargetId = TargetId,
                TargetKind = DeployTargetKind.AwsEcs,
                Backend = "aws-ecs-alb",
                Environment = "test",
                TargetName = "api",
                DesiredRevision = "sha256:new",
            },
        });
        created.Should().BeTrue();
    }
}
