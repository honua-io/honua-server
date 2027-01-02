// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts.Ops;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Server.Features.Operations;

namespace Honua.Infrastructure.Monitoring;

// A reminder can reach the inbox long after it fell due (delivery retries through an outage), so it says what is
// wrong in the finding's own words, since when, and which reminder it is; identifiers stay in the machine payload.
internal static class OpsReminderNotices
{
    private const string Source = "ops-reminders";

    internal static OpsNotification ForFinding(OpsNotificationSchedule schedule, OpsFinding finding)
        => Notice(schedule) with
        {
            Title = finding.Title,
            Body = $"{finding.Explanation}{ReminderSuffix(schedule)}",
            WhatToDo = finding.RecommendedAction is { } action
                ? $"Review the proposed fix and approve it if it is right: {action.Summary}"
                : "Open the finding, check its evidence and decide what to change.",
            ConsolePage = OpsConsolePage.Finding(finding.Id),
            FindingId = finding.Id,
            ReminderGuidance = $"Acknowledge or resolve the finding in the Honua Console to stop reminders. {OpsNotificationCadence.DescribeCadence(schedule.Severity)}",
        };

    internal static OpsNotification ForProposal(OpsNotificationSchedule schedule, OperationProposal proposal)
    {
        var redactedSummary = ProposalContentView.SummaryOf(proposal);
        var summary = string.IsNullOrWhiteSpace(redactedSummary) ? "A requested change" : redactedSummary;
        var expired = proposal.Status == OperationProposalStatus.Expired;
        return Notice(schedule) with
        {
            Title = expired ? "Approval expired without execution" : "Human approval required",
            Body = expired
                ? $"\"{summary}\" was not approved in time, so nothing was changed."
                : $"\"{summary}\" is waiting for a person to approve or reject it.{ReminderSuffix(schedule)}",
            WhatToDo = expired
                ? "Request the change again if it is still needed."
                : "Approve or reject the request in the approval Inbox.",
            ConsolePage = OpsConsolePage.Approval(proposal.ProposalId),
            ProposalId = proposal.ProposalId,
            OperationInstanceId = proposal.Audit.OperationInstanceId,
            CorrelationId = proposal.Audit.CorrelationId,
            AuditId = proposal.Audit.AuditId,
        };
    }

    private static OpsNotification Notice(OpsNotificationSchedule schedule) => new()
    {
        Source = Source,
        Severity = schedule.Severity == OpsFindingSeverity.Critical ? AlertSeverity.Critical : AlertSeverity.Warning,
        Title = string.Empty,
        Body = string.Empty,
        DedupeIdentifier = $"{schedule.Source}:{schedule.SubjectId}:{schedule.EpisodeId:N}:{schedule.Severity}:{schedule.NoticeNumber}",
        OpenSince = schedule.FirstSeenAt,
    };

    private static string ReminderSuffix(OpsNotificationSchedule schedule)
        => schedule.NoticeNumber == 0 ? string.Empty : $" This is reminder {schedule.NoticeNumber} of an unresolved notice.";
}
