// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.ControlPlane.Remediation;

internal sealed class AutoRemediationCandidateOptions
{
    public const string SectionName = "Observability:AutoRemediationCandidates";

    public bool Enabled { get; set; }

    public bool StuckJobRequeueEnabled { get; set; }

    public bool AlertDispatchBacklogDrainEnabled { get; set; }

    [Range(30, 86400)]
    public int StuckJobStaleSeconds { get; set; } = 300;

    [Range(1, 10)]
    public int StuckJobMaxRequeuesPerJob { get; set; } = 2;

    [Range(1, 100)]
    public int StuckJobMaxActionsPerWindow { get; set; } = 5;

    [Range(60, 86400)]
    public int StuckJobWindowSeconds { get; set; } = 900;

    [Range(1, long.MaxValue)]
    public long AlertDrainMinDeadLetterCount { get; set; } = 1;

    [Range(1, 500)]
    public int AlertDrainMaxBatchSize { get; set; } = 50;

    [Range(30, 3600)]
    public int AlertDrainObservationMaxAgeSeconds { get; set; } = 300;

    [Range(1, 20)]
    public int AlertDrainMaxDrainsPerWindow { get; set; } = 2;

    [Range(60, 86400)]
    public int AlertDrainWindowSeconds { get; set; } = 900;
}

internal sealed record AutoRemediationOutcome
{
    public required bool Acted { get; init; }

    public required string Reason { get; init; }

    public required string TargetId { get; init; }

    public int AttemptNumber { get; init; }

    public int AffectedCount { get; init; }

    public string? AuditCorrelationId { get; init; }

    public static AutoRemediationOutcome Refused(string targetId, string reason)
        => new() { Acted = false, Reason = reason, TargetId = targetId };
}

internal sealed record AutoRemediationBudgetRequest
{
    public required string SnapshotKey { get; init; }

    public required string TargetId { get; init; }

    public required DateTimeOffset Now { get; init; }

    public required TimeSpan Window { get; init; }

    public required int MaxPerTarget { get; init; }

    public required int MaxPerWindow { get; init; }
}

internal sealed record AutoRemediationAuditEntry
{
    public required string Action { get; init; }

    public required string ResourceType { get; init; }

    public required string ResourceId { get; init; }

    public required AuditOutcome Outcome { get; init; }

    public required string CorrelationId { get; init; }

    public required string Details { get; init; }

    public required DateTimeOffset Timestamp { get; init; }
}

internal sealed class AutoRemediationBudgetTracker
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _completedSnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _targetAttempts = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _windowActions = new();

    public string? CheckBudget(AutoRemediationBudgetRequest request)
    {
        lock (_gate)
        {
            PruneWindow(request.Now - request.Window);
            if (_completedSnapshots.Contains(request.SnapshotKey))
            {
                return "already-acted-for-snapshot";
            }

            if (_targetAttempts.GetValueOrDefault(request.TargetId) >= request.MaxPerTarget)
            {
                return "target-retry-limit-reached";
            }

            return _windowActions.Count >= request.MaxPerWindow ? "window-rate-limit-reached" : null;
        }
    }

    public int RecordSuccess(AutoRemediationBudgetRequest request)
    {
        lock (_gate)
        {
            PruneWindow(request.Now - request.Window);
            _completedSnapshots.Add(request.SnapshotKey);
            var attempts = _targetAttempts.GetValueOrDefault(request.TargetId) + 1;
            _targetAttempts[request.TargetId] = attempts;
            _windowActions.Enqueue(request.Now);
            return attempts;
        }
    }

    private void PruneWindow(DateTimeOffset cutoff)
    {
        while (_windowActions.Count > 0 && _windowActions.Peek() <= cutoff)
        {
            _windowActions.Dequeue();
        }
    }
}

internal sealed class AutoRemediationGuard(
    IOptionsMonitor<AutoRemediationCandidateOptions> candidateOptions,
    IOptionsMonitor<OpsAutonomyOptions> autonomyOptions,
    TimeProvider timeProvider)
{
    private const string ActorName = "system:ops-remediation-candidate";

    public IAuditLog? AuditLog { get; init; }

    public AutoRemediationCandidateOptions Options => candidateOptions.CurrentValue;

    public DateTimeOffset UtcNow => timeProvider.GetUtcNow();

    public string? CheckStuckJobRequeueSwitches()
        => candidateOptions.CurrentValue is { Enabled: true, StuckJobRequeueEnabled: true }
            ? CheckAutonomyKillSwitch()
            : "candidate-disabled";

    public string? CheckAlertDrainSwitches()
        => candidateOptions.CurrentValue is { Enabled: true, AlertDispatchBacklogDrainEnabled: true }
            ? CheckAutonomyKillSwitch()
            : "candidate-disabled";

    public Task RecordAuditAsync(AutoRemediationAuditEntry entry, CancellationToken cancellationToken)
    {
        if (AuditLog is null)
        {
            return Task.CompletedTask;
        }

        return AuditLog.RecordAsync(new AuditEvent
        {
            Timestamp = entry.Timestamp,
            EventType = AuditEventType.AdminAction,
            Actor = ActorName,
            ActorType = AuditActorType.System,
            ResourceType = entry.ResourceType,
            ResourceId = entry.ResourceId,
            Action = entry.Action,
            Outcome = entry.Outcome,
            CorrelationId = entry.CorrelationId,
            Details = entry.Details,
        }, cancellationToken);
    }

    public async Task<AutoRemediationOutcome> ExecuteAuditedAsync(
        AutoRemediationExecution execution,
        CancellationToken cancellationToken)
    {
        int affected;
        try
        {
            affected = await execution.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await RecordAuditAsync(execution.BuildAudit(AuditOutcome.Failure, ex.GetType().Name), cancellationToken)
                .ConfigureAwait(false);
            throw;
        }

        var attempt = execution.RecordSuccess();
        await RecordAuditAsync(execution.BuildAudit(AuditOutcome.Success, execution.FormatSuccessDetails(affected, attempt)), cancellationToken)
            .ConfigureAwait(false);
        return new AutoRemediationOutcome
        {
            Acted = true,
            Reason = execution.SuccessReason,
            TargetId = execution.ResourceId,
            AttemptNumber = attempt,
            AffectedCount = affected,
            AuditCorrelationId = execution.CorrelationId,
        };
    }

    private string? CheckAutonomyKillSwitch()
    {
        var autonomy = autonomyOptions.CurrentValue;
        return !autonomy.Enabled || autonomy.KillSwitchEnabled ? "autonomy-kill-switch" : null;
    }
}

internal sealed record AutoRemediationExecution
{
    public required string Action { get; init; }
    public required string ResourceType { get; init; }
    public required string ResourceId { get; init; }
    public required string CorrelationId { get; init; }
    public required string SuccessReason { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public required Func<CancellationToken, Task<int>> RunAsync { get; init; }
    public required Func<int> RecordSuccess { get; init; }
    public required Func<int, int, string> FormatSuccessDetails { get; init; }

    public AutoRemediationAuditEntry BuildAudit(AuditOutcome outcome, string details) => new()
    {
        Action = Action,
        ResourceType = ResourceType,
        ResourceId = ResourceId,
        Outcome = outcome,
        CorrelationId = CorrelationId,
        Details = details,
        Timestamp = Timestamp,
    };
}
