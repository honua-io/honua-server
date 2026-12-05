// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Alerts;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ScheduledSelfChecks_AppearOnSharedFindingsSurface()
    {
        var source = Substitute.For<IOpsSelfCheckSource>();
        source.HasManagedKey.Returns(true);
        source.ReadManagedKeyHealthAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(false));
        source.CurrentVersion.Returns("2026.1");
        source.ReadIdentityProvidersAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<OpsIdentityProviderHealth>());
        source.ReadLatestReleaseAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<OpsPublishedRelease?>(null));
        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new()),
            new FakeAlertDispatchHealth(), new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            extendedSignals: new OpsFindingsExtendedSignals { SelfChecks = new(TimeProvider.System, source) });

        var evaluation = await service.EvaluateWithEvidenceAsync();

        var finding = Assert.Single(evaluation.Findings, finding => finding.Rule == OpsSelfChecks.ManagedKeyRule);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Null(finding.RecommendedAction);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedSelfCheckCollection_PublishesIncompleteEvidence()
    {
        var source = Substitute.For<IOpsSelfCheckSource>();
        source.CurrentVersion.Returns("2026.1");
        source.ReadIdentityProvidersAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<OpsIdentityProviderHealth>>(new InvalidOperationException()));
        source.ReadLatestReleaseAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<OpsPublishedRelease?>(null));
        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new()),
            new FakeAlertDispatchHealth(), new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            extendedSignals: new OpsFindingsExtendedSignals { SelfChecks = new(TimeProvider.System, source) });

        var evaluation = await service.EvaluateWithEvidenceAsync();

        Assert.Contains(evaluation.Findings, finding => finding.Rule == OpsSelfChecks.CollectionRule);
        Assert.Contains(evaluation.Posture.Sources, item =>
            item.BackendKind != EvidencePostureVocabulary.BackendKinds.Composite
            && !EvidencePostureFactory.IsActionable(item)
            && item.SourceId.Contains("self-check", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_HealthyComposePriorRevision_RetainsLiveConvergenceFinding(bool pinsRelease)
    {
        var desired = "sha256:" + new string('a', 64);
        var prior = "sha256:" + new string('b', 64);
        var controlPlane = new ControlPlaneOptions
        {
            PlatformRelease = new() { Version = "2026.1-rc.2", ServingArtifactReference = desired },
            DeployTargets = [new()
            {
                TargetId = "compose-local",
                TargetKind = DeployTargetKind.LocalCompose,
                Backend = ComposeDeployBackend.AdapterBackendName,
                ArtifactReference = pinsRelease ? desired : null
            }]
        };
        var observer = Substitute.For<IManagedComposeObserver>();
        observer.ReadAsync(Arg.Any<CancellationToken>()).Returns(new OpsManagedTargetHealthView[]
        {
            new()
            {
                TargetId = "compose-local",
                Available = true,
                Status = "Healthy",
                ObservedAt = DateTimeOffset.UtcNow,
                RunningImage = prior,
                ServerVersion = "2026.1-rc.1"
            }
        });
        var evaluation = await CreateService(controlPlaneOptions: controlPlane, managedComposeObserver: observer).EvaluateWithEvidenceAsync();
        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence);
        var payload = DeployExecutionPayload.Parse(finding.RecommendedAction!.ExecutionPayload);
        Assert.Equal(prior, payload!.CurrentRevision);
        Assert.Equal(desired, payload.DesiredRevision);
        Assert.True(OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, finding, out var sources));
        Assert.Contains(sources, source => source.SourceId == ManagedComposeObserver.SourceId);
        Assert.DoesNotContain(sources, source => source.SourceId == EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ServiceFailsAgainAfterRestart_UsesNewFindingIdentity()
    {
        var observer = Substitute.For<IManagedComposeObserver>();
        var ids = new List<string>();
        foreach (var incarnation in new[] { new string('a', 64), new string('b', 64) })
        {
            observer.ReadAsync(Arg.Any<CancellationToken>()).Returns(new OpsManagedTargetHealthView[]
            {
                new() { TargetId = "compose-local", Available = true, Status = "Unhealthy", ObservedAt = DateTimeOffset.UtcNow,
                    ServiceIncarnations = new Dictionary<string, string> { ["honua"] = incarnation },
                    Services = [new() { Name = "honua", Status = "Unhealthy", DurationMs = 0 }] }
            });
            var finding = Assert.Single(await CreateService(managedComposeObserver: observer).EvaluateAsync());
            Assert.NotNull(finding.RecommendedAction);
            ids.Add(finding.Id);
        }
        Assert.NotEqual(ids[0], ids[1]);
    }

    [UnitTheory]
    [InlineData("honua")]
    [InlineData("postgres")]
    [InlineData("redis")]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ManagedServiceDown_ProposesTargetBoundApprovalRequiredRestart(string serviceName)
    {
        var observer = Substitute.For<IManagedComposeObserver>();
        observer.ReadAsync(Arg.Any<CancellationToken>()).Returns(new OpsManagedTargetHealthView[]
        {
            new() { TargetId = "compose-local", Available = true, Status = "Unhealthy", ObservedAt = DateTimeOffset.UtcNow,
                Services = [new() { Name = serviceName, Status = "Unhealthy", Description = "stopped", DurationMs = 0 }] }
        });
        var evaluation = await CreateService(managedComposeObserver: observer).EvaluateWithEvidenceAsync();
        var finding = Assert.Single(evaluation.Findings, finding => finding.Rule == OpsFindingsService.RuleManagedComposeService);
        Assert.Equal("compose-local", finding.Subject.TargetId);
        Assert.Equal(serviceName, finding.Subject.WorkloadId);
        var action = Assert.IsType<OpsFindingRecommendedAction>(finding.RecommendedAction);
        Assert.False(action.AutoSafe);
        Assert.Equal(OpsActionNames.ComposeRestartService, action.ActionDiscriminator);
        var payload = OpsActionRequest.Parse(action.ExecutionPayload);
        Assert.Equal("compose-local", payload.Target);
        Assert.Equal(serviceName, payload.Service);
        Assert.True(OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, finding, out _));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ManagedObservationUnavailable_EmitsWarningWithoutRestart()
    {
        var observer = Substitute.For<IManagedComposeObserver>();
        observer.ReadAsync(Arg.Any<CancellationToken>()).Returns(new OpsManagedTargetHealthView[]
        {
            new() { TargetId = "compose-local", Available = false, Status = "Unknown", ObservedAt = DateTimeOffset.UtcNow }
        });
        var evaluation = await CreateService(managedComposeObserver: observer).EvaluateWithEvidenceAsync();
        var finding = Assert.Single(evaluation.Findings, finding => finding.Rule == OpsFindingsService.RuleManagedComposeService);
        Assert.Null(finding.RecommendedAction);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.False(OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, finding, out _));
    }

    [UnitTheory]
    [InlineData(2, 2)]
    [InlineData(600, 500)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_AlertDispatchDeadLetters_ProducesCriticalFindingWithRedriveAction(int deadLetters, int expectedBound)
    {
        // The registered alerts.redrive_dead_letters actuator means dead-letters now
        // carry a real recommended action instead of being purely informational.
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            IsDispatcherRunning = true,
            LastBacklog = new AlertDispatchBacklog { PendingCount = 3, DeadLetteredCount = deadLetters },
        };
        var service = CreateService(alertHealth: alertHealth);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Equal("alert-dispatch", finding.Subject.Channel);
        Assert.NotNull(finding.RecommendedAction);
        Assert.Equal(OperationClass.AdminConfigChange, finding.RecommendedAction!.Kind);
        Assert.Contains("\"action\":\"alerts.redrive_dead_letters\"", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
        Assert.Contains($"\"maxCount\":{expectedBound}", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
        Assert.Equal(expectedBound, finding.RecommendedAction.BlastRadius);
        Assert.False(finding.RecommendedAction.AutoSafe);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_AlertDispatchPendingBacklogOnly_ProducesWarningFindingWithNoAction()
    {
        // A pending-only backlog (no dead-letters yet) has no safe redrive target: informational.
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            IsDispatcherRunning = true,
            LastBacklog = new AlertDispatchBacklog { PendingCount = 300, DeadLetteredCount = 0 },
        };
        var service = CreateService(alertHealth: alertHealth);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Null(finding.RecommendedAction);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ChannelDeadLetters_ProducesScopedApprovalOnlyPauseFinding()
    {
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            IsDispatcherRunning = true,
            LastBacklog = new AlertDispatchBacklog
            {
                PendingCount = 8,
                DeadLetteredCount = 2,
                Channels =
                [
                    new AlertDispatchChannelBacklog
                    {
                        ChannelType = AlertChannelType.Email,
                        IsPaused = false,
                        PendingCount = 3,
                        RetryingCount = 2,
                        DeadLetteredCount = 2,
                        OldestItemAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                    },
                    new AlertDispatchChannelBacklog
                    {
                        ChannelType = AlertChannelType.Webhook,
                        IsPaused = false,
                        PendingCount = 3,
                        RetryingCount = 0,
                        DeadLetteredCount = 0,
                        OldestItemAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    },
                ],
            },
        };
        var service = CreateService(alertHealth: alertHealth);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleAlertDispatchChannelFailure);
        Assert.Equal("email", finding.Subject.Channel);
        Assert.NotNull(finding.RecommendedAction);
        Assert.Equal(OpsActionNames.PauseChannel, finding.RecommendedAction!.ActionDiscriminator);
        Assert.False(finding.RecommendedAction.AutoSafe);
        Assert.Equal(7, finding.RecommendedAction.BlastRadius);
        Assert.Contains("\"channel\":\"email\"", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
        Assert.DoesNotContain("webhook", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_AlreadyPausedFailingChannel_ProducesEvidenceWithoutAnotherAction()
    {
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            LastBacklog = new AlertDispatchBacklog
            {
                PendingCount = 0,
                DeadLetteredCount = 1,
                Channels =
                [
                    new AlertDispatchChannelBacklog
                    {
                        ChannelType = AlertChannelType.Slack,
                        IsPaused = true,
                        PendingCount = 0,
                        RetryingCount = 0,
                        DeadLetteredCount = 1,
                        OldestItemAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    },
                ],
            },
        };
        var service = CreateService(alertHealth: alertHealth);

        var finding = (await service.EvaluateAsync())
            .Single(f => f.Rule == OpsFindingsService.RuleAlertDispatchChannelFailure);

        Assert.Equal("slack", finding.Subject.Channel);
        Assert.Null(finding.RecommendedAction);
        Assert.Contains("already paused", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_AlertDispatchBelowThresholds_ProducesNoFinding()
    {
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            LastBacklog = new AlertDispatchBacklog { PendingCount = 1, DeadLetteredCount = 0 },
        };
        var service = CreateService(alertHealth: alertHealth);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PlatformReleaseSkew_ProducesInformationalWarningWithNoAction()
    {
        var controlPlane = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                ServingArtifactReference = "registry/honua-serving:2026.07.0",
            },
            DeployTargets =
            [
                new DeployTargetOptions { TargetId = "serving-a", ArtifactReference = "registry/honua-serving:OLD" },
            ],
        };
        var service = CreateService(controlPlaneOptions: controlPlane);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RulePlatformReleaseSkew);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Null(finding.RecommendedAction);
        Assert.Equal("2026.07.0", finding.Subject.ReleaseVersion);
        Assert.Contains(finding.EvidenceRefs, e => e.Contains("serving-a", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PendingContractMigrations_ProducesWarningWithNoAction()
    {
        var probe = new FakeDeployPreflightProbe(BuildDeploySnapshot(
            hasPendingContractScripts: true,
            pendingContractScripts: ["V42__contract_drop_legacy.sql"]));
        var service = CreateService(deployProbe: probe);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RulePendingContractMigrations);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Null(finding.RecommendedAction);
        Assert.Contains(finding.EvidenceRefs, e => e.Contains("V42__contract_drop_legacy.sql", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_GpQueueDepthAboveThreshold_ProducesWarningWithNoAction()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new List<ExecutionJobRecord>
            {
                BuildJob("j1", ExecutionJobStatus.Queued, "aws-batch"),
                BuildJob("j2", ExecutionJobStatus.Running, "aws-batch"),
                BuildJob("j3", ExecutionJobStatus.Provisioning, "k8s"),
            });
        jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [] });
        var options = new OpsFindingsOptions { GpQueueDepthThreshold = 2 };
        var service = CreateService(jobStore: jobStore, options: options);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleGpQueueDepth);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Null(finding.RecommendedAction);
        Assert.Contains("3", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DeployManualInterventionWithPriorRevision_ProducesCriticalFindingWithRollbackAction()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        StubStuckDeploys(workflowStore, BuildDeployOperation("op-1", WorkflowOperationStatus.ManualInterventionRequired, currentRevision: "rev-9", desiredRevision: "rev-10"));
        var service = CreateService(workflowStore: workflowStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleDeployManualIntervention);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Equal("op-1", finding.Subject.OperationId);
        Assert.NotNull(finding.RecommendedAction);
        Assert.Equal(OperationClass.Deploy, finding.RecommendedAction!.Kind);
        // The rollback payload must target the prior revision (rev-9), not the failing desired revision.
        Assert.Contains("rev-9", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
        Assert.Contains("\"targetId\":\"target-op-1\"", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
        Assert.Contains("\"rollback\":true", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DeployManualInterventionWithoutPriorRevision_ProducesInformationalFinding()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        StubStuckDeploys(workflowStore, BuildDeployOperation("op-2", WorkflowOperationStatus.ManualInterventionRequired, currentRevision: null, desiredRevision: "rev-10"));
        var service = CreateService(workflowStore: workflowStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleDeployManualIntervention);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Null(finding.RecommendedAction);
    }

    [UnitTheory]
    [InlineData("succeeded")]
    [InlineData("in-flight")]
    [InlineData("stuck")]
    [InlineData("failed")]
    [InlineData("rolled-back")]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DeployManualInterventionSupersededByLaterDeployOfTarget_ProducesNoFindingForIt(string later)
    {
        var stuck = BuildDeployOperation("op-old", WorkflowOperationStatus.ManualInterventionRequired, "rev-1", "rev-2") with
        {
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
        };
        var newer = BuildDeployOperation("op-new", later switch
        {
            "succeeded" => WorkflowOperationStatus.Succeeded,
            "in-flight" => WorkflowOperationStatus.Reconciling,
            "failed" => WorkflowOperationStatus.Failed,
            "rolled-back" => WorkflowOperationStatus.RolledBack,
            _ => WorkflowOperationStatus.ManualInterventionRequired,
        }, "rev-1", "rev-3") with
        {
            Deploy = stuck.Deploy! with { DesiredRevision = "rev-3" },
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        switch (later)
        {
            case "succeeded":
                StubStuckDeploys(workflowStore, stuck);
                workflowStore.GetMostRecentSucceededDeployByTargetAsync(stuck.Deploy!.TargetId, Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<WorkflowOperationRecord?>(newer));
                break;
            case "in-flight":
                StubStuckDeploys(workflowStore, stuck);
                workflowStore.ListActiveAsync(Arg.Any<WorkflowOperationKind?>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<WorkflowOperationRecord>>([newer]));
                break;
            case "failed":
            case "rolled-back":
                StubStuckDeploys(workflowStore, stuck);
                workflowStore.HasLaterDeployOfTargetAsync(stuck, Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<bool?>(true));
                break;
            default:
                StubStuckDeploys(workflowStore, newer, stuck);
                break;
        }

        var findings = await CreateService(workflowStore: workflowStore).EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Subject.OperationId == "op-old");
        string[] expected = later == "stuck" ? ["op-new"] : [];
        Assert.Equal(
            expected,
            findings.Where(f => f.Rule == OpsFindingsService.RuleDeployManualIntervention).Select(f => f.Subject.OperationId));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DeployManualInterventionCreationHistoryUnknown_WithholdsFindingAndPublishesPartial()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        var stuck = BuildDeployOperation("op-legacy", WorkflowOperationStatus.ManualInterventionRequired, "rev-1", "rev-2");
        StubStuckDeploys(workflowStore, stuck);
        workflowStore.HasLaterDeployOfTargetAsync(stuck, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<bool?>(null));

        var evaluation = await CreateService(workflowStore: workflowStore).EvaluateWithEvidenceAsync();

        Assert.DoesNotContain(evaluation.Findings, f => f.Rule == OpsFindingsService.RuleDeployManualIntervention);
        var source = evaluation.Posture.Sources.Single(
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, source.Completeness);
        Assert.Contains($"deploy-target:{stuck.Deploy!.TargetId}:creation-history", source.Coverage?.ExpectedComponentIds ?? []);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DeployManualInterventionTargetIndexUnreadable_WithholdsFindingAndPublishesPartial()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        var stuck = BuildDeployOperation("op-3", WorkflowOperationStatus.ManualInterventionRequired, "rev-1", "rev-2");
        StubStuckDeploys(workflowStore, stuck);
        workflowStore.GetMostRecentSucceededDeployByTargetAsync(stuck.Deploy!.TargetId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkflowOperationRecord?>(new InvalidOperationException("index read denied")));

        var evaluation = await CreateService(workflowStore: workflowStore).EvaluateWithEvidenceAsync();

        // Whether a later deploy resolved it is unknown, so no rollback is offered for it.
        Assert.DoesNotContain(evaluation.Findings, f => f.Rule == OpsFindingsService.RuleDeployManualIntervention);
        var source = evaluation.Posture.Sources.Single(
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, source.Completeness);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DeployManualInterventionQueryStillHasMoreAtBound_PublishesPartial()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        workflowStore.HasLaterDeployOfTargetAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<bool?>(false));
        var pages = 0;
        workflowStore.QueryAsync(Arg.Any<WorkflowOperationQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.Arg<WorkflowOperationQuery>();
                pages++;
                return Task.FromResult(new WorkflowOperationPage
                {
                    Items =
                    [
                        BuildDeployOperation(
                            $"op-page-{query.Page}", WorkflowOperationStatus.ManualInterventionRequired, "rev-1", "rev-2"),
                    ],
                    Page = query.Page,
                    PageSize = query.PageSize,
                    TotalCount = int.MaxValue,
                    HasMore = true,
                });
            });

        var evaluation = await CreateService(workflowStore: workflowStore).EvaluateWithEvidenceAsync();

        Assert.Equal(5, pages);
        Assert.Equal(5, evaluation.Findings.Count(f => f.Rule == OpsFindingsService.RuleDeployManualIntervention));
        var source = evaluation.Posture.Sources.Single(
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, source.Completeness);
        var coverage = Assert.IsType<EvidenceSourceCoverage>(source.Coverage);
        Assert.Contains("manual-intervention-deploy-operations:beyond-page-5", coverage.ExpectedComponentIds ?? []);
        Assert.DoesNotContain("manual-intervention-deploy-operations:beyond-page-5", coverage.IncludedComponentIds ?? []);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DeployManualInterventionQueryTruncatedWithNoNextPage_PublishesPartial()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        var pages = 0;
        workflowStore.QueryAsync(Arg.Any<WorkflowOperationQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.Arg<WorkflowOperationQuery>();
                pages++;
                return Task.FromResult(new WorkflowOperationPage
                {
                    Items = [],
                    Page = query.Page,
                    PageSize = query.PageSize,
                    TotalCount = 0,
                    HasMore = false,
                    IsTruncated = true,
                });
            });

        var evaluation = await CreateService(workflowStore: workflowStore).EvaluateWithEvidenceAsync();

        Assert.Equal(1, pages);
        var source = evaluation.Posture.Sources.Single(
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, source.Completeness);
        var coverage = Assert.IsType<EvidenceSourceCoverage>(source.Coverage);
        Assert.Contains("manual-intervention-deploy-operations:beyond-materialization-window", coverage.ExpectedComponentIds ?? []);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DeployManualInterventionQueryEarlierTruncationStillPublishesPartial()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        var pages = 0;
        workflowStore.QueryAsync(Arg.Any<WorkflowOperationQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.Arg<WorkflowOperationQuery>();
                pages++;
                return Task.FromResult(new WorkflowOperationPage
                {
                    Items = [],
                    Page = query.Page,
                    PageSize = query.PageSize,
                    TotalCount = 0,
                    HasMore = query.Page == 1,
                    IsTruncated = query.Page == 1,
                });
            });

        var evaluation = await CreateService(workflowStore: workflowStore).EvaluateWithEvidenceAsync();

        Assert.Equal(2, pages);
        var source = evaluation.Posture.Sources.Single(
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, source.Completeness);
        var coverage = Assert.IsType<EvidenceSourceCoverage>(source.Coverage);
        Assert.Contains("manual-intervention-deploy-operations:beyond-materialization-window", coverage.ExpectedComponentIds ?? []);
    }

    private static void StubStuckDeploys(IWorkflowOperationStore workflowStore, params WorkflowOperationRecord[] operations)
    {
        workflowStore.HasLaterDeployOfTargetAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<bool?>(false));
        workflowStore.QueryAsync(
                Arg.Is<WorkflowOperationQuery>(query =>
                    query.Kind == WorkflowOperationKind.Deploy
                    && query.Status == WorkflowOperationStatus.ManualInterventionRequired),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new WorkflowOperationPage
            {
                Items = call.Arg<WorkflowOperationQuery>().Page == 1 ? operations : [],
                Page = call.Arg<WorkflowOperationQuery>().Page,
                PageSize = call.Arg<WorkflowOperationQuery>().PageSize,
                TotalCount = operations.Length,
                HasMore = false,
            }));
    }

    [UnitTheory]
    [InlineData(8, 1, 300)]
    [InlineData(10, 10, 0)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_AnonymousAdmissionActive_ExplainsTemporaryLimit(int inFlight, int queued, double queueWaitMs)
    {
        var gate = Substitute.For<IRuntimeTunableAdmissionGate>();
        gate.GetPressure().Returns(new DatabaseAdmissionPressure(inFlight, 10, queued, queueWaitMs, 0));
        var service = CreateService(admissionGate: gate);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, finding => finding.Rule == "anonymous-pressure-admission");
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Contains("anonymous", finding.Explanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("automatically", finding.Explanation, StringComparison.OrdinalIgnoreCase);
        Assert.Null(finding.RecommendedAction);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_AnonymousAdmissionPressureClears_RemovesFindingDespitePastTimeouts()
    {
        var gate = Substitute.For<IRuntimeTunableAdmissionGate>();
        gate.GetPressure().Returns(new DatabaseAdmissionPressure(8, 10, 1, 300, 0));
        var service = CreateService(admissionGate: gate);
        Assert.Contains(await service.EvaluateAsync(), finding => finding.Rule == "anonymous-pressure-admission");

        gate.GetPressure().Returns(new DatabaseAdmissionPressure(1, 10, 0, 0, 20));

        Assert.DoesNotContain(await service.EvaluateAsync(), finding => finding.Rule == "anonymous-pressure-admission");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DbPoolPressureWithAdmissionGateHeadroom_ProducesCriticalFindingWithTuneAction()
    {
        var pressureSignal = new FakeDatabasePressureSignal
        {
            Snapshot = new DatabasePressureSnapshot(
                HasConnectionPoolUtilization: true,
                ConnectionPoolUtilization: 0.95,
                ConnectionAcquisitionTimeouts: 10,
                ConnectionAcquisitionFailures: 1),
        };
        var admissionGate = new FakeAdmissionGate { CurrentLimit = 40, MinLimit = 5, MaxLimit = 100 };
        var service = CreateService(databasePressureSignal: pressureSignal, admissionGate: admissionGate);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleDbBoundedAdmissionPressure);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.NotNull(finding.RecommendedAction);
        Assert.Equal(OperationClass.AdminConfigChange, finding.RecommendedAction!.Kind);
        Assert.Contains("\"action\":\"db.tune_bounded_admission\"", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
        // The tuned target must be strictly below the current limit.
        Assert.Contains("\"limit\":30", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DbPoolPressureWithoutAdmissionGate_ProducesInformationalFinding()
    {
        var pressureSignal = new FakeDatabasePressureSignal
        {
            Snapshot = new DatabasePressureSnapshot(
                HasConnectionPoolUtilization: true,
                ConnectionPoolUtilization: 0.95,
                ConnectionAcquisitionTimeouts: 10,
                ConnectionAcquisitionFailures: 1),
        };
        var service = CreateService(databasePressureSignal: pressureSignal);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleDbBoundedAdmissionPressure);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Null(finding.RecommendedAction);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DbPoolBelowThresholds_ProducesNoFinding()
    {
        var pressureSignal = new FakeDatabasePressureSignal
        {
            Snapshot = new DatabasePressureSnapshot(
                HasConnectionPoolUtilization: true,
                ConnectionPoolUtilization: 0.10,
                ConnectionAcquisitionTimeouts: 0,
                ConnectionAcquisitionFailures: 0),
        };
        var service = CreateService(databasePressureSignal: pressureSignal);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleDbBoundedAdmissionPressure);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_DbPoolPressure_FromRealAdmissionGateExhaustion_FiresFinding()
    {
        using var gate = new QueryConcurrencyGate(new ConnectionLimits
        {
            MaxConcurrentQueries = 1,
            ConnectionAcquisitionTimeoutSeconds = 1,
        });

        Assert.True(await gate.WaitAsync(CancellationToken.None));
        Assert.False(await gate.WaitAsync(CancellationToken.None), "the pool is exhausted");

        var pressureSignal = new AdmissionGateDatabasePressureSignal(gate);
        var service = CreateService(databasePressureSignal: pressureSignal, admissionGate: gate);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleDbBoundedAdmissionPressure);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ServingLatencySloBreach_ProducesInformationalWarning()
    {
        var now = DateTimeOffset.UtcNow;
        var rollupStore = Substitute.For<IOpsHealthRollupStore>();
        ReturnsSustainedLatency(rollupStore, now, new OpsHealthLatencyPoint
        {
            Protocol = "OgcApiFeatures",
            RequestCount = 100,
            ErrorCount = 0,
            P50Ms = 100,
            P95Ms = 5000,
            P99Ms = 6000,
            MaxMs = 7000,
        });
        var service = CreateService(rollupStore: rollupStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Null(finding.RecommendedAction);
        Assert.Equal("OgcApiFeatures", finding.Subject.Protocol);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ServingErrorRateSloBreach_ProducesInformationalWarning()
    {
        var now = DateTimeOffset.UtcNow;
        var rollupStore = Substitute.For<IOpsHealthRollupStore>();
        ReturnsSustainedLatency(rollupStore, now, new OpsHealthLatencyPoint
        {
            Protocol = "WMS",
            RequestCount = 100,
            ErrorCount = 8,
            P50Ms = 50,
            P95Ms = 150,
            P99Ms = 200,
            MaxMs = 250,
        });
        var service = CreateService(rollupStore: rollupStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Null(finding.RecommendedAction);
        Assert.Equal("WMS", finding.Subject.Protocol);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ServingLatencyBelowThresholds_ProducesNoFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var rollupStore = Substitute.For<IOpsHealthRollupStore>();
        rollupStore.ReadLatencyAsync(OpsHealthRollupTier.OneMinute, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new List<OpsHealthLatencyRow>
            {
                new()
                {
                    ReplicaId = "replica-1",
                    BucketStart = now.AddMinutes(-1),
                    Point = new OpsHealthLatencyPoint
                    {
                        Protocol = "OgcApiFeatures",
                        RequestCount = 100,
                        ErrorCount = 0,
                        P50Ms = 50,
                        P95Ms = 150,
                        P99Ms = 200,
                        MaxMs = 250,
                    },
                },
            });
        var service = CreateService(rollupStore: rollupStore);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ServingLatencyBelowMinSampleCount_SuppressesFinding()
    {
        // A huge p95 from a single unlucky request must NOT flap a finding. The min-sample guard
        // (default 20) suppresses protocols with too few in-window requests to be statistically meaningful.
        var now = DateTimeOffset.UtcNow;
        var rollupStore = Substitute.For<IOpsHealthRollupStore>();
        rollupStore.ReadLatencyAsync(OpsHealthRollupTier.OneMinute, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new List<OpsHealthLatencyRow>
            {
                new()
                {
                    ReplicaId = "replica-1",
                    BucketStart = now.AddMinutes(-1),
                    Point = new OpsHealthLatencyPoint
                    {
                        Protocol = "OgcApiFeatures",
                        RequestCount = 1,
                        ErrorCount = 1,
                        P50Ms = 30000,
                        P95Ms = 30000,
                        P99Ms = 30000,
                        MaxMs = 30000,
                    },
                },
            });
        var service = CreateService(rollupStore: rollupStore);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ServingP99BreachWithP95BelowThreshold_ProducesFinding()
    {
        // The p99 tail catches a slow-outlier regression that a p95-only check misses.
        var now = DateTimeOffset.UtcNow;
        var rollupStore = Substitute.For<IOpsHealthRollupStore>();
        ReturnsSustainedLatency(rollupStore, now, new OpsHealthLatencyPoint
        {
            Protocol = "OgcApiFeatures",
            RequestCount = 500,
            ErrorCount = 0,
            P50Ms = 50,
            P95Ms = 200,      // below the 2000ms p95 threshold
            P99Ms = 8000,     // above the 5000ms p99 threshold
            MaxMs = 12000,
        });
        var service = CreateService(rollupStore: rollupStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Equal("OgcApiFeatures", finding.Subject.Protocol);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PlatformReleaseRuntimeDivergence_UnknownTargetTreatedAsDivergent()
    {
        var controlPlane = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                ServingArtifactReference = "registry/honua-serving:2026.07.0",
                Workers = [new PlatformReleaseWorkerImageOptions { ArtifactReference = "registry/honua-worker:2026.07.0" }],
            },
            DeployTargets = [new DeployTargetOptions { TargetId = "serving-a" }],
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        workflowStore.GetMostRecentSucceededDeployByTargetAsync("serving-a", Arg.Any<CancellationToken>())
            .Returns((WorkflowOperationRecord?)null);
        var service = CreateService(controlPlaneOptions: controlPlane, workflowStore: workflowStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Equal("serving-a", finding.Subject.TargetId);
        Assert.Equal("2026.07.0", finding.Subject.ReleaseVersion);
        Assert.NotNull(finding.RecommendedAction);
        Assert.Equal(OperationClass.Deploy, finding.RecommendedAction!.Kind);
        Assert.Contains("registry/honua-serving:2026.07.0", finding.RecommendedAction.ExecutionPayload, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PlatformReleaseRuntimeDivergence_MismatchedLastAppliedRevisionIsDivergent()
    {
        var controlPlane = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                ServingArtifactReference = "registry/honua-serving:2026.07.0",
                Workers = [new PlatformReleaseWorkerImageOptions { ArtifactReference = "registry/honua-worker:2026.07.0" }],
            },
            DeployTargets = [new DeployTargetOptions { TargetId = "serving-a" }],
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        workflowStore.GetMostRecentSucceededDeployByTargetAsync("serving-a", Arg.Any<CancellationToken>())
            .Returns(BuildSucceededDeployOperation("op-1", "serving-a", "registry/honua-serving:OLD"));
        var service = CreateService(controlPlaneOptions: controlPlane, workflowStore: workflowStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence);
        Assert.Contains("registry/honua-serving:OLD", finding.EvidenceRefs.First(e => e.StartsWith("terminal-index:", StringComparison.Ordinal)));
        Assert.NotNull(finding.RecommendedAction);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PlatformReleaseRuntimeDivergence_ConvergedTargetProducesNoFinding()
    {
        var controlPlane = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                ServingArtifactReference = "registry/honua-serving:2026.07.0",
                Workers = [new PlatformReleaseWorkerImageOptions { ArtifactReference = "registry/honua-worker:2026.07.0" }],
            },
            DeployTargets = [new DeployTargetOptions { TargetId = "serving-a" }],
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        workflowStore.GetMostRecentSucceededDeployByTargetAsync("serving-a", Arg.Any<CancellationToken>())
            .Returns(BuildSucceededDeployOperation("op-1", "serving-a", "registry/honua-serving:2026.07.0"));
        var service = CreateService(controlPlaneOptions: controlPlane, workflowStore: workflowStore);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PlatformReleaseRuntimeDivergence_ConfigPinnedTargetIsSkipped()
    {
        // A target with an explicit ArtifactReference pin is the platform-release-skew rule's concern —
        // config-derived skew cannot be cleared at runtime, so this rule must not also fire for it.
        var controlPlane = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                ServingArtifactReference = "registry/honua-serving:2026.07.0",
                Workers = [new PlatformReleaseWorkerImageOptions { ArtifactReference = "registry/honua-worker:2026.07.0" }],
            },
            DeployTargets = [new DeployTargetOptions { TargetId = "serving-pinned", ArtifactReference = "registry/honua-serving:PINNED" }],
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        var service = CreateService(controlPlaneOptions: controlPlane, workflowStore: workflowStore);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence);
        await workflowStore.DidNotReceive().GetMostRecentSucceededDeployByTargetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PlatformReleaseRuntimeDivergence_NoReleaseDeclared_ProducesNoFinding()
    {
        var controlPlane = new ControlPlaneOptions
        {
            DeployTargets = [new DeployTargetOptions { TargetId = "serving-a" }],
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        var service = CreateService(controlPlaneOptions: controlPlane, workflowStore: workflowStore);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AllRecommendedActions_AdminConfigChangeActionNamesAreRegistered()
    {
        // Every recommendedAction's embedded ops-action name (for AdminConfigChange-kind
        // actions) must exist in the actuator registry — enumerate both sides and assert subset.
        var registeredActions = new[]
        {
            OpsActionExecutionPayloads.RedriveDeadLetters(),
            OpsActionExecutionPayloads.TuneBoundedAdmission(10),
        };

        foreach (var action in registeredActions.Select(payload =>
        {
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            return document.RootElement.GetProperty("action").GetString();
        }))
        {
            Assert.NotNull(action);
            Assert.True(
                OpsActionCatalog.IsRegistered(action!),
                $"Ops-findings action '{action}' is not a registered actuator in OpsActionCatalog.");
        }
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_HealthyInstance_ProducesNoFindings()
    {
        var service = CreateService();

        var findings = await service.EvaluateAsync();

        Assert.Empty(findings);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FindingIds_AreDeterministicAcrossEvaluations()
    {
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            LastBacklog = new AlertDispatchBacklog { PendingCount = 1, DeadLetteredCount = 5 },
        };
        var service = CreateService(alertHealth: alertHealth);

        var first = await service.EvaluateAsync();
        var second = await service.EvaluateAsync();

        Assert.Equal(
            first.Single(f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog).Id,
            second.Single(f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog).Id);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_UnknownFinding_ReturnsFindingNotFound()
    {
        var service = CreateService();

        var result = await service.ProposeAsync("does-not-exist");

        Assert.Equal(OpsFindingProposalStatus.FindingNotFound, result.Status);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_Lineage_UnknownFinding_EchoesTheVerifiedRootOnTheShippedResponse()
    {
        const string root = "urn:honua:provisioning:0123456789abcdef0123456789abcdef";
        var service = CreateService();

        var result = await service.ProposeAsync("does-not-exist", root);

        Assert.Equal(OpsFindingProposalStatus.FindingNotFound, result.Status);
        Assert.Equal(root, result.RootProvisioningOperationId);
        var json = JsonSerializer.Serialize(
            OpsObservabilityEndpoints.ToProposeResponse(result),
            OpsObservabilityJsonContext.Default.OpsFindingProposeResponse);
        Assert.Contains($"\"rootProvisioningOperationId\":\"{root}\"", json, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_Lineage_MalformedRoot_IsRejected()
    {
        var service = CreateService();

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ProposeAsync("does-not-exist", "not-a-root"));

        Assert.Contains("rootProvisioningOperationId", exception.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_Lineage_MismatchedLinkedRoot_RejectsWithoutCallingTheGateway()
    {
        const string recorded = "urn:honua:provisioning:0123456789abcdef0123456789abcdef";
        const string supplied = "urn:honua:provisioning:ffffffffffffffffffffffffffffffff";
        var operation = BuildDeployOperation(
            "op-lineage",
            WorkflowOperationStatus.ManualInterventionRequired,
            currentRevision: "rev-1",
            desiredRevision: "rev-2") with
        {
            RootProvisioningOperationId = recorded,
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        StubStuckDeploys(workflowStore, operation);
        workflowStore.GetAsync(operation.OperationId, Arg.Any<CancellationToken>()).Returns(operation);
        var gateway = Substitute.For<IOperationGateway>();
        var service = CreateService(workflowStore: workflowStore, gateway: gateway);
        var finding = (await service.EvaluateAsync()).Single(f => f.Rule == OpsFindingsService.RuleDeployManualIntervention);

        var exception = await Assert.ThrowsAsync<ResourceConflictException>(() =>
            service.ProposeAsync(finding.Id, supplied));

        Assert.Contains("provisioning root", exception.Message, StringComparison.Ordinal);
        await gateway.DidNotReceive().RouteAsync(Arg.Any<OperationGatewayRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_Lineage_MatchingRoot_StampsTheGatewayRequestAndTheResult()
    {
        const string root = "urn:honua:provisioning:0123456789abcdef0123456789abcdef";
        var operation = BuildDeployOperation(
            "op-lineage-match",
            WorkflowOperationStatus.ManualInterventionRequired,
            currentRevision: "rev-1",
            desiredRevision: "rev-2") with
        {
            RootProvisioningOperationId = root,
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        StubStuckDeploys(workflowStore, operation);
        workflowStore.GetAsync(operation.OperationId, Arg.Any<CancellationToken>()).Returns(operation);
        var gateway = Substitute.For<IOperationGateway>();
        gateway.RouteAsync(Arg.Any<OperationGatewayRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.ProposalCreated,
                Decision = new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "test"),
                ProposalId = "proposal-lineage",
            });
        var service = CreateService(workflowStore: workflowStore, gateway: gateway);
        var finding = (await service.EvaluateAsync()).Single(f => f.Rule == OpsFindingsService.RuleDeployManualIntervention);

        var result = await service.ProposeAsync(finding.Id, root);

        Assert.Equal(root, result.RootProvisioningOperationId);
        await gateway.Received(1).RouteAsync(
            Arg.Is<OperationGatewayRequest>(request => request.RootProvisioningOperationId == root),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_InformationalFinding_ReturnsNoRecommendedAction()
    {
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            LastBacklog = new AlertDispatchBacklog { PendingCount = 300, DeadLetteredCount = 0 },
        };
        var service = CreateService(alertHealth: alertHealth);
        var finding = (await service.EvaluateAsync()).Single(f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog);

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.NoRecommendedAction, result.Status);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_ActionableFinding_RoutesThroughGatewayKeyedOnFindingId()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        StubStuckDeploys(workflowStore, BuildDeployOperation("op-7", WorkflowOperationStatus.ManualInterventionRequired, currentRevision: "rev-1", desiredRevision: "rev-2"));

        var gateway = Substitute.For<IOperationGateway>();
        gateway.RouteAsync(Arg.Any<OperationGatewayRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.ProposalCreated,
                Decision = new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "test"),
                ProposalId = "proposal-42",
            });

        var service = CreateService(workflowStore: workflowStore, gateway: gateway);
        var finding = (await service.EvaluateAsync()).Single(f => f.Rule == OpsFindingsService.RuleDeployManualIntervention);

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.ProposalCreated, result.Status);
        Assert.Equal("proposal-42", result.ProposalId);
        await gateway.Received(1).RouteAsync(
            Arg.Is<OperationGatewayRequest>(r =>
                r.Kind == OperationClass.Deploy &&
                r.RequestedByAgent == OpsFindingsService.RequestedByAgent &&
                r.IdempotencyKey == finding.Id),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_CapturesBacklogAndTimestampOnceForTheWholeEvaluation()
    {
        var observedAt = DateTimeOffset.UtcNow.AddHours(-1);
        var reads = 0;
        var health = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            IsDispatcherRunning = true,
            LastPollAt = DateTimeOffset.UtcNow,
            ObservationReader = () => ++reads == 1
                ? new AlertDispatchObservation(new AlertDispatchBacklog { PendingCount = 3, DeadLetteredCount = 2 }, observedAt)
                : new AlertDispatchObservation(new AlertDispatchBacklog { PendingCount = 0, DeadLetteredCount = 0 }, DateTimeOffset.UtcNow),
        };
        var evaluation = await CreateService(alertHealth: health).EvaluateWithEvidenceAsync();
        Assert.Equal(1, reads);
        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleAlertDispatchBacklog);
        Assert.Equal(2, finding.RecommendedAction!.BlastRadius);
        var source = Assert.Single(evaluation.Posture.Sources,
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch);
        Assert.Equal(observedAt, source.ObservedAt);
        Assert.Equal(observedAt, source.LastSuccessfulAt);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.Stale, source.ReasonCodes);
    }

    [Theory]
    [InlineData("backendOutage")]
    [InlineData("neverSucceeded")]
    [InlineData("stale")]
    [InlineData("freshAttemptStaleObservation")]
    [InlineData("futureObservation")]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_IncompleteRequiredSourceEvidence_BlocksWithZeroGatewayCalls(string scenario)
    {
        // The posture is derived from the live signal the rule read, so each scenario degrades the
        // real alert-dispatch heartbeat rather than injecting a synthetic envelope.
        var now = DateTimeOffset.UtcNow;
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            IsDispatcherRunning = true,
            LastBacklog = new AlertDispatchBacklog { PendingCount = 3, DeadLetteredCount = 2 },
            IsStoragePollFailing = scenario == "backendOutage",
            SuccessfulBacklogAt = scenario == "freshAttemptStaleObservation" ? now.AddHours(-1) : null,
            LastPollAt = scenario switch
            {
                "backendOutage" => now,
                "freshAttemptStaleObservation" => now,
                "neverSucceeded" => null,
                "stale" => now.AddHours(-1),
                "futureObservation" => now.AddHours(1),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            },
        };
        var gateway = Substitute.For<IOperationGateway>();
        var service = CreateService(alertHealth: alertHealth, gateway: gateway);

        // Bounded diagnostic data is still produced; only the action is withheld.
        var evaluation = await service.EvaluateWithEvidenceAsync();
        var finding = evaluation.Findings.Single(f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog);
        var source = evaluation.Posture.Sources.Single(
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch);
        Assert.NotEqual(EvidencePostureVocabulary.Completeness.Complete, source.Completeness);
        Assert.NotEmpty(source.ReasonCodes);
        if (scenario == "freshAttemptStaleObservation")
        {
            Assert.Equal(now.AddHours(-1), source.ObservedAt);
            Assert.Equal(now.AddHours(-1), source.LastSuccessfulAt);
            Assert.Contains(EvidencePostureVocabulary.ReasonCodes.Stale, source.ReasonCodes);
        }

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.Blocked, result.Status);
        Assert.Equal("evidencePostureNotActionable", result.Message);
        await gateway.DidNotReceive().RouteAsync(Arg.Any<OperationGatewayRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_NotConfiguredRequiredSource_IsDistinctFromUnavailableAndBlocks()
    {
        // The serving-latency rollup store is not wired at all: the source must report
        // notConfigured (not unavailable, and never complete).
        var service = CreateService();

        var evaluation = await service.EvaluateWithEvidenceAsync();

        var rollup = evaluation.Posture.Sources.Single(
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsServingLatencyRollup);
        Assert.Equal(EvidencePostureVocabulary.Completeness.NotConfigured, rollup.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.NotConfigured, rollup.ReasonCodes);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, evaluation.Posture.Status);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_RollupStoreThrows_ReportsUnavailableRatherThanNotConfigured()
    {
        var rollupStore = Substitute.For<IOpsHealthRollupStore>();
        rollupStore.ReadLatencyAsync(
                Arg.Any<OpsHealthRollupTier>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<OpsHealthLatencyRow>>>(_ => throw new InvalidOperationException("rollup down"));
        var service = CreateService(rollupStore: rollupStore);

        var evaluation = await service.EvaluateWithEvidenceAsync();

        var rollup = evaluation.Posture.Sources.Single(
            item => item.SourceId == EvidencePostureVocabulary.SourceIds.FindingsServingLatencyRollup);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, rollup.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.SourceUnavailable, rollup.ReasonCodes);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_CompleteFreshEvidence_PreservesFlowAndPersistsBoundedSnapshotReference()
    {
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        StubStuckDeploys(workflowStore, BuildDeployOperation("op-complete", WorkflowOperationStatus.ManualInterventionRequired, "rev-1", "rev-2"));
        var gateway = CreateProposalGateway(OperationClass.Deploy, "proposal-complete");
        var service = CreateService(workflowStore: workflowStore, gateway: gateway);
        var finding = (await service.EvaluateAsync()).Single(item => item.Rule == OpsFindingsService.RuleDeployManualIntervention);

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.ProposalCreated, result.Status);
        await gateway.Received(1).RouteAsync(
            Arg.Is<OperationGatewayRequest>(request => request.AutonomyContext != null &&
                request.AutonomyContext.EvidenceRefs.Any(reference =>
                    reference.StartsWith("evidence:honua_ops_findings.workflow_operations:", StringComparison.Ordinal) &&
                    reference.EndsWith(":complete", StringComparison.Ordinal))),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PublishesRequiredSourceIdsAndObservationWindowPerFinding()
    {
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            IsDispatcherRunning = true,
            LastPollAt = DateTimeOffset.UtcNow,
            LastBacklog = new AlertDispatchBacklog { PendingCount = 3, DeadLetteredCount = 2 },
        };
        var service = CreateService(alertHealth: alertHealth);

        var evaluation = await service.EvaluateWithEvidenceAsync();
        var finding = evaluation.Findings.Single(f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog);
        var view = OpsFindingResponseMapper.Map(finding, evaluation.Posture);

        Assert.Equal(
            [EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch],
            view.RequiredSourceIds);
        Assert.NotNull(view.ObservationWindow);
        Assert.Equal(alertHealth.LastPollAt!.Value.ToUniversalTime(), view.ObservationWindow!.ReturnedFrom);
        Assert.Equal(alertHealth.LastPollAt!.Value.ToUniversalTime(), view.ObservationWindow.ReturnedTo);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_AlertDeadLetterFinding_RoutesRedriveActionThroughGateway()
    {
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            IsDispatcherRunning = true,
            LastPollAt = DateTimeOffset.UtcNow,
            LastBacklog = new AlertDispatchBacklog { PendingCount = 3, DeadLetteredCount = 2 },
        };
        var gateway = CreateProposalGateway(OperationClass.AdminConfigChange, "proposal-alert-redrive");
        var service = CreateService(alertHealth: alertHealth, gateway: gateway);
        var finding = (await service.EvaluateAsync()).Single(f => f.Rule == OpsFindingsService.RuleAlertDispatchBacklog);

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.ProposalCreated, result.Status);
        Assert.Equal("proposal-alert-redrive", result.ProposalId);
        await gateway.Received(1).RouteAsync(
            Arg.Is<OperationGatewayRequest>(r =>
                r.Kind == OperationClass.AdminConfigChange &&
                r.RequestedByAgent == OpsFindingsService.RequestedByAgent &&
                r.IdempotencyKey == finding.Id &&
                r.ExecutionPayload != null &&
                r.ExecutionPayload.Contains("\"action\":\"alerts.redrive_dead_letters\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_ChannelFailureFinding_RoutesApprovalOnlyScopedPauseThroughGateway()
    {
        var alertHealth = new FakeAlertDispatchHealth
        {
            IsDispatcherEnabled = true,
            LastPollAt = DateTimeOffset.UtcNow,
            LastBacklog = new AlertDispatchBacklog
            {
                PendingCount = 1,
                DeadLetteredCount = 1,
                Channels =
                [
                    new AlertDispatchChannelBacklog
                    {
                        ChannelType = AlertChannelType.MicrosoftTeams,
                        IsPaused = false,
                        PendingCount = 1,
                        RetryingCount = 0,
                        DeadLetteredCount = 1,
                        OldestItemAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    },
                ],
            },
        };
        var gateway = CreateProposalGateway(OperationClass.AdminConfigChange, "proposal-channel-pause");
        var service = CreateService(alertHealth: alertHealth, gateway: gateway);
        var finding = (await service.EvaluateAsync())
            .Single(f => f.Rule == OpsFindingsService.RuleAlertDispatchChannelFailure);

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.ProposalCreated, result.Status);
        await gateway.Received(1).RouteAsync(
            Arg.Is<OperationGatewayRequest>(request =>
                request.ActionDiscriminator == OpsActionNames.PauseChannel &&
                request.AutonomyContext != null &&
                !request.AutonomyContext.ActionMarkedAutoSafe &&
                request.ExecutionPayload != null &&
                request.ExecutionPayload.Contains("\"channel\":\"microsoft_teams\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_DbPoolPressureFinding_RoutesTuneBoundedAdmissionActionThroughGateway()
    {
        var pressureSignal = new FakeDatabasePressureSignal
        {
            Snapshot = new DatabasePressureSnapshot(
                HasConnectionPoolUtilization: true,
                ConnectionPoolUtilization: 0.95,
                ConnectionAcquisitionTimeouts: 10,
                ConnectionAcquisitionFailures: 1),
        };
        var admissionGate = new FakeAdmissionGate { CurrentLimit = 40, MinLimit = 5, MaxLimit = 100 };
        var gateway = CreateProposalGateway(OperationClass.AdminConfigChange, "proposal-db-tune");
        var service = CreateService(
            gateway: gateway,
            databasePressureSignal: pressureSignal,
            admissionGate: admissionGate);
        var finding = (await service.EvaluateAsync()).Single(f => f.Rule == OpsFindingsService.RuleDbBoundedAdmissionPressure);

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.ProposalCreated, result.Status);
        Assert.Equal("proposal-db-tune", result.ProposalId);
        await gateway.Received(1).RouteAsync(
            Arg.Is<OperationGatewayRequest>(r =>
                r.Kind == OperationClass.AdminConfigChange &&
                r.RequestedByAgent == OpsFindingsService.RequestedByAgent &&
                r.IdempotencyKey == finding.Id &&
                r.ExecutionPayload != null &&
                r.ExecutionPayload.Contains("\"action\":\"db.tune_bounded_admission\"", StringComparison.Ordinal) &&
                r.ExecutionPayload.Contains("\"limit\":30", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_PlatformReleaseRuntimeDivergenceFinding_RoutesDeployConvergeActionThroughGateway()
    {
        var controlPlane = new ControlPlaneOptions
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.0",
                ServingArtifactReference = "registry/honua-serving:2026.07.0",
                Workers = [new PlatformReleaseWorkerImageOptions { ArtifactReference = "registry/honua-worker:2026.07.0" }],
            },
            DeployTargets = [new DeployTargetOptions { TargetId = "serving-a" }],
        };
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        workflowStore.GetMostRecentSucceededDeployByTargetAsync("serving-a", Arg.Any<CancellationToken>())
            .Returns(BuildSucceededDeployOperation("op-old", "serving-a", "registry/honua-serving:OLD"));
        var gateway = CreateProposalGateway(OperationClass.Deploy, "proposal-release-converge");
        var service = CreateService(controlPlaneOptions: controlPlane, gateway: gateway, workflowStore: workflowStore);
        var finding = (await service.EvaluateAsync()).Single(f => f.Rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence);

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.ProposalCreated, result.Status);
        Assert.Equal("proposal-release-converge", result.ProposalId);
        await gateway.Received(1).RouteAsync(
            Arg.Is<OperationGatewayRequest>(r =>
                r.Kind == OperationClass.Deploy &&
                r.RequestedByAgent == OpsFindingsService.RequestedByAgent &&
                r.IdempotencyKey == finding.Id &&
                r.ExecutionPayload != null &&
                r.ExecutionPayload.Contains("\"targetId\":\"serving-a\"", StringComparison.Ordinal) &&
                r.ExecutionPayload.Contains("\"desiredRevision\":\"registry/honua-serving:2026.07.0\"", StringComparison.Ordinal) &&
                r.ExecutionPayload.Contains("\"currentRevision\":\"registry/honua-serving:OLD\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Propose_ActionableFinding_WithoutOperationGateway_ReturnsGatewayUnavailable()
    {
        // OpsFindingsService is constructed without an IOperationGateway. Findings still
        // evaluate; proposing an otherwise-actionable fix degrades cleanly instead of throwing.
        var workflowStore = Substitute.For<IWorkflowOperationStore>();
        StubStuckDeploys(workflowStore, BuildDeployOperation("op-9", WorkflowOperationStatus.ManualInterventionRequired, currentRevision: "rev-1", desiredRevision: "rev-2"));

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            gateway: null,
            workflowStore: workflowStore);

        var finding = (await service.EvaluateAsync()).Single(f => f.Rule == OpsFindingsService.RuleDeployManualIntervention);
        Assert.NotNull(finding.RecommendedAction);

        var result = await service.ProposeAsync(finding.Id);

        Assert.Equal(OpsFindingProposalStatus.GatewayUnavailable, result.Status);
        Assert.Equal(finding.Id, result.FindingId);
        Assert.Equal(
            "The durable control-plane operation gateway is unavailable "
                + "(it requires a configured system database); the recommended action cannot be proposed.",
            result.Message);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ServiceComposition_WithoutRedisOperationGateway_ResolvesOpsFindingsService()
    {
        // Guards against startup failure at the composition level: the server registers
        // IOpsFindingsService unconditionally, but IOperationGateway is only registered when the
        // durable backend (Redis) is present. With ValidateOnBuild — exactly as Program.cs builds
        // the host — resolving the service must NOT throw when the gateway is absent.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<OpsFindingsOptions>(_ => { });
        services.Configure<ControlPlaneOptions>(_ => { });
        services.AddSingleton<IAlertDispatchHealth>(new FakeAlertDispatchHealth());
        services.AddSingleton<IDeployPreflightProbe>(new FakeDeployPreflightProbe(BuildDeploySnapshot()));

        // Deliberately no IOperationGateway / IWorkflowOperationStore / IExecutionJobStore —
        // these are the Redis-gated control-plane registrations.
        services.AddScoped<IOpsFindingsService, OpsFindingsService>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });

        using var scope = provider.CreateScope();
        var resolved = scope.ServiceProvider.GetRequiredService<IOpsFindingsService>();

        Assert.NotNull(resolved);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task EvaluateAsync_LocalBackendOnServerlessSubstrate_ProducesCriticalFinding()
    {
        var controlPlane = new ControlPlaneOptions
        {
            Substrate = new SubstrateOptions { Profile = BatchComputeSubstrateProfile.Serverless },
        };

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(controlPlane),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            batchBackends: [FakeLocalBackend("honua-local-process", BatchComputeTargetKind.LocalProcess)],
            environmentAccessor: _ => null);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleLocalBackendSubstrate);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Contains("honua-local-process", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task EvaluateAsync_LocalBackendOnSingleHostSubstrate_ProducesNoFinding()
    {
        var controlPlane = new ControlPlaneOptions
        {
            Substrate = new SubstrateOptions { Profile = BatchComputeSubstrateProfile.SingleHost },
        };

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(controlPlane),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            batchBackends: [FakeLocalBackend("honua-local-process", BatchComputeTargetKind.LocalProcess)],
            environmentAccessor: _ => null);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleLocalBackendSubstrate);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task EvaluateAsync_MultiNodeWithSharedWorkDir_ProducesNoFinding()
    {
        var controlPlane = new ControlPlaneOptions
        {
            Substrate = new SubstrateOptions { Profile = BatchComputeSubstrateProfile.MultiNode, SharedWorkDir = true },
        };

        var service = new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(controlPlane),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            batchBackends: [FakeLocalBackend("honua-local-process", BatchComputeTargetKind.LocalProcess)],
            environmentAccessor: _ => null);

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleLocalBackendSubstrate);
    }

    private static IBatchComputeBackend FakeLocalBackend(string backendName, BatchComputeTargetKind targetKind)
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(backendName);
        backend.TargetKind.Returns(targetKind);
        return backend;
    }

    private static IOperationGateway CreateProposalGateway(OperationClass operationClass, string proposalId)
    {
        var gateway = Substitute.For<IOperationGateway>();
        gateway.RouteAsync(Arg.Any<OperationGatewayRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.ProposalCreated,
                Decision = new GuardrailDecision(GuardrailTier.RequiresApproval, operationClass, HonuaEdition.Pro, "test"),
                ProposalId = proposalId,
            });
        return gateway;
    }

    private static void ReturnsSustainedLatency(IOpsHealthRollupStore rollupStore, DateTimeOffset now, OpsHealthLatencyPoint point)
        => rollupStore.ReadLatencyAsync(OpsHealthRollupTier.OneMinute, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Enumerable.Range(1, (int)(new OpsFindingsOptions().ServingLatencyBreachWindowCount * new OpsFindingsOptions().ServingLatencyLookbackMinutes))
                .Select(minutesAgo => new OpsHealthLatencyRow { ReplicaId = "replica-1", BucketStart = now.AddMinutes(-minutesAgo), Point = point })
                .ToList());

    private static OpsFindingsService CreateService(
        OpsFindingsOptions? options = null,
        ControlPlaneOptions? controlPlaneOptions = null,
        FakeAlertDispatchHealth? alertHealth = null,
        FakeDeployPreflightProbe? deployProbe = null,
        IOperationGateway? gateway = null,
        IWorkflowOperationStore? workflowStore = null,
        IExecutionJobStore? jobStore = null,
        IOpsDatabasePressureSignal? databasePressureSignal = null,
        IRuntimeTunableAdmissionGate? admissionGate = null,
        IOpsHealthRollupStore? rollupStore = null,
        IManagedComposeObserver? managedComposeObserver = null)
        => new(
            new StaticOptionsMonitor<OpsFindingsOptions>(options ?? new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(controlPlaneOptions ?? new ControlPlaneOptions()),
            alertHealth ?? new FakeAlertDispatchHealth(),
            deployProbe ?? new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            gateway: gateway ?? Substitute.For<IOperationGateway>(),
            workflowStore: workflowStore,
            jobStore: jobStore,
            extendedSignals: new OpsFindingsExtendedSignals
            {
                ManagedComposeObserver = managedComposeObserver,
                DatabasePressureSignal = databasePressureSignal,
                AdmissionGate = admissionGate,
                RollupStore = rollupStore,
            });

    private static DeployPreflightSnapshot BuildDeploySnapshot(
        bool hasPendingContractScripts = false,
        IReadOnlyList<string>? pendingContractScripts = null)
        => new()
        {
            Status = "ready",
            ReadyForCoordinatedDeploy = true,
            Message = "ready",
            Readiness = new DeployPreflightReadinessSnapshot { IsReady = true, StatusCode = 200, Message = "ok" },
            Migration = new DeployPreflightMigrationSnapshot
            {
                LifecycleStatus = "succeeded",
                PlanAvailable = true,
                HasPendingContractScripts = hasPendingContractScripts,
                PendingContractScripts = pendingContractScripts ?? Array.Empty<string>(),
            },
        };

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedSystemJobs_BecomeOneFindingPerWorkloadAndSkipUserImports()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        var import = BuildJob("import", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport, WorkloadName = "file-import:parcels" },
        };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Statuses.SequenceEqual(new[] { ExecutionJobStatus.Failed })),
                Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items =
                [
                    BuildJob("first", ExecutionJobStatus.Failed, "aws-batch") with { ErrorMessage = "Out of disk" },
                    BuildJob("second", ExecutionJobStatus.Failed, "aws-batch"),
                    BuildJob("stale", ExecutionJobStatus.Failed, "aws-batch") with { UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2) },
                    import,
                ],
            });
        var service = CreateService(jobStore: jobStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Equal("test-workload", finding.Subject.WorkloadId);
        Assert.Contains("2 runs", finding.Explanation, StringComparison.Ordinal);
        Assert.Equal(2, finding.EvidenceRefs.Count);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedSystemJobBehindAPageOfImports_IsStillReported()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        var import = BuildJob("import", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport },
        };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Cursor == null), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [import], NextCursor = "next" });
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Cursor == "next"), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [BuildJob("system", ExecutionJobStatus.Failed, "aws-batch")] });

        var findings = await CreateService(jobStore: jobStore).EvaluateAsync();

        Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed);
    }

    private static ExecutionJobRecord BuildJob(string id, ExecutionJobStatus status, string backend)
        => new()
        {
            OperationId = id,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = backend,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test-workload",
            },
        };

    private static WorkflowOperationRecord BuildSucceededDeployOperation(string operationId, string targetId, string desiredRevision)
        => new()
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.Deploy,
            Status = WorkflowOperationStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Deploy = new DeployOperationSpec
            {
                TargetId = targetId,
                TargetKind = DeployTargetKind.Kubernetes,
                Backend = "k8s",
                Environment = "prod",
                TargetName = "serving",
                CurrentRevision = null,
                DesiredRevision = desiredRevision,
            },
        };

    private static WorkflowOperationRecord BuildDeployOperation(
        string operationId,
        WorkflowOperationStatus status,
        string? currentRevision,
        string desiredRevision)
        => new()
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.Deploy,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Deploy = new DeployOperationSpec
            {
                TargetId = $"target-{operationId}",
                TargetKind = DeployTargetKind.Kubernetes,
                Backend = "k8s",
                Environment = "prod",
                TargetName = "serving",
                CurrentRevision = currentRevision,
                DesiredRevision = desiredRevision,
            },
        };

    private sealed class FakeAlertDispatchHealth : IAlertDispatchHealth
    {
        public bool IsDispatcherRunning { get; set; }

        public bool IsDispatcherEnabled { get; set; }

        public DateTimeOffset? LastPollAt { get; set; }

        public DateTimeOffset? SuccessfulBacklogAt { get; set; }

        public DateTimeOffset? BacklogObservedAt => SuccessfulBacklogAt ?? LastPollAt;

        public Func<AlertDispatchObservation?>? ObservationReader { get; set; }

        public AlertDispatchObservation? LastObservation => ObservationReader is { } read
            ? read()
            : LastBacklog is { } backlog ? new(backlog, BacklogObservedAt) : null;

        public AlertDispatchBacklog? LastBacklog { get; set; }

        public bool IsStoragePollFailing { get; set; }

        public Task<AlertDispatchBacklog> RefreshBacklogAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(LastBacklog ?? new AlertDispatchBacklog { PendingCount = 0, DeadLetteredCount = 0 });
    }

    private sealed class FakeDeployPreflightProbe : IDeployPreflightProbe
    {
        private readonly DeployPreflightSnapshot _snapshot;

        public FakeDeployPreflightProbe(DeployPreflightSnapshot snapshot) => _snapshot = snapshot;

        public Task<DeployPreflightSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_snapshot);

        public Task<DeployPreflightSnapshot> ProbeAsync(TimeSpan maxMigrationPlanAge, CancellationToken cancellationToken = default)
            => Task.FromResult(_snapshot);
    }

    private sealed class FakeDatabasePressureSignal : IOpsDatabasePressureSignal
    {
        public DatabasePressureSnapshot Snapshot { get; set; }

        public DatabasePressureSnapshot GetSnapshot() => Snapshot;
    }

    private sealed class FakeAdmissionGate : IRuntimeTunableAdmissionGate
    {
        public int CurrentLimit { get; set; }

        public int MaxLimit { get; set; } = 100;

        public int MinLimit { get; set; } = 5;

        public DatabaseAdmissionPressure Pressure { get; set; }

        public bool TrySetLimit(int limit, out string? error)
        {
            error = null;
            CurrentLimit = limit;
            return true;
        }

        public DatabaseAdmissionPressure GetPressure() => Pressure;
    }

    private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
        where T : class
    {
        public StaticOptionsMonitor(T value) => CurrentValue = value;

        public T CurrentValue { get; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
