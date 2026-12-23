// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Alerts;
using Honua.Alerts.Ops;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Server.Tests.Features.Alerts;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Tests.Features.Infrastructure.Monitoring;
using Honua.Server.Tests.Infrastructure;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed partial class OpsNotificationReminderRunnerTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task DisabledDelivery_PreservesPendingIdentityUntilEnabledAndSurvivesRunnerRestart()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(new[] { Finding(clock.GetUtcNow(), OpsFindingSeverity.Critical) });
        var options = new AlertOptions { Enabled = true, Ops = new AlertOpsOptions { Enabled = false, Channels = ["webhook"] } };
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, options);
        OpsNotificationReminderRunner Runner() => new(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>());
        await Runner().RunAsync(CancellationToken.None);
        clock.Now = clock.Now.AddMinutes(1);
        var pending = (await harness.CreateNotificationStore().ListDueAsync(clock.GetUtcNow(), 100)).Single();
        await outbox.DidNotReceive().CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>());
        options.Ops.Enabled = true;
        await Runner().RunAsync(CancellationToken.None);
        await Runner().RunAsync(CancellationToken.None);
        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 && entries[0].AlertEvent.DedupeKey ==
                $"ops:ops-reminders:finding:finding-1:{pending.EpisodeId:N}:Critical:0"), Arg.Any<CancellationToken>());
        clock.Now = clock.Now.AddMinutes(30);
        await Runner().RunAsync(CancellationToken.None);
        await outbox.Received(2).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>());
        (await harness.CreateNotificationStore().ListDueAsync(clock.GetUtcNow(), 100)).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task SustainedFlappingBreach_NotifiesOnceAndClosesOnRecovery()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var start = DateTimeOffset.UtcNow;
        var clock = new ReminderClock(start);
        var findings = CreateFindings();
        var breach = Finding(start, OpsFindingSeverity.Warning);
        var breaching = true;
        findings.EvaluateAsync(Arg.Any<CancellationToken>())
            .Returns(_ => breaching ? new[] { breach } : Array.Empty<OpsFinding>());
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] }
        });
        var runner = new OpsNotificationReminderRunner(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>());

        for (var minute = 0; minute <= 180; minute += 5)
        {
            clock.Now = start.AddMinutes(minute);
            breaching = minute % 60 < 40;
            await runner.RunAsync(CancellationToken.None);
        }

        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>());
        breaching = false;
        clock.Now = start.AddMinutes(200);
        await runner.RunAsync(CancellationToken.None);
        (await harness.CreateNotificationStore().ListDueAsync(clock.Now.AddDays(2), 100)).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task ExpiredApproval_EmitsOneTerminalNoticeWithoutClosingFindingOrExecuting()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow.AddMinutes(1));
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(new[] { Finding(clock.GetUtcNow(), OpsFindingSeverity.Warning) });
        var proposal = new OperationProposal
        {
            ProposalId = Guid.NewGuid().ToString("N"),
            TenantId = "public",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            RequestedBy = "requester",
            Plan = new OperationProposalPlan { Summary = "Approval required", RiskLevel = ProposalRiskLevel.Medium },
            CreatedAt = clock.GetUtcNow().AddHours(-25),
            UpdatedAt = clock.GetUtcNow().AddHours(-25)
        };
        await harness.CreateProposalStore().TryCreateAsync(proposal);
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var channelState = new InMemoryAlertChannelDeliveryStateStore();
        await channelState.RecordDeadLetterAsync(new(AlertChannelType.Email, 1, DateTimeOffset.UtcNow.AddHours(1)));
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook", "email"] }
        }, channelState);
        var runner = new OpsNotificationReminderRunner(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>());
        await runner.RunAsync(CancellationToken.None);
        await runner.RunAsync(CancellationToken.None);
        (await harness.CreateProposalStore().GetAsync(proposal.ProposalId))!.Status.Should().Be(OperationProposalStatus.Expired);
        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].AlertEvent.ProposalId == proposal.ProposalId &&
                entries[0].Channels.SequenceEqual(new[] { AlertChannelType.Webhook, AlertChannelType.Email })), Arg.Any<CancellationToken>());
        var tomorrow = await harness.CreateNotificationStore().ListDueAsync(clock.GetUtcNow().AddDays(1), 100);
        tomorrow.Should().ContainSingle(schedule => schedule.Source == "finding" && schedule.SubjectId == "finding-1");
        tomorrow.Should().NotContain(schedule => schedule.Source == "proposal");
    }

    [IntegrationTest]
    public async Task ExpiredApproval_DeferredNoticeSurvivesRetentionSweepAndRunnerRestart()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow.AddMinutes(1));
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<OpsFinding>());
        var proposal = new OperationProposal
        {
            ProposalId = Guid.NewGuid().ToString("N"),
            TenantId = "public",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            RequestedBy = "requester",
            Plan = new OperationProposalPlan { Summary = "Approval required", RiskLevel = ProposalRiskLevel.Medium },
            CreatedAt = clock.Now.AddHours(-25),
            UpdatedAt = clock.Now.AddHours(-25)
        };
        await harness.CreateProposalStore().TryCreateAsync(proposal);
        await harness.ExecuteAsync($"UPDATE {harness.Table("operation_proposals")} SET expires_at = now() - interval '1 second'");
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var options = new AlertOptions { Enabled = true, Ops = new AlertOpsOptions { Enabled = false, Channels = ["webhook"] } };
        var notifications = CreateNotifications(outbox, options);
        OpsNotificationReminderRunner Runner() => new(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>());
        await Runner().RunAsync(CancellationToken.None);
        // Delivery may remain disabled longer than the refreshed terminal retention window.
        await harness.ExecuteAsync($"UPDATE {harness.Table("operation_proposals")} SET expires_at = now() - interval '1 second'");
        (await harness.CreateProposalStore().DeleteExpiredAsync(100, CancellationToken.None)).Should().Be(0);
        clock.Now = clock.Now.AddMinutes(1);
        options.Ops.Enabled = true;
        await Runner().RunAsync(CancellationToken.None);
        await Runner().RunAsync(CancellationToken.None);
        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Single().AlertEvent.ProposalId == proposal.ProposalId),
            Arg.Any<CancellationToken>());
        (await harness.CreateProposalStore().DeleteExpiredAsync(100, CancellationToken.None)).Should().Be(1);
    }

    [IntegrationTest]
    public async Task InformationalFinding_DoesNotCreateImmediateNotification()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(new[] { Finding(clock.GetUtcNow(), OpsFindingSeverity.Info) });
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] }
        });
        await new OpsNotificationReminderRunner(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>()).RunAsync(CancellationToken.None);
        (await harness.CreateNotificationStore().ListDueAsync(clock.GetUtcNow().AddDays(1), 100)).Should().BeEmpty();
        await outbox.DidNotReceive().CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    public async Task WatchdogIncident_SkipsTheStageNoticeTheWatchdogSentAndKeepsLaterReminders()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var start = DateTimeOffset.UtcNow;
        var clock = new ReminderClock(start);
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            Finding(start, OpsFindingSeverity.Critical) with { Rule = OpsWatchdogEventMapper.Rule },
        });
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] }
        });
        var runner = new OpsNotificationReminderRunner(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>());

        await runner.RunAsync(CancellationToken.None);
        clock.Now = start.AddMinutes(1);
        await runner.RunAsync(CancellationToken.None);
        await outbox.DidNotReceive().CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>());

        clock.Now = start.AddMinutes(31);
        await runner.RunAsync(CancellationToken.None);
        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    public async Task Escalation_AfterOutboxCommitBeforeAdvance_UsesDistinctIdentityOnRestart()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        await harness.CreateNotificationStore().ObserveAsync(new("finding", "finding-1", OpsFindingSeverity.Warning),
            clock.Now - PostgresOpsNotificationStore.WarningSettle);
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(new[] { Finding(clock.Now, OpsFindingSeverity.Warning) });
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] }
        });
        var committed = new HashSet<string>(StringComparer.Ordinal);
        var crash = true;
        outbox.CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var accepted = call.ArgAt<IReadOnlyList<AlertOutboxEntry>>(1)
                    .Select(entry => committed.Add(entry.AlertEvent.DedupeKey)).ToImmutableArray();
                if (crash)
                {
                    throw new InvalidOperationException("Simulated crash after commit");
                }
                return accepted;
            });
        OpsNotificationReminderRunner Runner() => new(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner().RunAsync(CancellationToken.None));
        crash = false;
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(new[] { Finding(clock.Now, OpsFindingSeverity.Critical) });
        await Runner().RunAsync(CancellationToken.None);
        await Runner().RunAsync(CancellationToken.None);
        committed.Should().HaveCount(2);
        committed.Should().Contain(key => key.EndsWith(":Warning:0", StringComparison.Ordinal));
        committed.Should().Contain(key => key.EndsWith(":Critical:0", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task FilteredWarningBatch_DoesNotStarveLaterCriticalFindingOrConsumePendingOrdinal()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var values = Enumerable.Range(0, 100).Select(index => Finding(clock.Now, OpsFindingSeverity.Warning)
            with
        { Id = $"warning-{index:D3}" }).ToList();
        var store = harness.CreateNotificationStore();
        foreach (var finding in values)
        {
            await store.ObserveAsync(new("finding", finding.Id, finding.Severity),
                clock.Now - PostgresOpsNotificationStore.WarningSettle - TimeSpan.FromMinutes(1));
        }
        values.Add(Finding(clock.Now, OpsFindingSeverity.Critical));
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(values);
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions
            { Enabled = true, Channels = ["webhook"], MinSeverity = AlertSeverity.Critical }
        });
        OpsNotificationReminderRunner Runner() => new(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>());
        await Runner().RunAsync(CancellationToken.None);
        await Runner().RunAsync(CancellationToken.None);
        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Single().AlertEvent.Severity == AlertSeverity.Critical),
            Arg.Any<CancellationToken>());
        var pending = await store.ListDueAsync(clock.Now.AddMinutes(1), 100);
        pending.Should().HaveCount(100).And.OnlyContain(schedule => schedule.NoticeNumber == 0);
    }

    [IntegrationTest]
    public async Task CriticalApproval_RemindsDailyInsteadOfUsingCriticalFindingCadence()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow.AddMinutes(1));
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<OpsFinding>());
        await harness.CreateProposalStore().TryCreateAsync(new OperationProposal
        {
            ProposalId = Guid.NewGuid().ToString("N"),
            TenantId = "public",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            RequestedBy = "requester",
            Plan = new OperationProposalPlan { Summary = "Critical approval", RiskLevel = ProposalRiskLevel.High },
            CreatedAt = clock.Now.AddMinutes(-2),
            UpdatedAt = clock.Now.AddMinutes(-2)
        });
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] }
        });
        await new OpsNotificationReminderRunner(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>()).RunAsync(CancellationToken.None);
        (await harness.CreateNotificationStore().ListDueAsync(clock.Now.AddHours(12), 100)).Should().BeEmpty();
        (await harness.CreateNotificationStore().ListDueAsync(clock.Now.AddDays(1), 100)).Should().ContainSingle();
    }

    [IntegrationTest]
    public async Task ColdTick_RefreshesDurableAlertObservationBeforeEvaluatingFindings()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var health = Substitute.For<IAlertDispatchHealth>();
        var refreshed = false;
        health.RefreshBacklogAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            refreshed = true;
            return new AlertDispatchBacklog { PendingCount = 1, DeadLetteredCount = 0 };
        });
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(_ => refreshed
            ? new[] { Finding(clock.Now, OpsFindingSeverity.Critical) } : Array.Empty<OpsFinding>());
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] }
        });
        await new OpsNotificationReminderRunner(harness.CreateNotificationStore(), findings,
            harness.CreateProposalStore(), notifications, clock, health).RunAsync(CancellationToken.None);
        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Single().AlertEvent.Severity == AlertSeverity.Critical),
            Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    public async Task UnavailableAlertObservation_PreservesExistingUnresolvedReminder()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var store = harness.CreateNotificationStore();
        await store.ObserveAsync(new("finding", "finding-1", OpsFindingSeverity.Critical), clock.Now);
        var pending = (await store.ListDueAsync(clock.Now, 100)).Single();
        var health = Substitute.For<IAlertDispatchHealth>();
        health.RefreshBacklogAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromException<AlertDispatchBacklog>(new InvalidOperationException("Storage unavailable")));
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<OpsFinding>());
        var notifications = CreateNotifications(Substitute.For<IAlertOutboxWriter>(), new AlertOptions());
        var runner = new OpsNotificationReminderRunner(store, findings, harness.CreateProposalStore(), notifications, clock, health);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(CancellationToken.None));
        await findings.DidNotReceive().EvaluateAsync(Arg.Any<CancellationToken>());
        (await store.ListDueAsync(clock.Now, 100)).Should().ContainSingle().Which.Should().BeEquivalentTo(pending);
    }

    public enum IncompleteEvidence
    {
        WorkflowOperations,
        ManagedCompose,
        SelfCheck,
        FailedJobs,
    }

    [IntegrationTheory]
    [InlineData(IncompleteEvidence.WorkflowOperations)]
    [InlineData(IncompleteEvidence.ManagedCompose)]
    [InlineData(IncompleteEvidence.SelfCheck)]
    [InlineData(IncompleteEvidence.FailedJobs)]
    public async Task IncompleteCollection_PreservesEpisodeUntilCompleteRecovery(IncompleteEvidence evidence)
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var store = harness.CreateNotificationStore();
        await store.ObserveAsync(new("finding", "finding-1", OpsFindingSeverity.Critical), clock.Now);
        var original = (await store.ListDueAsync(clock.Now, 100)).Single();
        var findings = CreateFindings();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<OpsFinding>());
        var posture = evidence switch
        {
            IncompleteEvidence.SelfCheck => await FailedSelfCheckPostureAsync(clock),
            IncompleteEvidence.FailedJobs => await UnreadFailedJobsPostureAsync(clock),
            IncompleteEvidence.ManagedCompose => UnreadableSourcePosture(clock,
                ManagedComposeObserver.SourceId, EvidencePostureVocabulary.BackendKinds.Composite),
            _ => UnreadableSourcePosture(clock,
                EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations, EvidencePostureVocabulary.BackendKinds.DurableStore),
        };
        findings.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(new OpsFindingsEvaluation
        {
            EvaluatedAt = clock.Now,
            Findings = [],
            Posture = posture
        });
        var notifications = CreateNotifications(Substitute.For<IAlertOutboxWriter>(), new AlertOptions());
        OpsNotificationReminderRunner Runner(IOpsFindingsEvidenceSource source) => new(store, source,
            harness.CreateProposalStore(), notifications, clock, Substitute.For<IAlertDispatchHealth>());
        await Runner(findings).RunAsync(CancellationToken.None);
        clock.Now += PostgresOpsNotificationStore.FindingAbsenceGrace;
        await Runner(findings).RunAsync(CancellationToken.None);
        (await store.ListDueAsync(clock.Now.AddMinutes(1), 100)).Should().ContainSingle()
            .Which.EpisodeId.Should().Be(original.EpisodeId);
        var recovered = CreateFindings();
        recovered.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(new[] { Finding(clock.Now, OpsFindingSeverity.Critical) });
        await Runner(recovered).RunAsync(CancellationToken.None);
        (await store.ListDueAsync(clock.Now.AddMinutes(1), 100)).Should().ContainSingle()
            .Which.EpisodeId.Should().Be(original.EpisodeId);
        recovered.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<OpsFinding>());
        clock.Now += PostgresOpsNotificationStore.FindingAbsenceGrace;
        await Runner(recovered).RunAsync(CancellationToken.None);
        (await store.ListDueAsync(clock.Now.AddMinutes(1), 100)).Should().BeEmpty();
    }

    [UnitTest]
    public void ForFinding_Reminder_UsesTheFindingWordsAndNamesTheReminder()
    {
        var finding = Finding(DateTimeOffset.UtcNow, OpsFindingSeverity.Critical);
        var schedule = Schedule("finding", finding.Id, noticeNumber: 2);

        var notification = OpsReminderNotices.ForFinding(schedule, finding);

        notification.Title.Should().Be(finding.Title);
        notification.Body.Should().Be($"{finding.Explanation} This is reminder 2 of an unresolved notice.");
        notification.OpenSince.Should().Be(schedule.FirstSeenAt);
        notification.ConsolePage!.Path.Should().Be($"operate/copilot#finding-{finding.Id}");
        notification.ConsolePage.Name.Should().NotContain("copilot");
    }

    [UnitTest]
    public void ForProposal_Expired_SaysNothingChangedAndLinksTheInbox()
    {
        var created = new DateTimeOffset(2026, 11, 21, 17, 10, 0, TimeSpan.Zero);
        var proposal = new OperationProposal
        {
            ProposalId = "proposal-1",
            TenantId = "public",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.Expired,
            RequestedBy = "requester",
            Plan = new OperationProposalPlan { Summary = "Change a setting", RiskLevel = ProposalRiskLevel.Medium },
            CreatedAt = created,
            UpdatedAt = created,
        };

        var notification = OpsReminderNotices.ForProposal(Schedule("proposal", "proposal-1", noticeNumber: 1), proposal);

        notification.Title.Should().Be("Approval expired without execution");
        notification.Body.Should().Be("\"Change a setting\" was not approved in time, so nothing was changed.");
        notification.ConsolePage!.Path.Should().Be("inbox?proposalId=proposal-1");
    }

    private static OpsNotificationSchedule Schedule(string source, string subjectId, int noticeNumber) => new()
    {
        Source = source,
        SubjectId = subjectId,
        EpisodeId = Guid.NewGuid(),
        FirstSeenAt = new DateTimeOffset(2026, 11, 21, 17, 45, 0, TimeSpan.Zero),
        Severity = OpsFindingSeverity.Warning,
        NoticeNumber = noticeNumber,
        Revision = 1,
    };

    private static EvidencePosture UnreadableSourcePosture(TimeProvider clock, string sourceId, string backendKind)
        => EvidencePostureFactory.Build(clock.GetUtcNow(), [
            EvidencePostureFactory.Complete(EvidencePostureVocabulary.SourceIds.FindingsGpQueue,
                EvidencePostureVocabulary.BackendKinds.DurableStore, "job-store", clock.GetUtcNow(), TimeSpan.FromDays(1)),
            EvidencePostureFactory.Unavailable(sourceId, backendKind, "unreadable",
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable)]);

    private static async Task<EvidencePosture> FailedSelfCheckPostureAsync(TimeProvider clock)
    {
        var source = Substitute.For<IOpsSelfCheckSource>();
        source.CurrentVersion.Returns("2026.1");
        source.ReadIdentityProvidersAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<OpsIdentityProviderHealth>>(new InvalidOperationException()));
        source.ReadLatestReleaseAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<OpsPublishedRelease?>(null));
        using var checks = new OpsSelfChecks(clock, source);
        var sample = await checks.EvaluateWithEvidenceAsync();
        return EvidencePostureFactory.Build(clock.GetUtcNow(), [.. sample.Sources]);
    }

    // Only the failed-job source, so no other source can be what keeps the episode open.
    private static async Task<EvidencePosture> UnreadFailedJobsPostureAsync(TimeProvider clock)
    {
        var jobs = Substitute.For<IExecutionJobStore>();
        jobs.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns([]);
        jobs.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [], NextCursor = "next" });
        var service = WorkflowSourceFixture.CreateService(Substitute.For<IWorkflowOperationStore>(), new ControlPlaneOptions(),
            new OpsFindingsCollectionLedger(), clock, new() { JobStore = jobs });
        var evaluation = await service.EvaluateWithEvidenceAsync();
        var requiredSourceIds = OpsFindingEvidenceMap.RequiredSourceIds(OpsFindingsService.RuleBackgroundJobFailed);
        return EvidencePostureFactory.Build(clock.GetUtcNow(),
            [evaluation.Posture.Sources.Single(source => requiredSourceIds.Contains(source.SourceId))]);
    }

    [IntegrationTest]
    public async Task IncompleteCollection_SaturatedAbsentEpisodesAllowLaterActionableReminder()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var store = harness.CreateNotificationStore();
        for (var index = 0; index < 100; index++)
        {
            await store.ObserveAsync(new("finding", $"absent-{index:D3}", OpsFindingSeverity.Critical), clock.Now);
        }
        var original = await store.ListDueAsync(clock.Now, 100);
        clock.Now = clock.Now.AddSeconds(1);
        var finding = Finding(clock.Now, OpsFindingSeverity.Critical);
        var findings = CreateFindings();
        findings.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(new OpsFindingsEvaluation
        {
            EvaluatedAt = clock.Now,
            Findings = [finding],
            Posture = EvidencePostureFactory.Build(clock.Now, [EvidencePostureFactory.Unavailable(
                EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations,
                EvidencePostureVocabulary.BackendKinds.DurableStore, "workflow-store",
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable)])
        });
        var outbox = Substitute.For<IAlertOutboxWriter>();
        var notifications = CreateNotifications(outbox, new AlertOptions
        {
            Enabled = true,
            Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] }
        });
        OpsNotificationReminderRunner Runner() => new(store, findings, harness.CreateProposalStore(),
            notifications, clock, Substitute.For<IAlertDispatchHealth>());
        await Runner().RunAsync(CancellationToken.None);
        // Active findings are dispatched immediately without waiting for absent episodes to be deferred.
        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].AlertEvent.DedupeKey.Contains("finding:finding-1:")), Arg.Any<CancellationToken>());
        // A second pass does not duplicate the notice and leaves all 100 absent episodes untouched.
        await Runner().RunAsync(CancellationToken.None);
        await outbox.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>());
        var preserved = await store.ListDueAsync(clock.Now.AddMinutes(1), 100);
        preserved.Should().BeEquivalentTo(original, options => options.Excluding(row => row.Revision));
    }

    [IntegrationTest]
    public async Task TwoReplicas_AbsentReplicaDoesNotDeferActiveReplicaReminder()
    {
        await using var harness = await ControlPlaneStateHarness.CreateAsync(database, nameof(OpsNotificationReminderRunnerTests));
        var clock = new ReminderClock(DateTimeOffset.UtcNow);
        var storeA = harness.CreateNotificationStore();
        var findingsA = CreateFindings();
        findingsA.EvaluateAsync(Arg.Any<CancellationToken>())
            .Returns(_ => new[] { Finding(clock.GetUtcNow(), OpsFindingSeverity.Critical) });
        var outboxA = Substitute.For<IAlertOutboxWriter>();
        var outboxB = Substitute.For<IAlertOutboxWriter>();
        var options = new AlertOptions { Enabled = true, Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] } };
        var runnerA = new OpsNotificationReminderRunner(storeA, findingsA, harness.CreateProposalStore(),
            CreateNotifications(outboxA, options), clock, Substitute.For<IAlertDispatchHealth>());
        var runnerB = new OpsNotificationReminderRunner(harness.CreateNotificationStore(), CreateIncompleteEmptyFindings(clock),
            harness.CreateProposalStore(), CreateNotifications(outboxB, options), clock, Substitute.For<IAlertDispatchHealth>());

        await storeA.ObserveAsync(new("finding", "finding-1", OpsFindingSeverity.Critical), clock.Now);
        await runnerB.RunAsync(CancellationToken.None);
        clock.Now = clock.Now.AddSeconds(15);
        await runnerB.RunAsync(CancellationToken.None);
        clock.Now = clock.Now.AddSeconds(15);

        await runnerA.RunAsync(CancellationToken.None);
        await outboxB.DidNotReceive().CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>());
        await outboxA.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].AlertEvent.DedupeKey.EndsWith(":Critical:0", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());

        clock.Now = clock.Now.AddMinutes(30);
        await runnerB.RunAsync(CancellationToken.None);
        clock.Now = clock.Now.AddSeconds(10);
        await runnerA.RunAsync(CancellationToken.None);
        await outboxA.Received(1).CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Is<IReadOnlyList<AlertOutboxEntry>>(entries => entries.Count == 1 &&
                entries[0].AlertEvent.DedupeKey.EndsWith(":Critical:1", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    private static IOpsFindingsEvidenceSource CreateIncompleteEmptyFindings(TimeProvider clock)
    {
        var source = CreateFindings();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(_ => new OpsFindingsEvaluation
        {
            EvaluatedAt = clock.GetUtcNow(),
            Findings = [],
            Posture = EvidencePostureFactory.Build(clock.GetUtcNow(), [EvidencePostureFactory.Unavailable(
                EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations,
                EvidencePostureVocabulary.BackendKinds.DurableStore, "workflow-store",
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable)])
        });
        return source;
    }

    private static IOpsFindingsEvidenceSource CreateFindings()
    {
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var now = DateTimeOffset.UtcNow;
            return new OpsFindingsEvaluation
            {
                EvaluatedAt = now,
                Findings = await source.EvaluateAsync(call.Arg<CancellationToken>()),
                Posture = EvidencePostureFactory.Build(now, [EvidencePostureFactory.Complete(
                    EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations,
                    EvidencePostureVocabulary.BackendKinds.DurableStore, "workflow-store", now, TimeSpan.FromDays(1))])
            };
        });
        return source;
    }

    private static OpsFinding Finding(DateTimeOffset now, OpsFindingSeverity severity) => new()
    {
        Id = "finding-1",
        Rule = "test-rule",
        Severity = severity,
        Title = "Finding",
        Explanation = "Needs operator attention",
        DetectedAt = now,
        Subject = new OpsFindingSubject(),
        EvidenceRefs = []
    };

    private static OpsNotificationService CreateNotifications(IAlertOutboxWriter outbox, AlertOptions options,
        IAlertChannelDeliveryStateStore? channelState = null)
    {
        outbox.CommitEvaluationAsync(Arg.Any<IReadOnlyCollection<AlertStateSnapshot>>(),
            Arg.Any<IReadOnlyList<AlertOutboxEntry>>(), Arg.Any<CancellationToken>())
            .Returns(call => ImmutableArray.CreateRange(Enumerable.Repeat(true, call.ArgAt<IReadOnlyList<AlertOutboxEntry>>(1).Count)));
        var configured = Options.Create(options);
        var metrics = TestTelemetry.CreateAlertPipelineMetrics();
        return new OpsNotificationService(new AlertDispatchWriter(outbox, metrics, NullLogger<AlertDispatchWriter>.Instance),
            AlertChannelGateTestServices.CreateBreaker(configured, channelState), configured, metrics, NullLogger<OpsNotificationService>.Instance);
    }

    private sealed class ReminderClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
