// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Logging;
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

    public bool ResetTargetAttemptsPerWindow { get; init; }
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
    private const int MaxCompletedSnapshots = 4096;
    private static readonly TimeSpan LifetimeRetention = TimeSpan.FromHours(24);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _completedSnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TargetAttemptState> _targetAttempts = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _windowActions = new();

    public string? CheckBudget(AutoRemediationBudgetRequest request)
    {
        lock (_gate)
        {
            Prune(request);
            if (_completedSnapshots.ContainsKey(request.SnapshotKey))
            {
                return "already-acted-for-snapshot";
            }

            if (CountTargetAttempts(request) >= request.MaxPerTarget)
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
            Prune(request);
            TrackCompletedSnapshot(request.SnapshotKey, request.Now);
            return RecordAttemptUnlocked(request);
        }
    }

    public int RecordFailure(AutoRemediationBudgetRequest request)
    {
        lock (_gate)
        {
            Prune(request);
            return RecordAttemptUnlocked(request);
        }
    }

    private int RecordAttemptUnlocked(AutoRemediationBudgetRequest request)
    {
        if (!_targetAttempts.TryGetValue(request.TargetId, out var state))
        {
            state = new TargetAttemptState();
            _targetAttempts[request.TargetId] = state;
        }

        state.Timestamps.Enqueue(request.Now);
        state.LastAttemptAt = request.Now;
        _windowActions.Enqueue(request.Now);
        return state.Timestamps.Count;
    }

    private int CountTargetAttempts(AutoRemediationBudgetRequest request)
        => _targetAttempts.TryGetValue(request.TargetId, out var state) ? state.Timestamps.Count : 0;

    private void TrackCompletedSnapshot(string snapshotKey, DateTimeOffset now)
    {
        if (!_completedSnapshots.ContainsKey(snapshotKey) && _completedSnapshots.Count >= MaxCompletedSnapshots)
        {
            var oldest = _completedSnapshots.MinBy(static pair => pair.Value);
            _completedSnapshots.Remove(oldest.Key);
        }

        _completedSnapshots[snapshotKey] = now;
    }

    private void Prune(AutoRemediationBudgetRequest request)
    {
        var windowCutoff = request.Now - request.Window;
        var retentionCutoff = request.Now - (request.ResetTargetAttemptsPerWindow
            ? request.Window
            : MaxSpan(request.Window, LifetimeRetention));

        while (_windowActions.Count > 0 && _windowActions.Peek() <= windowCutoff)
        {
            _windowActions.Dequeue();
        }

        foreach (var key in _completedSnapshots.Where(pair => pair.Value <= retentionCutoff).Select(static pair => pair.Key).ToArray())
        {
            _completedSnapshots.Remove(key);
        }

        var targetCutoff = request.ResetTargetAttemptsPerWindow ? windowCutoff : retentionCutoff;
        foreach (var (targetId, state) in _targetAttempts.ToArray())
        {
            while (state.Timestamps.Count > 0 && state.Timestamps.Peek() <= targetCutoff)
            {
                state.Timestamps.Dequeue();
            }

            if (state.Timestamps.Count == 0 || state.LastAttemptAt <= retentionCutoff)
            {
                _targetAttempts.Remove(targetId);
            }
        }
    }

    private static TimeSpan MaxSpan(TimeSpan left, TimeSpan right) => left >= right ? left : right;

    private sealed class TargetAttemptState
    {
        public Queue<DateTimeOffset> Timestamps { get; } = new();
        public DateTimeOffset LastAttemptAt { get; set; }
    }
}

internal sealed partial class AutoRemediationGuard(
    IOptionsMonitor<AutoRemediationCandidateOptions> candidateOptions,
    IOptionsMonitor<OpsAutonomyOptions> autonomyOptions,
    TimeProvider timeProvider)
{
    private const string ActorName = "system:ops-remediation-candidate";

    public IAuditLog? AuditLog { get; init; }

    public ILogger? Logger { get; init; }

    public AutoRemediationCandidateOptions Options => candidateOptions.CurrentValue;

    public DateTimeOffset UtcNow => timeProvider.GetUtcNow();

    public string? CheckStuckJobRequeueSwitches()
        => candidateOptions.CurrentValue is { Enabled: true, StuckJobRequeueEnabled: true }
            ? CheckCommonGuards()
            : "candidate-disabled";

    public string? CheckAlertDrainSwitches()
        => candidateOptions.CurrentValue is { Enabled: true, AlertDispatchBacklogDrainEnabled: true }
            ? CheckCommonGuards()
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
            execution.RecordFailure();
            await TryRecordFailureAuditAsync(execution, ex.GetType().Name, cancellationToken).ConfigureAwait(false);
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

    private async Task TryRecordFailureAuditAsync(
        AutoRemediationExecution execution,
        string failureClass,
        CancellationToken cancellationToken)
    {
        try
        {
            await RecordAuditAsync(execution.BuildAudit(AuditOutcome.Failure, failureClass), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception auditEx) when (auditEx is not OutOfMemoryException)
        {
            if (Logger is not null)
            {
                AuditFailureWriteFailed(Logger, execution.Action, auditEx.GetType().Name);
            }
        }
    }

    private string? CheckCommonGuards()
    {
        var autonomy = autonomyOptions.CurrentValue;
        if (!autonomy.Enabled || autonomy.KillSwitchEnabled)
        {
            return "autonomy-kill-switch";
        }

        return AuditLog is null ? "audit-log-unavailable" : null;
    }

    [LoggerMessage(
        EventId = 8434,
        Level = LogLevel.Warning,
        Message = "Could not record failure audit for auto-remediation candidate {Action} ({FailureClass}).")]
    private static partial void AuditFailureWriteFailed(ILogger logger, string action, string failureClass);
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
    public required Func<int> RecordFailure { get; init; }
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
