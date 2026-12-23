// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.ControlPlane.Remediation;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
public sealed class AutoRemediationCandidatesTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);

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

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_WhenEligibleAndEnabled_RedrivesBoundedBatchAndAudits()
    {
        var health = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddSeconds(-30), Pending = 5, DeadLettered = 120 });
        var store = Substitute.For<IAlertDispatchStore>();
        store.RedriveDeadLettersAsync(BaseTime, 50, Arg.Any<CancellationToken>()).Returns(42);
        var auditLog = Substitute.For<IAuditLog>();
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(health, store, CreateGuard(EnabledAlertOptions(), auditLog));

        var first = await candidate.TryRemediateAsync();
        var duplicate = await candidate.TryRemediateAsync();

        first.Acted.Should().BeTrue();
        first.AffectedCount.Should().Be(42);
        duplicate.Acted.Should().BeFalse();
        duplicate.Reason.Should().Be("already-acted-for-snapshot");
        await store.Received(1).RedriveDeadLettersAsync(BaseTime, 50, Arg.Any<CancellationToken>());
        await auditLog.Received(1).RecordAsync(
            Arg.Is<AuditEvent>(e => e.Action == AlertDispatchBacklogDrainRemediationCandidate.ActionName
                && e.Outcome == AuditOutcome.Success),
            Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("global-off", "candidate-disabled")]
    [InlineData("candidate-off", "candidate-disabled")]
    [InlineData("kill-switch", "autonomy-kill-switch")]
    [InlineData("audit-missing", "audit-log-unavailable")]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_OffSwitchOrKillSwitch_DoesNotAct(string mode, string expectedReason)
    {
        var health = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddSeconds(-10), Pending = 5, DeadLettered = 3 });
        var store = Substitute.For<IAlertDispatchStore>();
        var (options, autonomy) = BuildSwitchConfig(EnabledAlertOptions(), mode, static o => o.AlertDispatchBacklogDrainEnabled = false);
        var auditLog = mode == "audit-missing" ? null : Substitute.For<IAuditLog>();
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(health, store, CreateGuard(options, auditLog, autonomy));

        var outcome = await candidate.TryRemediateAsync();

        outcome.Acted.Should().BeFalse();
        outcome.Reason.Should().Be(expectedReason);
        await store.DidNotReceiveWithAnyArgs().RedriveDeadLettersAsync(default, default, default);
    }

    [UnitTheory]
    [InlineData("dispatcher-disabled", "dispatcher-disabled")]
    [InlineData("dispatcher-stopped", "dispatcher-not-running")]
    [InlineData("poll-failing", "storage-poll-failing")]
    [InlineData("stale", "observation-stale")]
    [InlineData("pending-only", "below-dead-letter-threshold")]
    [InlineData("channel-unknown", "channel-state-unknown")]
    [InlineData("all-paused", "affected-channel-paused")]
    [InlineData("partial-paused", "affected-channel-paused")]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_UnsafeOrAmbiguousState_Refuses(string scenario, string expectedReason)
    {
        var store = Substitute.For<IAlertDispatchStore>();
        var health = CreateUnsafeAlertHealth(scenario);
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(health, store, CreateGuard(EnabledAlertOptions(), Substitute.For<IAuditLog>()));

        var outcome = await candidate.TryRemediateAsync();

        outcome.Acted.Should().BeFalse();
        outcome.Reason.Should().Be(expectedReason);
        await store.DidNotReceiveWithAnyArgs().RedriveDeadLettersAsync(default, default, default);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_WindowRateCap_RefusesWithinWindowAndResetsAfterExpiry()
    {
        var clock = new MutableTimeProvider(BaseTime);
        var health = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddSeconds(-10), Pending = 0, DeadLettered = 2 });
        var store = Substitute.For<IAlertDispatchStore>();
        store.RedriveDeadLettersAsync(Arg.Any<DateTimeOffset>(), 2, Arg.Any<CancellationToken>()).Returns(2);
        var options = EnabledAlertOptions();
        options.AlertDrainMaxDrainsPerWindow = 1;
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(
            health, store, CreateGuard(options, Substitute.For<IAuditLog>(), clock: clock));

        (await candidate.TryRemediateAsync()).Acted.Should().BeTrue();
        health.LastObservation.Returns(new AlertDispatchObservation(
            new AlertDispatchBacklog
            {
                PendingCount = 0,
                DeadLetteredCount = 4,
                Channels = [CreateChannel(AlertChannelType.Webhook, isPaused: false, deadLettered: 4)],
            },
            BaseTime.AddSeconds(-5)));

        var capped = await candidate.TryRemediateAsync();
        capped.Acted.Should().BeFalse();
        capped.Reason.Should().Be("target-retry-limit-reached");

        clock.Advance(TimeSpan.FromSeconds(options.AlertDrainWindowSeconds + 1));
        var recoveredTime = clock.GetUtcNow();
        health.LastObservation.Returns(new AlertDispatchObservation(
            new AlertDispatchBacklog
            {
                PendingCount = 0,
                DeadLetteredCount = 2,
                Channels = [CreateChannel(AlertChannelType.Webhook, isPaused: false, deadLettered: 2)],
            },
            recoveredTime.AddSeconds(-5)));
        (await candidate.TryRemediateAsync()).Acted.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_RepeatedFailures_AreBoundedByWindowCap()
    {
        var health = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddSeconds(-10), Pending = 0, DeadLettered = 2 });
        var store = Substitute.For<IAlertDispatchStore>();
        store.RedriveDeadLettersAsync(BaseTime, 2, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("dispatch store unavailable"));
        var options = EnabledAlertOptions();
        options.AlertDrainMaxDrainsPerWindow = 1;
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(
            health, store, CreateGuard(options, Substitute.For<IAuditLog>()));

        var failed = () => candidate.TryRemediateAsync();
        await failed.Should().ThrowAsync<InvalidOperationException>();

        var capped = await candidate.TryRemediateAsync();
        capped.Acted.Should().BeFalse();
        capped.Reason.Should().Be("target-retry-limit-reached");
        await store.Received(1).RedriveDeadLettersAsync(BaseTime, 2, Arg.Any<CancellationToken>());
    }

    private static (AutoRemediationCandidateOptions Options, OpsAutonomyOptions Autonomy) BuildSwitchConfig(
        AutoRemediationCandidateOptions options,
        string mode,
        Action<AutoRemediationCandidateOptions> disableCandidate)
    {
        var autonomy = new OpsAutonomyOptions();
        if (mode == "global-off")
        {
            options.Enabled = false;
        }
        else if (mode == "candidate-off")
        {
            disableCandidate(options);
        }
        else if (mode == "kill-switch")
        {
            autonomy.KillSwitchEnabled = true;
        }

        return (options, autonomy);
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

    private static IAlertDispatchHealth CreateUnsafeAlertHealth(string scenario) => scenario switch
    {
        "dispatcher-disabled" => CreateDisabledAlertHealth(),
        "dispatcher-stopped" => CreateStoppedAlertHealth(),
        "poll-failing" => CreatePollFailingAlertHealth(),
        "stale" => CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddMinutes(-20), DeadLettered = 3 }),
        "pending-only" => CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime, Pending = 50, DeadLettered = 0 }),
        "channel-unknown" => CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime, DeadLettered = 3, IncludeDefaultChannel = false }),
        "partial-paused" => CreatePartialPausedAlertHealth(),
        _ => CreatePausedAlertHealth(),
    };

    private static IAlertDispatchHealth CreateDisabledAlertHealth()
    {
        var disabled = Substitute.For<IAlertDispatchHealth>();
        disabled.IsDispatcherEnabled.Returns(false);
        return disabled;
    }

    private static IAlertDispatchHealth CreateStoppedAlertHealth()
    {
        var stopped = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime, DeadLettered = 3 });
        stopped.IsDispatcherRunning.Returns(false);
        return stopped;
    }

    private static IAlertDispatchHealth CreatePollFailingAlertHealth()
    {
        var failing = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime, DeadLettered = 3 });
        failing.IsStoragePollFailing.Returns(true);
        return failing;
    }

    private static IAlertDispatchHealth CreatePausedAlertHealth() => CreateAlertHealth(new AlertFixture
    {
        ObservedAt = BaseTime,
        DeadLettered = 3,
        Channels = [CreateChannel(AlertChannelType.Webhook, isPaused: true, deadLettered: 3)],
    });

    private static IAlertDispatchHealth CreatePartialPausedAlertHealth() => CreateAlertHealth(new AlertFixture
    {
        ObservedAt = BaseTime,
        DeadLettered = 5,
        Channels =
        [
            CreateChannel(AlertChannelType.Webhook, isPaused: true, deadLettered: 3),
            CreateChannel(AlertChannelType.Slack, isPaused: false, deadLettered: 2),
        ],
    });

    private static AlertDispatchChannelBacklog CreateChannel(AlertChannelType channel, bool isPaused, long deadLettered) => new()
    {
        ChannelType = channel,
        IsPaused = isPaused,
        PendingCount = 0,
        RetryingCount = 0,
        DeadLetteredCount = deadLettered,
        OldestItemAt = BaseTime.AddMinutes(-5),
    };

    private static AutoRemediationCandidateOptions EnabledJobOptions() => new()
    {
        Enabled = true,
        StuckJobRequeueEnabled = true,
    };

    private static AutoRemediationCandidateOptions EnabledAlertOptions() => new()
    {
        Enabled = true,
        AlertDispatchBacklogDrainEnabled = true,
    };

    private static AutoRemediationGuard CreateGuard(
        AutoRemediationCandidateOptions options,
        IAuditLog? auditLog = null,
        OpsAutonomyOptions? autonomyOptions = null,
        TimeProvider? clock = null)
        => new(
            new StaticOptionsMonitor<AutoRemediationCandidateOptions>(options),
            new StaticOptionsMonitor<OpsAutonomyOptions>(autonomyOptions ?? new OpsAutonomyOptions()),
            clock ?? new MutableTimeProvider(BaseTime))
        {
            AuditLog = auditLog,
        };

    private static IAlertDispatchHealth CreateAlertHealth(AlertFixture fixture)
    {
        var channels = fixture.Channels.Count == 0 && fixture.IncludeDefaultChannel && fixture.DeadLettered > 0
            ? [CreateChannel(AlertChannelType.Webhook, isPaused: false, deadLettered: fixture.DeadLettered)]
            : fixture.Channels;
        var health = Substitute.For<IAlertDispatchHealth>();
        health.IsDispatcherEnabled.Returns(true);
        health.IsDispatcherRunning.Returns(true);
        health.IsStoragePollFailing.Returns(false);
        health.LastObservation.Returns(new AlertDispatchObservation(
            new AlertDispatchBacklog
            {
                PendingCount = fixture.Pending,
                DeadLetteredCount = fixture.DeadLettered,
                Channels = channels,
            },
            fixture.ObservedAt));
        return health;
    }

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

    private sealed record AlertFixture
    {
        public required DateTimeOffset ObservedAt { get; init; }
        public long Pending { get; init; }
        public long DeadLettered { get; init; }
        public bool IncludeDefaultChannel { get; init; } = true;
        public IReadOnlyList<AlertDispatchChannelBacklog> Channels { get; init; } = [];
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
