// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class StuckJobRequeueCandidateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly StuckJobRequeuePolicy Policy = new(TimeSpan.FromMinutes(5), MaxRequeueAttempts: 3);

    [UnitTest]
    public void Evaluate_StuckRunningJob_ReturnsEligibleAndPreservesCommittedEffects()
    {
        var job = StuckJob(status: ExecutionJobStatus.Running, attemptCount: 1) with
        {
            CommittedEffectReferences = ["layer:abc"],
            ProviderOperationId = "job-1",
            ErrorMessage = "transient stall",
        };

        var decision = StuckJobRequeueGuard.Evaluate(job, Now, Policy);

        decision.IsEligible.Should().BeTrue();
        decision.IsStuck.Should().BeTrue();
        decision.MaxAttempts.Should().Be(3);

        var requeued = StuckJobRequeueGuard.BuildRequeuedRecord(job, Now, decision);
        requeued.Status.Should().Be(ExecutionJobStatus.Queued);
        requeued.ClaimedBy.Should().BeNull();
        requeued.ClaimedAt.Should().BeNull();
        requeued.LastHeartbeatAt.Should().BeNull();
        requeued.ProviderOperationId.Should().BeNull();
        requeued.ErrorMessage.Should().BeNull();
        requeued.ArtifactReferences.Should().Equal("layer:abc");
    }

    [UnitTheory]
    [InlineData(ExecutionJobStatus.Queued, false, "job-not-active")]
    [InlineData(ExecutionJobStatus.Succeeded, false, "job-not-active")]
    [InlineData(ExecutionJobStatus.Failed, false, "job-not-active")]
    [InlineData(ExecutionJobStatus.Cancelled, false, "job-not-active")]
    public void Evaluate_InactiveOrAlreadyQueuedJob_Refuses(
        ExecutionJobStatus status,
        bool expectedStuck,
        string expectedReason)
    {
        var decision = StuckJobRequeueGuard.Evaluate(StuckJob(status: status), Now, Policy);

        decision.IsEligible.Should().BeFalse();
        decision.IsStuck.Should().Be(expectedStuck);
        decision.Reason.Should().Be(expectedReason);
    }

    [UnitTest]
    public void Evaluate_NullJob_ReturnsNotStuck()
    {
        var decision = StuckJobRequeueGuard.Evaluate(job: null, Now, Policy);

        decision.IsEligible.Should().BeFalse();
        decision.IsStuck.Should().BeFalse();
        decision.Reason.Should().Be("job-not-found");
    }

    [UnitTest]
    public void Evaluate_UnsafeOrAmbiguousStates_RefuseRequeue()
    {
        var cases = new (ExecutionJobRecord Job, string Reason, bool IsStuck)[]
        {
            (StuckJob() with { ClaimedBy = null }, "missing-claim-metadata", true),
            (StuckJob() with { ClaimedAt = null }, "missing-claim-metadata", true),
            (StuckJob() with { LastHeartbeatAt = Now.AddMinutes(-2) }, "heartbeat-not-stuck", false),
            (StuckJob() with { LastHeartbeatAt = Now.AddMinutes(-7) }, "heartbeat-not-stuck", false),
            (StuckJob() with { CancellationRequestedAt = Now.AddMinutes(-1) }, "cancellation-requested", true),
            (StuckJob(kind: ExecutionJobKind.GeoservicesImport, attemptCount: 1), "commit-recovery-required", true),
            (StuckJob(backend: "honua-aws-batch") with { ProviderOperationId = "batch-arn-123" }, "provider-owned", true),
            (StuckJob() with { TimeoutPolicy = new JobTimeoutPolicy { MaxDuration = TimeSpan.FromMinutes(10) } }, "timeout-expired", true),
            (StuckJob(attemptCount: 3), "retry-budget-exhausted", true),
            (StuckJob(attemptCount: 2) with { RetryPolicy = new JobRetryPolicy { MaxAttempts = 5 } }, "eligible", true),
            (StuckJob(attemptCount: 3) with { RetryPolicy = new JobRetryPolicy { MaxAttempts = 5 } }, "requeue-limit-reached", true),
        };

        foreach (var (job, reason, isStuck) in cases)
        {
            var decision = StuckJobRequeueGuard.Evaluate(job, Now, Policy);
            decision.Reason.Should().Be(reason);
            decision.IsStuck.Should().Be(isStuck);
            decision.IsEligible.Should().Be(reason == "eligible");
        }
    }

    [UnitTest]
    public async Task Convergence_CanHandleAndCompensate_FailClosed()
    {
        var sut = CreateConvergence(Substitute.For<IExecutionJobStore>());
        var other = new OperationGatewayRequest
        {
            Kind = OperationClass.AdminConfigChange,
            ActionDiscriminator = OpsActionNames.RedriveDeadLetters,
            ExecutionPayload = OpsActionExecutionPayloads.RedriveDeadLetters(1),
        };

        sut.CanHandle(Request("job-1")).Should().BeTrue();
        sut.CanHandle(other).Should().BeFalse();
        sut.SupportsCompensation(Request("job-1")).Should().BeFalse();

        var verifyOther = await sut.VerifyAsync(other, "op-1");
        verifyOther.State.Should().Be(AutonomousVerificationState.Indeterminate);

        var compensate = await sut.CompensateAsync(Request("job-1"), "op-1");
        compensate.State.Should().Be(AutonomousCompensationState.NotSupported);
    }

    [UnitTest]
    public async Task Convergence_VerifyAsync_MapsLiveJobStates()
    {
        var store = Substitute.For<IExecutionJobStore>();
        var sut = CreateConvergence(store);

        store.GetAsync("job-queued", Arg.Any<CancellationToken>())
            .Returns(StuckJob("job-queued", ExecutionJobStatus.Queued) with { ClaimedBy = null, ClaimedAt = null, LastHeartbeatAt = null });
        (await sut.VerifyAsync(Request("job-queued"), "op")).State.Should().Be(AutonomousVerificationState.Converged);

        store.GetAsync("job-succeeded", Arg.Any<CancellationToken>())
            .Returns(StuckJob("job-succeeded", ExecutionJobStatus.Succeeded));
        (await sut.VerifyAsync(Request("job-succeeded"), "op")).State.Should().Be(AutonomousVerificationState.Converged);

        store.GetAsync("job-healthy", Arg.Any<CancellationToken>())
            .Returns(StuckJob("job-healthy", ExecutionJobStatus.Running) with { LastHeartbeatAt = Now.AddSeconds(-30) });
        (await sut.VerifyAsync(Request("job-healthy"), "op")).State.Should().Be(AutonomousVerificationState.Converged);

        store.GetAsync("job-still-stuck", Arg.Any<CancellationToken>())
            .Returns(StuckJob("job-still-stuck", ExecutionJobStatus.Running));
        (await sut.VerifyAsync(Request("job-still-stuck"), "op")).State.Should().Be(AutonomousVerificationState.Failed);

        store.GetAsync("job-failed", Arg.Any<CancellationToken>())
            .Returns(StuckJob("job-failed", ExecutionJobStatus.Failed));
        (await sut.VerifyAsync(Request("job-failed"), "op")).State.Should().Be(AutonomousVerificationState.Failed);

        store.GetAsync("job-ambiguous", Arg.Any<CancellationToken>())
            .Returns(StuckJob("job-ambiguous", ExecutionJobStatus.Queued) with { ClaimedBy = "worker-a" });
        (await sut.VerifyAsync(Request("job-ambiguous"), "op")).State.Should().Be(AutonomousVerificationState.Indeterminate);

        store.GetAsync("job-missing", Arg.Any<CancellationToken>()).Returns((ExecutionJobRecord?)null);
        (await sut.VerifyAsync(Request("job-missing"), "op")).State.Should().Be(AutonomousVerificationState.Indeterminate);
    }

    [UnitTest]
    public async Task Convergence_VerifyAsync_StoreFailureOrMismatch_ReturnsIndeterminateWithoutLeak()
    {
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync("job-boom", Arg.Any<CancellationToken>())
            .Returns<ExecutionJobRecord?>(_ => throw new InvalidOperationException("connection string secret"));
        var sut = CreateConvergence(store);

        var failedRead = await sut.VerifyAsync(Request("job-boom"), "op");
        failedRead.State.Should().Be(AutonomousVerificationState.Indeterminate);
        failedRead.Message.Should().NotContain("connection string secret");

        var mismatch = await sut.VerifyAsync(new OperationGatewayRequest
        {
            Kind = OperationClass.AdminConfigChange,
            ActionDiscriminator = OpsActionNames.RequeueStuckJob,
            ExecutionPayload = """{"action":"jobs.requeue_stuck","target":"job-a","params":{"operationId":"job-b"}}""",
        }, "op");
        mismatch.State.Should().Be(AutonomousVerificationState.Indeterminate);
    }

    private static StuckJobAutonomousOperationConvergence CreateConvergence(IExecutionJobStore store)
    {
        var options = Substitute.For<IOptionsMonitor<OpsFindingsOptions>>();
        options.CurrentValue.Returns(new OpsFindingsOptions
        {
            StuckJobGraceMinutes = 5,
            StuckJobMaxRequeueAttempts = 3,
        });
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(Now);
        return new StuckJobAutonomousOperationConvergence(store, options, clock);
    }

    private static OperationGatewayRequest Request(string operationId)
        => new()
        {
            Kind = OperationClass.AdminConfigChange,
            ActionDiscriminator = OpsActionNames.RequeueStuckJob,
            ExecutionPayload = OpsActionExecutionPayloads.RequeueStuckJob(operationId),
        };

    internal static ExecutionJobRecord StuckJob(
        string operationId = "job-1",
        ExecutionJobStatus status = ExecutionJobStatus.Running,
        int attemptCount = 1,
        ExecutionJobKind kind = ExecutionJobKind.Geoprocessing,
        string backend = LocalBatchComputeBackend.BackendId)
        => new()
        {
            OperationId = operationId,
            Status = status,
            Version = 1,
            AttemptCount = attemptCount,
            CreatedAt = Now.AddMinutes(-30),
            UpdatedAt = Now.AddMinutes(-20),
            ClaimedBy = "worker-stale",
            ClaimedAt = Now.AddMinutes(-20),
            LastHeartbeatAt = Now.AddMinutes(-20),
            HeartbeatPolicy = new JobHeartbeatPolicy { Timeout = TimeSpan.FromMinutes(5) },
            TimeoutPolicy = new JobTimeoutPolicy { MaxDuration = TimeSpan.FromHours(2) },
            RetryPolicy = new JobRetryPolicy { MaxAttempts = 3, BaseDelay = TimeSpan.Zero },
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Kind = kind,
                Backend = backend,
                WorkloadName = "buffer",
            },
        };
}
