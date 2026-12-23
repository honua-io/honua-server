// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.ControlPlane.Remediation;
using Honua.TestKit.Attributes;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Honua.Server.Tests.Features.ControlPlane.AutoRemediationTestSupport;

namespace Honua.Server.Tests.Features.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
public sealed class StuckJobRequeueRemediationTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Defaults_KeepBuiltInAutoSafeRulesEmptyAndAllOffSwitchesDisabled()
    {
        OpsAutonomyPolicyDefaults.BuiltInAutoSafeRules.Should().BeEmpty();

        var options = new AutoRemediationCandidateOptions();
        options.Enabled.Should().BeFalse();
        options.StuckJobRequeueEnabled.Should().BeFalse();
        options.AlertDispatchBacklogDrainEnabled.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task StuckJobRequeue_WhenEligibleAndEnabled_RequeuesOnceAndAudits()
    {
        var jobQueue = Substitute.For<IJobQueue>();
        var auditLog = Substitute.For<IAuditLog>();
        var candidate = new StuckJobRequeueRemediationCandidate(jobQueue, CreateGuard(EnabledJobOptions(), auditLog));
        var job = CreateJob(new JobFixture { Id = "job-1", UpdatedAt = BaseTime.AddMinutes(-10) });

        var first = await candidate.TryRemediateAsync(job);
        var duplicate = await candidate.TryRemediateAsync(job);

        first.Acted.Should().BeTrue();
        first.AffectedCount.Should().Be(1);
        first.AttemptNumber.Should().Be(1);
        first.AuditCorrelationId.Should().NotBeNullOrWhiteSpace();
        duplicate.Acted.Should().BeFalse();
        duplicate.Reason.Should().Be("already-acted-for-snapshot");
        await jobQueue.Received(1).RequeueAsync("job-1", job.Priority, null, Arg.Any<CancellationToken>());
        await auditLog.Received(1).RecordAsync(
            Arg.Is<AuditEvent>(e => e.Action == StuckJobRequeueRemediationCandidate.ActionName
                && e.ResourceId == "job-1"
                && e.Outcome == AuditOutcome.Success),
            Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("global-off", "candidate-disabled")]
    [InlineData("candidate-off", "candidate-disabled")]
    [InlineData("kill-switch", "autonomy-kill-switch")]
    [InlineData("audit-missing", "audit-log-unavailable")]
    [Operation(Operations.TestInfrastructure)]
    public async Task StuckJobRequeue_OffSwitchOrKillSwitch_DoesNotAct(string mode, string expectedReason)
    {
        var jobQueue = Substitute.For<IJobQueue>();
        var (options, autonomy) = BuildSwitchConfig(EnabledJobOptions(), mode, static o => o.StuckJobRequeueEnabled = false);
        var auditLog = mode == "audit-missing" ? null : Substitute.For<IAuditLog>();
        var candidate = new StuckJobRequeueRemediationCandidate(jobQueue, CreateGuard(options, auditLog, autonomy));

        var outcome = await candidate.TryRemediateAsync(CreateJob(new JobFixture { Id = "job-1", UpdatedAt = BaseTime.AddMinutes(-10) }));

        outcome.Acted.Should().BeFalse();
        outcome.Reason.Should().Be(expectedReason);
        await jobQueue.DidNotReceiveWithAnyArgs().RequeueAsync(default!, default, default, default);
    }

    [UnitTheory]
    [InlineData("running", "status-not-queued")]
    [InlineData("failed", "status-not-queued")]
    [InlineData("succeeded", "status-not-queued")]
    [InlineData("claimed", "job-already-claimed")]
    [InlineData("cancelling", "cancellation-requested")]
    [InlineData("backoff", "retry-backoff-active")]
    [InlineData("non-local", "unsupported-backend")]
    [InlineData("fresh", "not-stale")]
    [Operation(Operations.TestInfrastructure)]
    public async Task StuckJobRequeue_UnsafeOrAmbiguousState_Refuses(string scenario, string expectedReason)
    {
        var jobQueue = Substitute.For<IJobQueue>();
        var candidate = new StuckJobRequeueRemediationCandidate(jobQueue, CreateGuard(EnabledJobOptions(), Substitute.For<IAuditLog>()));

        var outcome = await candidate.TryRemediateAsync(CreateUnsafeJob(scenario));

        outcome.Acted.Should().BeFalse();
        outcome.Reason.Should().Be(expectedReason);
        await jobQueue.DidNotReceiveWithAnyArgs().RequeueAsync(default!, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task StuckJobRequeue_BoundedRetriesAndFailureAudit_AreEnforced()
    {
        var jobQueue = Substitute.For<IJobQueue>();
        var auditLog = Substitute.For<IAuditLog>();
        var clock = new MutableTimeProvider(BaseTime);
        var options = EnabledJobOptions();
        options.StuckJobMaxRequeuesPerJob = 2;
        var candidate = new StuckJobRequeueRemediationCandidate(jobQueue, CreateGuard(options, auditLog, clock: clock));
        var jobV1 = CreateJob(new JobFixture { Id = "job-retry", UpdatedAt = BaseTime.AddMinutes(-10), Version = 1 });
        var jobV2 = jobV1 with { Version = 2 };

        jobQueue.RequeueAsync("job-retry", jobV1.Priority, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("queue down"));
        var failed = () => candidate.TryRemediateAsync(jobV1);
        await failed.Should().ThrowAsync<InvalidOperationException>();
        await auditLog.Received(1).RecordAsync(
            Arg.Is<AuditEvent>(e => e.Outcome == AuditOutcome.Failure), Arg.Any<CancellationToken>());

        jobQueue.RequeueAsync("job-retry", jobV1.Priority, null, Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        (await candidate.TryRemediateAsync(jobV1)).Acted.Should().BeTrue();
        var capped = await candidate.TryRemediateAsync(jobV2);
        capped.Acted.Should().BeFalse();
        capped.Reason.Should().Be("target-retry-limit-reached");

        clock.Advance(TimeSpan.FromSeconds(options.StuckJobWindowSeconds + 60));
        var stillCapped = await candidate.TryRemediateAsync(jobV2 with { UpdatedAt = clock.GetUtcNow().AddMinutes(-10) });
        stillCapped.Acted.Should().BeFalse();
        stillCapped.Reason.Should().Be("target-retry-limit-reached");
    }

    private static ExecutionJobRecord CreateUnsafeJob(string scenario) => scenario switch
    {
        "running" => CreateJob(new JobFixture { Id = "job-unsafe", UpdatedAt = BaseTime.AddMinutes(-10), Status = ExecutionJobStatus.Running }),
        "failed" => CreateJob(new JobFixture { Id = "job-unsafe", UpdatedAt = BaseTime.AddMinutes(-10), Status = ExecutionJobStatus.Failed }),
        "succeeded" => CreateJob(new JobFixture { Id = "job-unsafe", UpdatedAt = BaseTime.AddMinutes(-10), Status = ExecutionJobStatus.Succeeded }),
        "claimed" => CreateJob(new JobFixture { Id = "job-unsafe", UpdatedAt = BaseTime.AddMinutes(-10), ClaimedBy = "worker-1" }),
        "cancelling" => CreateJob(new JobFixture { Id = "job-unsafe", UpdatedAt = BaseTime.AddMinutes(-10), CancellationRequestedAt = BaseTime.AddMinutes(-1) }),
        "backoff" => CreateJob(new JobFixture { Id = "job-unsafe", UpdatedAt = BaseTime.AddMinutes(-10), NextRetryAt = BaseTime.AddMinutes(5) }),
        "non-local" => CreateJob(new JobFixture { Id = "job-unsafe", UpdatedAt = BaseTime.AddMinutes(-10), Backend = "aws-batch" }),
        _ => CreateJob(new JobFixture { Id = "job-unsafe", UpdatedAt = BaseTime.AddMinutes(-2) }),
    };

    private static AutoRemediationCandidateOptions EnabledJobOptions() => new()
    {
        Enabled = true,
        StuckJobRequeueEnabled = true,
    };

    private static ExecutionJobRecord CreateJob(JobFixture fixture) => new()
    {
        OperationId = fixture.Id,
        Status = fixture.Status,
        Version = fixture.Version,
        CreatedAt = fixture.UpdatedAt.AddMinutes(-1),
        UpdatedAt = fixture.UpdatedAt,
        ClaimedBy = fixture.ClaimedBy,
        CancellationRequestedAt = fixture.CancellationRequestedAt,
        NextRetryAt = fixture.NextRetryAt,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = fixture.Backend,
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = "test-workload",
        },
    };

    private sealed record JobFixture
    {
        public required string Id { get; init; }
        public required DateTimeOffset UpdatedAt { get; init; }
        public ExecutionJobStatus Status { get; init; } = ExecutionJobStatus.Queued;
        public string Backend { get; init; } = "local";
        public string? ClaimedBy { get; init; }
        public DateTimeOffset? CancellationRequestedAt { get; init; }
        public DateTimeOffset? NextRetryAt { get; init; }
        public long Version { get; init; } = 1;
    }
}
