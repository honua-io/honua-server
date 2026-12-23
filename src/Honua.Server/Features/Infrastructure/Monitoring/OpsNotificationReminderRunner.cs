// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;
using Honua.Alerts.Ops;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed class OpsNotificationReminderRunner(
    PostgresOpsNotificationStore schedules,
    IOpsFindingsEvidenceSource findingsService,
    IOperationProposalStore proposals,
    OpsNotificationService notifications,
    TimeProvider timeProvider,
    IAlertDispatchHealth alertHealth)
{
    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        await schedules.ExpireApprovalsAsync(100, cancellationToken).ConfigureAwait(false);
        await alertHealth.RefreshBacklogAsync(cancellationToken).ConfigureAwait(false);
        var evaluation = await findingsService.EvaluateWithEvidenceAsync(cancellationToken).ConfigureAwait(false);
        var findings = evaluation.Findings;
        var actionable = findings.Where(finding => finding.Severity >= OpsFindingSeverity.Warning)
            .ToDictionary(finding => finding.Id, StringComparer.Ordinal);
        var now = timeProvider.GetUtcNow();
        foreach (var finding in actionable.Values)
        {
            await schedules.ObserveAsync(new("finding", finding.Id, finding.Severity), now, cancellationToken)
                .ConfigureAwait(false);
        }
        var actionableSubjects = actionable.Keys.ToArray();
        await CloseResolvedFindingsAsync(evaluation, actionableSubjects, cancellationToken).ConfigureAwait(false);
        await schedules.ObserveAwaitingAsync(100, cancellationToken).ConfigureAwait(false);
        var due = await schedules.ListDueForDispatchAsync(new(now, 100, actionableSubjects), cancellationToken)
            .ConfigureAwait(false);
        foreach (var schedule in due)
        {
            await DispatchAsync(schedule, actionable, cancellationToken).ConfigureAwait(false);
        }
    }

    // The aggregate posture includes unconfigured sources, so inspect the individual sources instead.
    private async Task CloseResolvedFindingsAsync(OpsFindingsEvaluation evaluation,
        string[] actionableSubjects, CancellationToken cancellationToken)
    {
        if (!evaluation.IndividualSources.Any())
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        var missing = await schedules.ListMissingFindingsAsync(actionableSubjects, now, cancellationToken).ConfigureAwait(false);
        var unconfirmed = missing.Where(findingId => !OpsFindingAbsence.IsConfirmed(findingId, evaluation, now));
        await schedules.CloseMissingFindingsAsync([.. actionableSubjects, .. unconfirmed], now, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task DispatchAsync(OpsNotificationSchedule schedule,
        Dictionary<string, OpsFinding> findings, CancellationToken cancellationToken)
    {
        var terminal = false;
        OpsNotification notification;
        if (schedule.Source == "proposal")
        {
            var proposal = await proposals.GetAsync(schedule.SubjectId, cancellationToken).ConfigureAwait(false);
            terminal = proposal?.Status == OperationProposalStatus.Expired;
            if (proposal is null || (!terminal && proposal.Status != OperationProposalStatus.AwaitingApproval))
            {
                await schedules.TryCloseAsync(schedule, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                return;
            }
            notification = OpsReminderNotices.ForProposal(schedule, proposal);
        }
        else if (findings.TryGetValue(schedule.SubjectId, out var finding))
        {
            if (IsDeliveredByTheWatchdog(schedule, finding))
            {
                var nextReminder = OpsNotificationCadence.NextNotice(
                    schedule.Severity, schedule.FirstSeenAt, timeProvider.GetUtcNow());
                await schedules.TryAdvanceAsync(schedule, nextReminder, cancellationToken).ConfigureAwait(false);
                return;
            }

            notification = OpsReminderNotices.ForFinding(schedule, finding);
        }
        else
        {
            // Leave findings absent from this replica's evaluation untouched so another replica
            // that observes the finding can dispatch it on schedule without being deferred.
            return;
        }

        // The expiry notice is the last one for its proposal, so a channel with an open circuit must still get it.
        var accepted = terminal
            ? await notifications.TryNotifyOnceAsync(notification, cancellationToken).ConfigureAwait(false)
            : await notifications.TryNotifyAsync(notification, cancellationToken).ConfigureAwait(false);
        if (!accepted)
        {
            // Keep the pending ordinal, but let later due rows progress when this row is filtered
            // or delivery is disabled. A later enable/retry still uses the same outbox identity.
            await schedules.TryDeferAsync(schedule, timeProvider.GetUtcNow().AddMinutes(1), cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        var now = timeProvider.GetUtcNow();
        if (terminal)
        {
            await schedules.TryCloseAsync(schedule, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var next = schedule.Source == "proposal"
                ? now.AddDays(1)
                : OpsNotificationCadence.NextNotice(schedule.Severity, schedule.FirstSeenAt, now);
            await schedules.TryAdvanceAsync(schedule, next, cancellationToken).ConfigureAwait(false);
        }
    }

    // The watchdog emails each incident stage itself; the server sends only the later reminders.
    private static bool IsDeliveredByTheWatchdog(OpsNotificationSchedule schedule, OpsFinding finding)
        => schedule.NoticeNumber == 0 && string.Equals(finding.Rule, OpsWatchdogEventMapper.Rule, StringComparison.Ordinal);
}
