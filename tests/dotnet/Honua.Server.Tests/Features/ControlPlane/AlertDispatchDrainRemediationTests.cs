// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Server.Features.ControlPlane.Remediation;
using Honua.TestKit.Attributes;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Honua.Server.Tests.Features.ControlPlane.AutoRemediationTestSupport;

namespace Honua.Server.Tests.Features.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
public sealed class AlertDispatchDrainRemediationTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_WhenEligibleAndEnabled_RedrivesBoundedBatchAndAudits()
    {
        var health = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddSeconds(-30), Pending = 5, DeadLettered = 120 });
        var store = Substitute.For<IAlertDispatchStore>();
        store.RedriveUnpausedDeadLettersAsync(BaseTime, 50, Arg.Any<CancellationToken>()).Returns(42);
        var auditLog = Substitute.For<IAuditLog>();
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(health, store, CreateGuard(EnabledAlertOptions(), new GuardConfig { AuditLog = auditLog }));

        var first = await candidate.TryRemediateAsync();
        var duplicate = await candidate.TryRemediateAsync();

        first.Acted.Should().BeTrue();
        first.AffectedCount.Should().Be(42);
        duplicate.Acted.Should().BeFalse();
        duplicate.Reason.Should().Be("already-acted-for-snapshot");
        await store.Received(1).RedriveUnpausedDeadLettersAsync(BaseTime, 50, Arg.Any<CancellationToken>());
        await auditLog.Received(1).RecordAsync(
            Arg.Is<AuditEvent>(e => e.Action == AlertDispatchBacklogDrainRemediationCandidate.ActionName
                && e.Outcome == AuditOutcome.Success),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_WhenConcurrentCallsRace_DrainsOnlyOnce()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var health = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddSeconds(-10), DeadLettered = 3 });
        var store = Substitute.For<IAlertDispatchStore>();
        store.RedriveUnpausedDeadLettersAsync(BaseTime, 3, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.TrySetResult();
                return release.Task;
            });
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(
            health, store, CreateGuard(EnabledAlertOptions(), new GuardConfig { AuditLog = Substitute.For<IAuditLog>() }));

        var firstTask = candidate.TryRemediateAsync();
        await started.Task;
        var second = await candidate.TryRemediateAsync();
        release.SetResult(3);
        var first = await firstTask;

        first.Acted.Should().BeTrue();
        second.Acted.Should().BeFalse();
        second.Reason.Should().Be("target-action-in-flight");
        await store.Received(1).RedriveUnpausedDeadLettersAsync(BaseTime, 3, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_WhenZeroRowsRedriven_ReportsRefusedWithoutSuccessAudit()
    {
        var health = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddSeconds(-10), DeadLettered = 3 });
        var store = Substitute.For<IAlertDispatchStore>();
        store.RedriveUnpausedDeadLettersAsync(BaseTime, 3, Arg.Any<CancellationToken>()).Returns(0);
        var auditLog = Substitute.For<IAuditLog>();
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(health, store, CreateGuard(EnabledAlertOptions(), new GuardConfig { AuditLog = auditLog }));

        var outcome = await candidate.TryRemediateAsync();

        outcome.Acted.Should().BeFalse();
        outcome.Reason.Should().Be("no-rows-affected");
        await auditLog.DidNotReceiveWithAnyArgs().RecordAsync(default!, default);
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
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(health, store, CreateGuard(options, new GuardConfig { AuditLog = auditLog, AutonomyOptions = autonomy }));

        var outcome = await candidate.TryRemediateAsync();

        outcome.Acted.Should().BeFalse();
        outcome.Reason.Should().Be(expectedReason);
        await store.DidNotReceiveWithAnyArgs().RedriveUnpausedDeadLettersAsync(default, default, default);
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
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(health, store, CreateGuard(EnabledAlertOptions(), new GuardConfig { AuditLog = Substitute.For<IAuditLog>() }));

        var outcome = await candidate.TryRemediateAsync();

        outcome.Acted.Should().BeFalse();
        outcome.Reason.Should().Be(expectedReason);
        await store.DidNotReceiveWithAnyArgs().RedriveUnpausedDeadLettersAsync(default, default, default);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDispatchDrain_WindowRateCap_RefusesWithinWindowAndResetsAfterExpiry()
    {
        var clock = new MutableTimeProvider(BaseTime);
        var health = CreateAlertHealth(new AlertFixture { ObservedAt = BaseTime.AddSeconds(-10), Pending = 0, DeadLettered = 2 });
        var store = Substitute.For<IAlertDispatchStore>();
        store.RedriveUnpausedDeadLettersAsync(Arg.Any<DateTimeOffset>(), 2, Arg.Any<CancellationToken>()).Returns(2);
        var options = EnabledAlertOptions();
        options.AlertDrainMaxDrainsPerWindow = 1;
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(
            health, store, CreateGuard(options, new GuardConfig { AuditLog = Substitute.For<IAuditLog>(), Clock = clock }));

        (await candidate.TryRemediateAsync()).Acted.Should().BeTrue();
        health.LastObservation.Returns(new AlertDispatchObservation(
            new AlertDispatchBacklog
            {
                PendingCount = 0,
                DeadLetteredCount = 4,
                Channels = [CreateActiveChannel(AlertChannelType.Webhook, deadLettered: 4)],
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
                Channels = [CreateActiveChannel(AlertChannelType.Webhook, deadLettered: 2)],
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
        store.RedriveUnpausedDeadLettersAsync(BaseTime, 2, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("dispatch store unavailable"));
        var options = EnabledAlertOptions();
        options.AlertDrainMaxDrainsPerWindow = 1;
        var candidate = new AlertDispatchBacklogDrainRemediationCandidate(
            health, store, CreateGuard(options, new GuardConfig { AuditLog = Substitute.For<IAuditLog>() }));

        var failed = () => candidate.TryRemediateAsync();
        await failed.Should().ThrowAsync<InvalidOperationException>();

        var capped = await candidate.TryRemediateAsync();
        capped.Acted.Should().BeFalse();
        capped.Reason.Should().Be("target-retry-limit-reached");
        await store.Received(1).RedriveUnpausedDeadLettersAsync(BaseTime, 2, Arg.Any<CancellationToken>());
    }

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
        Channels = [CreatePausedChannel(AlertChannelType.Webhook, deadLettered: 3)],
    });

    private static IAlertDispatchHealth CreatePartialPausedAlertHealth() => CreateAlertHealth(new AlertFixture
    {
        ObservedAt = BaseTime,
        DeadLettered = 5,
        Channels =
        [
            CreatePausedChannel(AlertChannelType.Webhook, deadLettered: 3),
            CreateActiveChannel(AlertChannelType.Slack, deadLettered: 2),
        ],
    });

    private static AlertDispatchChannelBacklog CreateActiveChannel(AlertChannelType channel, long deadLettered) => new()
    {
        ChannelType = channel,
        IsPaused = false,
        PendingCount = 0,
        RetryingCount = 0,
        DeadLetteredCount = deadLettered,
        OldestItemAt = BaseTime.AddMinutes(-5),
    };

    private static AlertDispatchChannelBacklog CreatePausedChannel(AlertChannelType channel, long deadLettered) => new()
    {
        ChannelType = channel,
        IsPaused = true,
        PendingCount = 0,
        RetryingCount = 0,
        DeadLetteredCount = deadLettered,
        OldestItemAt = BaseTime.AddMinutes(-5),
    };

    private static AutoRemediationCandidateOptions EnabledAlertOptions() => new()
    {
        Enabled = true,
        AlertDispatchBacklogDrainEnabled = true,
    };

    private static IAlertDispatchHealth CreateAlertHealth(AlertFixture fixture)
    {
        var channels = fixture.Channels.Count == 0 && fixture.IncludeDefaultChannel && fixture.DeadLettered > 0
            ? [CreateActiveChannel(AlertChannelType.Webhook, deadLettered: fixture.DeadLettered)]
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

    private sealed record AlertFixture
    {
        public required DateTimeOffset ObservedAt { get; init; }
        public long Pending { get; init; }
        public long DeadLettered { get; init; }
        public bool IncludeDefaultChannel { get; init; } = true;
        public IReadOnlyList<AlertDispatchChannelBacklog> Channels { get; init; } = [];
    }
}
