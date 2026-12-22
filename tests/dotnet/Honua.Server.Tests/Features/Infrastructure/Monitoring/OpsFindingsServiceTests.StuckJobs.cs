// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    public async Task Evaluate_StuckExecutionJob_EmitsNonAutoSafeRequeueAction()
    {
        var now = DateTimeOffset.UtcNow;
        var job = StuckJobRequeueCandidateTests.StuckJob("job-stuck-1", ExecutionJobStatus.Running, attemptCount: 1) with
        {
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-20),
            ClaimedAt = now.AddMinutes(-20),
            LastHeartbeatAt = now.AddMinutes(-20),
        };
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(kind: null, limit: null, cancellationToken: Arg.Any<CancellationToken>())
            .Returns([job]);

        var evaluation = await CreateService(jobStore: jobStore).EvaluateWithEvidenceAsync();

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleStuckExecutionJob);
        Assert.NotNull(finding.RecommendedAction);
        Assert.False(finding.RecommendedAction!.AutoSafe);
        Assert.Equal(OperationClass.AdminConfigChange, finding.RecommendedAction.Kind);
        Assert.Equal(OpsActionNames.RequeueStuckJob, finding.RecommendedAction.ActionDiscriminator);
        Assert.Equal(1, finding.RecommendedAction.BlastRadius);
        Assert.True(OpsFindingEvidenceMap.TryGetActionableRequiredSources(evaluation, finding, out _));
    }

    [UnitTest]
    public async Task Evaluate_StuckExecutionJobWithExhaustedRetries_EmitsInformationalFindingOnly()
    {
        var now = DateTimeOffset.UtcNow;
        var job = StuckJobRequeueCandidateTests.StuckJob("job-exhausted", ExecutionJobStatus.Running, attemptCount: 3) with
        {
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-20),
            ClaimedAt = now.AddMinutes(-20),
            LastHeartbeatAt = now.AddMinutes(-20),
        };
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(kind: null, limit: null, cancellationToken: Arg.Any<CancellationToken>())
            .Returns([job]);

        var findings = await CreateService(jobStore: jobStore).EvaluateAsync();

        var finding = Assert.Single(findings, item => item.Rule == OpsFindingsService.RuleStuckExecutionJob);
        Assert.Null(finding.RecommendedAction);
        Assert.Contains("retry-budget-exhausted", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task Evaluate_HealthyActiveExecutionJob_DoesNotEmitStuckFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var job = StuckJobRequeueCandidateTests.StuckJob("job-healthy", ExecutionJobStatus.Running, attemptCount: 1) with
        {
            CreatedAt = now.AddMinutes(-5),
            UpdatedAt = now.AddSeconds(-10),
            ClaimedAt = now.AddMinutes(-5),
            LastHeartbeatAt = now.AddSeconds(-10),
        };
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.ListActiveAsync(kind: null, limit: null, cancellationToken: Arg.Any<CancellationToken>())
            .Returns([job]);

        var findings = await CreateService(jobStore: jobStore).EvaluateAsync();

        Assert.DoesNotContain(findings, item => item.Rule == OpsFindingsService.RuleStuckExecutionJob);
    }

    [UnitTest]
    public void BuiltInAutoSafeRules_RemainsEmpty_AndDefaultsUnattendedCandidatesToProposeOnly()
    {
        OpsAutonomyPolicyDefaults.BuiltInAutoSafeRules.Should().BeEmpty();

        var unattended = new OpsAutonomyOptions { Profile = OpsAutonomyProfile.Unattended };
        OpsAutonomyPolicyDefaults.Resolve(OpsFindingsService.RuleAlertDispatchBacklog, unattended, persisted: null)
            .Mode.Should().Be(OpsAutonomyMode.ProposeOnly);
        OpsAutonomyPolicyDefaults.Resolve(OpsFindingsService.RuleStuckExecutionJob, unattended, persisted: null)
            .Mode.Should().Be(OpsAutonomyMode.ProposeOnly);
    }
}
