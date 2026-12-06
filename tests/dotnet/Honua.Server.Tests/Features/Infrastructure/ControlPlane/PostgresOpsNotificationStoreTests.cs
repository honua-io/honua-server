// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresOpsNotificationStoreTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task Observe_RestartPreservesEpisodeAndOnlyOneReminderAdvanceWins()
    {
        await using var harness = await CreateHarnessAsync();
        var now = DateTimeOffset.UtcNow;
        await harness.CreateNotificationStore().ObserveAsync(new("finding", "subject", OpsFindingSeverity.Critical), now);
        var due = (await harness.CreateNotificationStore().ListDueAsync(now, 100)).Single();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            harness.CreateNotificationStore().TryAdvanceAsync(due, now.AddMinutes(30))));
        outcomes.Count(won => won).Should().Be(1);
        (await harness.CreateNotificationStore().ListDueAsync(now, 100)).Should().BeEmpty();
        var reminder = (await harness.CreateNotificationStore().ListDueAsync(now.AddMinutes(30), 100)).Single();
        reminder.EpisodeId.Should().Be(due.EpisodeId);
        reminder.FirstSeenAt.Should().BeCloseTo(now, TimeSpan.FromMilliseconds(1));
        reminder.NoticeNumber.Should().Be(1);
    }

    [IntegrationTest]
    public async Task Observe_ReopenWithinCoolDown_ContinuesEpisodeAndItsCadence()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        var settle = PostgresOpsNotificationStore.WarningSettle;
        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Warning), now);
        var first = (await store.ListDueAsync(now + settle, 100)).Single();
        (await store.TryAdvanceAsync(first, now.AddHours(24))).Should().BeTrue();
        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Warning), now.AddMinutes(16));
        (await store.ListDueAsync(now.AddMinutes(16), 100)).Should().BeEmpty();
        var absent = now.AddMinutes(17) + PostgresOpsNotificationStore.FindingAbsenceGrace;
        await store.CloseMissingFindingsAsync([], absent);
        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Warning), absent.AddMinutes(1));
        (await store.ListDueAsync(absent.AddMinutes(1) + settle, 100)).Should().BeEmpty();
        var continued = (await store.ListDueAsync(now.AddHours(24), 100)).Single();
        continued.EpisodeId.Should().Be(first.EpisodeId);
        continued.FirstSeenAt.Should().BeCloseTo(now, TimeSpan.FromMilliseconds(1));
        continued.NoticeNumber.Should().Be(1);
    }

    [IntegrationTest]
    public async Task Observe_ReopenAfterCoolDown_StartsNewEpisode()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Warning), now);
        var first = (await store.ListDueAsync(now + PostgresOpsNotificationStore.WarningSettle, 100)).Single();
        (await store.TryAdvanceAsync(first, now.AddHours(24))).Should().BeTrue();
        var closedAt = now.AddMinutes(30);
        await store.CloseMissingFindingsAsync([], closedAt);
        var reopenedAt = closedAt + PostgresOpsNotificationStore.EpisodeReopenCoolDown + TimeSpan.FromMinutes(1);

        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Warning), reopenedAt);

        var reopened = (await store.ListDueAsync(reopenedAt + PostgresOpsNotificationStore.WarningSettle, 100)).Single();
        reopened.EpisodeId.Should().NotBe(first.EpisodeId);
        reopened.NoticeNumber.Should().Be(0);
    }

    [IntegrationTest]
    public async Task Acknowledge_SilencesTheEpisodeUntilItEscalatesOrReopens()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Warning), now);

        (await store.AcknowledgeFindingAsync(new("subject", "admin", now))).Should().BeTrue();

        (await store.ListDueAsync(now.AddDays(2), 100)).Should().BeEmpty();
        var episode = (await store.ReadOpenFindingEpisodesAsync(["subject", "other"]))["subject"];
        episode.FirstSeenAt.Should().BeCloseTo(now, TimeSpan.FromMilliseconds(1));
        episode.AcknowledgedBy.Should().Be("admin");
        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Warning), now.AddMinutes(5));
        (await store.ListDueAsync(now.AddDays(2), 100)).Should().BeEmpty();

        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Critical), now.AddMinutes(10));

        (await store.ListDueAsync(now.AddMinutes(10), 100)).Should().ContainSingle();
        (await store.ReadOpenFindingEpisodesAsync(["subject"]))["subject"].AcknowledgedAt.Should().BeNull();
    }

    [IntegrationTest]
    public async Task Acknowledge_WithoutAnOpenEpisode_ChangesNothing()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();

        (await store.AcknowledgeFindingAsync(new("missing", "admin", DateTimeOffset.UtcNow))).Should().BeFalse();
        (await store.ReadOpenFindingEpisodesAsync(["missing"])).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task Observe_ReopenBeforeAnyNoticeAdvanced_KeepsTheSameNoticeIdentity()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        await store.ObserveAsync(new("finding", "cold-start", OpsFindingSeverity.Warning), now);
        var due = (await store.ListDueAsync(now + PostgresOpsNotificationStore.WarningSettle, 100)).Single();

        for (var flap = 1; flap <= 5; flap++)
        {
            var closedAt = now.AddMinutes(30 * flap);
            await store.CloseMissingFindingsAsync([], closedAt);
            await store.ObserveAsync(new("finding", "cold-start", OpsFindingSeverity.Warning), closedAt.AddMinutes(5));
        }

        var stillDue = (await store.ListDueAsync(now.AddHours(3), 100)).Single();
        (stillDue.EpisodeId, stillDue.NoticeNumber).Should().Be((due.EpisodeId, due.NoticeNumber),
            "a flapping finding keeps one notice identity, so the outbox sends it once");
    }

    [IntegrationTest]
    public async Task CloseMissing_AnotherReplicasEarlierSample_KeepsEpisodeOpenWithinGrace()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        await store.ObserveAsync(new("finding", "per-replica", OpsFindingSeverity.Critical), now);
        var first = (await store.ListDueAsync(now, 100)).Single();
        (await store.TryAdvanceAsync(first, now.AddMinutes(30))).Should().BeTrue();

        await store.CloseMissingFindingsAsync([], now.AddMinutes(5));
        await store.ObserveAsync(new("finding", "per-replica", OpsFindingSeverity.Critical), now.AddMinutes(6));

        var kept = (await store.ListDueAsync(now.AddMinutes(30), 100)).Single();
        kept.EpisodeId.Should().Be(first.EpisodeId, "a pass that missed the finding must not start a second episode");
        kept.NoticeNumber.Should().Be(1);
        await store.CloseMissingFindingsAsync([], now.AddMinutes(6) + PostgresOpsNotificationStore.FindingAbsenceGrace);
        (await store.ListDueAsync(now.AddMinutes(30), 100)).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task Observe_WarningWaitsForSettleWindowButCriticalAndEscalationDoNot()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        await store.ObserveAsync(new("finding", "transient", OpsFindingSeverity.Warning), now);
        await store.ObserveAsync(new("finding", "escalates", OpsFindingSeverity.Warning), now);
        await store.ObserveAsync(new("finding", "critical", OpsFindingSeverity.Critical), now);
        (await store.ListDueAsync(now, 100)).Select(due => due.SubjectId).Should().Equal("critical");
        await store.ObserveAsync(new("finding", "escalates", OpsFindingSeverity.Critical), now.AddMinutes(2));
        await store.CloseMissingFindingsAsync(["critical", "escalates"], now.AddMinutes(5) + PostgresOpsNotificationStore.FindingAbsenceGrace);
        var due = await store.ListDueAsync(now.AddDays(2), 100);
        due.Select(schedule => schedule.SubjectId).Should().BeEquivalentTo("critical", "escalates");
    }

    [IntegrationTest]
    public async Task Observe_FlappingWarningSendsAtMostOneNoticeADay()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        await store.ObserveAsync(new("finding", "flap", OpsFindingSeverity.Warning), now);
        var first = (await store.ListDueAsync(now.AddMinutes(16), 100)).Single();
        (await store.TryAdvanceAsync(first, now.AddMinutes(16).AddHours(24))).Should().BeTrue();
        for (var episode = 1; episode <= 3; episode++)
        {
            var reopenedAt = now.AddHours(episode);
            await store.CloseMissingFindingsAsync([], reopenedAt.AddMinutes(-10));
            await store.ObserveAsync(new("finding", "flap", OpsFindingSeverity.Warning), reopenedAt);
            (await store.ListDueAsync(reopenedAt.AddMinutes(30), 100)).Should().BeEmpty();
        }
        (await store.ListDueAsync(now.AddMinutes(16).AddHours(24), 100)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task Observe_DowngradeUsesCurrentSeverityAndWarningCadence()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Critical), now);
        var first = (await store.ListDueAsync(now, 100)).Single();
        await store.TryAdvanceAsync(first, now.AddMinutes(30));
        await store.ObserveAsync(new("finding", "subject", OpsFindingSeverity.Warning), now.AddMinutes(1));
        (await store.ListDueAsync(now.AddHours(23), 100)).Should().BeEmpty();
        var due = (await store.ListDueAsync(now.AddDays(1).AddMinutes(1), 100)).Single();
        due.Severity.Should().Be(OpsFindingSeverity.Warning);
        due.EpisodeId.Should().Be(first.EpisodeId);
    }

    [IntegrationTest]
    public async Task Expire_RecordsTerminalStateAndDueNoticeTogetherButLeavesExecutionAlone()
    {
        await using var harness = await CreateHarnessAsync();
        var now = DateTimeOffset.UtcNow;
        var waiting = Proposal(now, OperationProposalStatus.AwaitingApproval);
        var executing = Proposal(now, OperationProposalStatus.Executing);
        await harness.CreateProposalStore().TryCreateAsync(waiting);
        await harness.CreateProposalStore().TryCreateAsync(executing);
        (await harness.CreateNotificationStore().ExpireApprovalsAsync(100)).Should().Be(1);
        (await harness.CreateNotificationStore().ExpireApprovalsAsync(100)).Should().Be(0);
        var expired = (await harness.CreateProposalStore().GetAsync(waiting.ProposalId))!;
        expired.Status.Should().Be(OperationProposalStatus.Expired);
        expired.Version.Should().Be(1);
        (await harness.CreateProposalStore().GetAsync(executing.ProposalId))!.Status
            .Should().Be(OperationProposalStatus.Executing);
        var notice = (await harness.CreateNotificationStore().ListDueAsync(now.AddMinutes(1), 100)).Single();
        notice.Source.Should().Be("proposal");
        notice.SubjectId.Should().Be(waiting.ProposalId);
        (await harness.CreateProposalStore().TrySetAsync(expired with { Status = OperationProposalStatus.Executing }))
            .Should().BeFalse();
    }

    [IntegrationTest]
    public async Task Expire_AtomicallyCancelsAwaitingInstanceAndRefreshesTerminalRetention()
    {
        await using var harness = await CreateHarnessAsync();
        var now = DateTimeOffset.UtcNow;
        var instanceId = $"opi-{Guid.NewGuid():N}";
        var proposal = Proposal(now, OperationProposalStatus.AwaitingApproval) with
        {
            Audit = new OperationAuditInfo { OperationInstanceId = instanceId }
        };
        await harness.CreateProposalStore().TryCreateAsync(proposal);
        await harness.CreateInstanceStore().TryCreateAsync(new OperationHandle
        {
            OperationInstanceId = instanceId,
            OperationId = "admin.test.operation",
            ProposalId = proposal.ProposalId,
            Status = OperationHandleStatus.RequiresApproval,
            CorrelationId = "correlation",
            CreatedAt = now,
            UpdatedAt = now
        });
        await harness.ExecuteAsync($"UPDATE {harness.Table("operation_proposals")} SET expires_at = now() - interval '1 second'");
        await harness.ExecuteAsync($"UPDATE {harness.Table("operation_instances")} SET expires_at = now() - interval '1 second'");
        (await harness.CreateNotificationStore().ExpireApprovalsAsync(100)).Should().Be(1);
        (await harness.CreateProposalStore().DeleteExpiredAsync(100, CancellationToken.None)).Should().Be(0);
        (await harness.CreateInstanceStore().DeleteExpiredAsync(100, CancellationToken.None)).Should().Be(0);
        var instance = (await harness.CreateInstanceStore().GetAsync(instanceId))!;
        instance.Status.Should().Be(OperationHandleStatus.Cancelled);
        instance.Reason.Should().Be("Human approval expired without execution.");
        instance.Version.Should().Be(1);
        (await harness.CreateInstanceStore().ListActiveAsync()).Should().BeEmpty();
        (await harness.CreateNotificationStore().ListDueAsync(now.AddMinutes(1), 100)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task ListDue_BoundsBatchAndDoesNotReturnClosedOrFutureRows()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateNotificationStore();
        var now = DateTimeOffset.UtcNow;
        foreach (var subject in new[] { "a", "b", "c" })
        {
            await store.ObserveAsync(new("finding", subject, OpsFindingSeverity.Warning), now);
        }
        var settled = now + PostgresOpsNotificationStore.WarningSettle;
        (await store.ListDueAsync(settled, 2)).Should().HaveCount(2);
        await store.CloseMissingFindingsAsync(["a"], now + PostgresOpsNotificationStore.FindingAbsenceGrace);
        var remaining = (await store.ListDueAsync(settled, 100)).Single();
        remaining.SubjectId.Should().Be("a");
        (await store.TryAdvanceAsync(remaining, now.AddDays(1))).Should().BeTrue();
        (await store.ListDueAsync(settled, 100)).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task ObserveAwaiting_BoundsNewRowsAndPreservesClosedAndAdvancedSchedules()
    {
        await using var harness = await CreateHarnessAsync();
        var now = DateTimeOffset.UtcNow;
        var first = Proposal(now, OperationProposalStatus.AwaitingApproval) with
        {
            CreatedAt = now.AddMinutes(-10),
            UpdatedAt = now.AddMinutes(-10)
        };
        var second = first with { ProposalId = Guid.NewGuid().ToString("N") };
        await harness.CreateProposalStore().TryCreateAsync(first);
        await harness.CreateProposalStore().TryCreateAsync(second);
        var store = harness.CreateNotificationStore();
        (await store.ObserveAwaitingAsync(1)).Should().Be(1);
        var observed = (await store.ListDueAsync(now.AddMinutes(1), 100)).Single();
        observed.FirstSeenAt.Should().BeCloseTo(first.CreatedAt, TimeSpan.FromMilliseconds(1));
        (await store.TryAdvanceAsync(observed, now.AddDays(1))).Should().BeTrue();
        (await harness.CreateNotificationStore().ObserveAwaitingAsync(100)).Should().Be(1);
        var other = (await store.ListDueAsync(now.AddMinutes(1), 100)).Single();
        other.SubjectId.Should().NotBe(observed.SubjectId);
        (await store.TryCloseAsync(other, now)).Should().BeTrue();
        (await store.TryCloseAsync(other, now)).Should().BeFalse();
        (await harness.CreateNotificationStore().ObserveAwaitingAsync(100)).Should().Be(0);
        (await store.ListDueAsync(now.AddMinutes(1), 100)).Should().BeEmpty();
        var reminder = (await store.ListDueAsync(now.AddDays(1).AddMinutes(1), 100)).Single();
        reminder.EpisodeId.Should().Be(observed.EpisodeId);
        reminder.NoticeNumber.Should().Be(1);
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresOpsNotificationStoreTests));

    private static OperationProposal Proposal(DateTimeOffset now, OperationProposalStatus status)
        => new()
        {
            ProposalId = Guid.NewGuid().ToString("N"),
            TenantId = "public",
            Kind = OperationClass.AdminConfigChange,
            Status = status,
            RequestedBy = "requester",
            Plan = new OperationProposalPlan { Summary = "Change a setting", RiskLevel = ProposalRiskLevel.Medium },
            CreatedAt = now.AddHours(-25),
            UpdatedAt = now.AddHours(-25)
        };
}
