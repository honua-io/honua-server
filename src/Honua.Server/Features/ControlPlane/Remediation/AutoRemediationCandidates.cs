// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Features.ControlPlane.Remediation;

internal sealed class StuckJobRequeueRemediationCandidate(
    IJobQueue jobQueue,
    AutoRemediationGuard guard,
    AutoRemediationBudgetTracker? budget = null)
{
    internal const string ActionName = "ops.remediate.stuck_job_requeue";
    private readonly AutoRemediationBudgetTracker _budget = budget ?? new AutoRemediationBudgetTracker();

    public async Task<AutoRemediationOutcome> TryRemediateAsync(
        ExecutionJobRecord? job,
        CancellationToken cancellationToken = default)
    {
        var targetId = job?.OperationId ?? string.Empty;
        var now = guard.UtcNow;
        var options = guard.Options;
        var denial = guard.CheckStuckJobRequeueSwitches() ?? ValidateJob(job, options, now);
        if (denial is not null)
        {
            return AutoRemediationOutcome.Refused(targetId, denial);
        }

        var budgetRequest = BuildBudgetRequest(job!, options, now);
        var budgetDenial = _budget.TryReserve(budgetRequest, out var reservation);
        using (reservation)
        {
            if (budgetDenial is not null)
            {
                return AutoRemediationOutcome.Refused(targetId, budgetDenial);
            }

            return await ExecuteRequeueAsync(job!, budgetRequest, reservation!, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<AutoRemediationOutcome> ExecuteRequeueAsync(
        ExecutionJobRecord job,
        AutoRemediationBudgetRequest budgetRequest,
        AutoRemediationBudgetTracker.AutoRemediationBudgetReservation reservation,
        CancellationToken cancellationToken)
        => guard.ExecuteAuditedAsync(new AutoRemediationExecution
        {
            Action = ActionName,
            ResourceType = "execution-job",
            ResourceId = job.OperationId,
            CorrelationId = $"remediate-job-{Guid.NewGuid():N}",
            SuccessReason = "requeued",
            Timestamp = budgetRequest.Now,
            Reservation = reservation,
            RunAsync = async ct => await jobQueue
                .TryRequeueIfStuckAsync(job.OperationId, job.Version, job.Priority, ct)
                .ConfigureAwait(false) ? 1 : 0,
            FormatSuccessDetails = (_, attempt) => $"Requeued stuck queued job (attempt {attempt}).",
        }, cancellationToken);

    private static AutoRemediationBudgetRequest BuildBudgetRequest(
        ExecutionJobRecord job,
        AutoRemediationCandidateOptions options,
        DateTimeOffset now) => new()
        {
            SnapshotKey = $"{job.OperationId}:v{job.Version}",
            TargetId = job.OperationId,
            Now = now,
            Window = TimeSpan.FromSeconds(options.StuckJobWindowSeconds),
            MaxPerTarget = options.StuckJobMaxRequeuesPerJob,
            MaxPerWindow = options.StuckJobMaxActionsPerWindow,
            ResetTargetAttemptsPerWindow = false,
        };

    private static string? ValidateJob(ExecutionJobRecord? job, AutoRemediationCandidateOptions options, DateTimeOffset now)
    {
        if (job is null || string.IsNullOrWhiteSpace(job.OperationId))
        {
            return "missing-job";
        }

        if (job.Status != ExecutionJobStatus.Queued)
        {
            return "status-not-queued";
        }

        if (job.ClaimedBy is not null)
        {
            return "job-already-claimed";
        }

        if (job.CancellationRequestedAt is not null)
        {
            return "cancellation-requested";
        }

        if (job.NextRetryAt is { } nextRetry && nextRetry > now)
        {
            return "retry-backoff-active";
        }

        if (job.RetryPolicy is { } retryPolicy && !retryPolicy.ShouldRetry(job.AttemptCount))
        {
            return "retry-attempts-exhausted";
        }

        if (!string.IsNullOrEmpty(job.ProviderOperationId))
        {
            return "provider-operation-exists";
        }

        if (!string.Equals(job.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal))
        {
            return "unsupported-backend";
        }

        return now - job.UpdatedAt < TimeSpan.FromSeconds(options.StuckJobStaleSeconds) ? "not-stale" : null;
    }
}

internal sealed class AlertDispatchBacklogDrainRemediationCandidate(
    IAlertDispatchHealth alertHealth,
    IAlertDispatchStore dispatchStore,
    AutoRemediationGuard guard,
    AutoRemediationBudgetTracker? budget = null)
{
    internal const string ActionName = "ops.remediate.alert_dispatch_drain";
    private const string TargetId = "alert-dispatch-dead-letters";
    private readonly AutoRemediationBudgetTracker _budget = budget ?? new AutoRemediationBudgetTracker();

    public async Task<AutoRemediationOutcome> TryRemediateAsync(CancellationToken cancellationToken = default)
    {
        var now = guard.UtcNow;
        var options = guard.Options;
        var denial = guard.CheckAlertDrainSwitches() ?? ValidateAlertState(alertHealth, options, now);
        if (denial is not null)
        {
            return AutoRemediationOutcome.Refused(TargetId, denial);
        }

        var observation = alertHealth.LastObservation!;
        var budgetRequest = BuildBudgetRequest(observation, options, now);
        var budgetDenial = _budget.TryReserve(budgetRequest, out var reservation);
        using (reservation)
        {
            if (budgetDenial is not null)
            {
                return AutoRemediationOutcome.Refused(TargetId, budgetDenial);
            }

            var batchSize = (int)Math.Clamp(observation.Backlog.DeadLetteredCount, 1, Math.Clamp(options.AlertDrainMaxBatchSize, 1, 500));
            return await ExecuteDrainAsync(batchSize, budgetRequest, reservation!, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<AutoRemediationOutcome> ExecuteDrainAsync(
        int batchSize,
        AutoRemediationBudgetRequest budgetRequest,
        AutoRemediationBudgetTracker.AutoRemediationBudgetReservation reservation,
        CancellationToken cancellationToken)
        => guard.ExecuteAuditedAsync(new AutoRemediationExecution
        {
            Action = ActionName,
            ResourceType = "alert-dispatch",
            ResourceId = TargetId,
            CorrelationId = $"remediate-alerts-{Guid.NewGuid():N}",
            SuccessReason = "drained",
            Timestamp = budgetRequest.Now,
            Reservation = reservation,
            RunAsync = ct => dispatchStore.RedriveUnpausedDeadLettersAsync(budgetRequest.Now, batchSize, ct),
            FormatSuccessDetails = (redriven, _) => $"Redrove {redriven} dead-lettered alert dispatch row(s).",
        }, cancellationToken);

    private static AutoRemediationBudgetRequest BuildBudgetRequest(
        AlertDispatchObservation observation,
        AutoRemediationCandidateOptions options,
        DateTimeOffset now) => new()
        {
            SnapshotKey = $"{observation.ObservedAt!.Value:O}:{observation.Backlog.DeadLetteredCount}:{observation.Backlog.PendingCount}",
            TargetId = TargetId,
            Now = now,
            Window = TimeSpan.FromSeconds(options.AlertDrainWindowSeconds),
            MaxPerTarget = options.AlertDrainMaxDrainsPerWindow,
            MaxPerWindow = options.AlertDrainMaxDrainsPerWindow,
            ResetTargetAttemptsPerWindow = true,
        };

    private static string? ValidateAlertState(
        IAlertDispatchHealth alertHealth,
        AutoRemediationCandidateOptions options,
        DateTimeOffset now)
    {
        if (!alertHealth.IsDispatcherEnabled)
        {
            return "dispatcher-disabled";
        }

        if (!alertHealth.IsDispatcherRunning)
        {
            return "dispatcher-not-running";
        }

        if (alertHealth.IsStoragePollFailing)
        {
            return "storage-poll-failing";
        }

        var observation = alertHealth.LastObservation;
        if (observation?.ObservedAt is not { } observedAt)
        {
            return "observation-unavailable";
        }

        if (now - observedAt > TimeSpan.FromSeconds(options.AlertDrainObservationMaxAgeSeconds))
        {
            return "observation-stale";
        }

        var backlog = observation.Backlog;
        if (backlog.DeadLetteredCount < options.AlertDrainMinDeadLetterCount)
        {
            return "below-dead-letter-threshold";
        }

        var affectedChannels = backlog.Channels.Where(static c => c.DeadLetteredCount > 0).ToArray();
        if (affectedChannels.Length == 0)
        {
            return "channel-state-unknown";
        }

        return affectedChannels.Any(static c => c.IsPaused)
            ? "affected-channel-paused"
            : null;
    }
}
