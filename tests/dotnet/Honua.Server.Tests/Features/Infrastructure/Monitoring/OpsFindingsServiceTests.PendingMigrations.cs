// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Operations.Status;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_WhenMigrationPlanUnavailable_MarksPreflightSourceUnavailableAndDoesNotConfirmAbsence()
    {
        var unavailableSnapshot = BuildUnavailableDeploySnapshot();
        var service = CreateService(deployProbe: new FakeDeployPreflightProbe(unavailableSnapshot));

        var evaluation = await service.EvaluateWithEvidenceAsync();

        var source = Assert.Single(
            evaluation.Posture.Sources,
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsDeployPreflight);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, source.Completeness);

        var openFindingId = OpsFindingId.Create(OpsFindingsService.RulePendingContractMigrations, new OpsFindingSubject());
        Assert.False(OpsFindingAbsence.IsConfirmed(openFindingId, evaluation, evaluation.EvaluatedAt));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OperateStatusService_WhenMigrationPlanUnavailable_ReportsUnavailableAndUnknownClassification()
    {
        var status = await RunWithMetricsCollectorAsync(async collector =>
        {
            var probe = new FakeDeployPreflightProbe(BuildUnavailableDeploySnapshot());
            var healthSnapshot = new OpsHealthSnapshotService(
                HealthChecks("postgres", HealthStatus.Healthy),
                probe,
                new StaticOptionsMonitor<ControlPlaneOptions>(new()),
                new FakeAlertDispatchHealth(),
                collector,
                Options.Create(new OpsHealthRollupOptions()),
                TimeProvider.System,
                new OpsGpQueueReader(NullLogger<OpsGpQueueReader>.Instance, jobStore: null));
            var findings = CreateService(deployProbe: probe);
            var operateStatus = new OperateStatusService(
                healthSnapshot,
                findings,
                new StaticOptionsMonitor<OperateSloOptions>(new()),
                new StaticOptionsMonitor<ControlPlaneOptions>(new()),
                new ConfigurationBuilder().Build(),
                new OperateOptionalSources(WorkflowStore: null, AgentUsage: null));
            return await operateStatus.GetAsync();
        });

        Assert.Equal("unknown", status.Domains.Migrations.Classification);
        Assert.False(status.Domains.Migrations.UpgradeRequired);
        Assert.Equal(0, status.Domains.Migrations.Pending);
        var serialized = JsonSerializer.SerializeToElement(
            status.Domains.Migrations,
            OperateStatusJsonContext.Default.OperateMigrationsView);
        Assert.True(serialized.TryGetProperty("available", out var available));
        Assert.False(available.GetBoolean());
    }

    private static DeployPreflightSnapshot BuildUnavailableDeploySnapshot()
        => new()
        {
            Status = "blocked",
            ReadyForCoordinatedDeploy = false,
            Message = "Migration planning is temporarily unavailable.",
            Readiness = new DeployPreflightReadinessSnapshot { IsReady = true, StatusCode = 200, Message = "ok" },
            Migration = new DeployPreflightMigrationSnapshot
            {
                LifecycleStatus = "succeeded",
                PlanAvailable = false,
                HasPendingContractScripts = false,
                PendingContractScripts = Array.Empty<string>(),
            },
        };
}
