// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed record OpsNotificationCheckStatus
{
    public DateTimeOffset? LastSucceededAt { get; init; }

    public DateTimeOffset? FailingSince { get; init; }

    public string? LastErrorType { get; init; }
}

// Tracks the outcome of the periodic operations-notice check so a failing reminder loop
// surfaces as an operations finding instead of disappearing into warning logs.
internal sealed class OpsNotificationCheckHealth
{
    internal const string RuleFailed = "ops-notification-check-failed";
    internal const string SourceId = "honua_ops_findings.notification-check";

    // The check needs the database, so it fails once or twice while a failover runs and then succeeds again.
    internal static readonly TimeSpan OutlastsAFailover = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private OpsNotificationCheckStatus _status = new();

    internal void RecordSuccess(DateTimeOffset at)
    {
        lock (_gate)
        {
            _status = new OpsNotificationCheckStatus { LastSucceededAt = at };
        }
    }

    internal void RecordFailure(DateTimeOffset at, string errorType)
    {
        lock (_gate)
        {
            _status = _status with { FailingSince = _status.FailingSince ?? at, LastErrorType = errorType };
        }
    }

    internal OpsNotificationCheckStatus ReadStatus()
    {
        lock (_gate)
        {
            return _status;
        }
    }

    internal EvidenceSourceEnvelope Evaluate(DateTimeOffset now, List<OpsFinding> findings)
    {
        var status = ReadStatus();
        if (status.FailingSince is { } failingSince && now - failingSince >= OutlastsAFailover)
        {
            var subject = new OpsFindingSubject { WorkloadId = "ops-notification-reminders" };
            var reason = string.IsNullOrWhiteSpace(status.LastErrorType) ? "unexpected error" : status.LastErrorType;
            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleFailed, subject),
                Rule = RuleFailed,
                Severity = OpsFindingSeverity.Warning,
                Title = "Operations notice check is failing",
                Explanation = $"The periodic check that sends operations notices failed ({reason}). Notices and reminders may be delayed until it succeeds again.",
                DetectedAt = failingSince,
                Subject = subject,
                EvidenceRefs = [RuleFailed],
            });
        }

        return EvidencePostureFactory.Complete(
            SourceId,
            EvidencePostureVocabulary.BackendKinds.InProcess,
            "ops-notification-reminders",
            now,
            TimeSpan.FromMinutes(5));
    }
}
