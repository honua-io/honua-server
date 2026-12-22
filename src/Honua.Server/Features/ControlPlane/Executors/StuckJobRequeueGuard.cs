// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane.Executors;

internal readonly record struct StuckJobRequeuePolicy(TimeSpan GracePeriod, int MaxRequeueAttempts);

internal readonly record struct StuckJobRequeueDecision(
    bool IsEligible,
    bool IsStuck,
    string Reason,
    TimeSpan RetryDelay,
    int MaxAttempts)
{
    public static StuckJobRequeueDecision NotStuck(string reason)
        => new(false, false, reason, TimeSpan.Zero, 0);

    public static StuckJobRequeueDecision Refused(string reason)
        => new(false, true, reason, TimeSpan.Zero, 0);

    public static StuckJobRequeueDecision Eligible(TimeSpan retryDelay, int maxAttempts)
        => new(true, true, "eligible", retryDelay, maxAttempts);
}

internal static class StuckJobRequeueGuard
{
    public static StuckJobRequeueDecision Evaluate(
        ExecutionJobRecord? job,
        DateTimeOffset now,
        StuckJobRequeuePolicy policy)
    {
        if (job is null)
        {
            return StuckJobRequeueDecision.NotStuck("job-not-found");
        }

        if (job.Status is not (ExecutionJobStatus.Provisioning or ExecutionJobStatus.Running))
        {
            return StuckJobRequeueDecision.NotStuck("job-not-active");
        }

        if (string.IsNullOrWhiteSpace(job.ClaimedBy) || !job.ClaimedAt.HasValue)
        {
            return StuckJobRequeueDecision.Refused("missing-claim-metadata");
        }

        var lastHeartbeat = job.LastHeartbeatAt ?? job.ClaimedAt.Value;
        var heartbeatTimeout = (job.HeartbeatPolicy ?? JobHeartbeatPolicy.Default).Timeout;
        var grace = policy.GracePeriod > TimeSpan.Zero ? policy.GracePeriod : TimeSpan.Zero;
        if (now - lastHeartbeat < heartbeatTimeout + grace)
        {
            return StuckJobRequeueDecision.NotStuck("heartbeat-not-stuck");
        }

        var unsafeReason = CheckUnsafeState(job, now, policy.MaxRequeueAttempts);
        if (unsafeReason is not null)
        {
            return StuckJobRequeueDecision.Refused(unsafeReason);
        }

        var retryPolicy = job.RetryPolicy ?? JobRetryPolicy.Default;
        var delay = retryPolicy.ComputeDelay(job.AttemptCount + 1);
        return StuckJobRequeueDecision.Eligible(delay, Math.Min(retryPolicy.MaxAttempts, policy.MaxRequeueAttempts));
    }

    public static ExecutionJobRecord BuildRequeuedRecord(
        ExecutionJobRecord job,
        DateTimeOffset now,
        StuckJobRequeueDecision decision)
        => job with
        {
            Status = ExecutionJobStatus.Queued,
            ClaimedBy = null,
            ClaimedAt = null,
            LastHeartbeatAt = null,
            UpdatedAt = now,
            CurrentPhase = $"Requeued after stuck heartbeat (attempt {job.AttemptCount + 1}/{decision.MaxAttempts})",
            PercentComplete = null,
            ErrorMessage = null,
            ProviderOperationId = null,
            CompletedAt = null,
            ArtifactReferences = job.CommittedEffectReferences,
            NextRetryAt = decision.RetryDelay > TimeSpan.Zero ? now.Add(decision.RetryDelay) : null,
        };

    private static string? CheckUnsafeState(ExecutionJobRecord job, DateTimeOffset now, int maxRequeueAttempts)
    {
        if (ExecutionJobCancellationHelper.RequiresCommitRecovery(job))
        {
            return "commit-recovery-required";
        }

        if (job.CancellationRequestedAt.HasValue)
        {
            return "cancellation-requested";
        }

        if (JobReconciliationService.IsProviderOwned(job))
        {
            return "provider-owned";
        }

        if ((job.TimeoutPolicy ?? JobTimeoutPolicy.Default).IsExpired(job.ClaimedAt!.Value, now))
        {
            return "timeout-expired";
        }

        var retryPolicy = job.RetryPolicy ?? JobRetryPolicy.Default;
        if (!retryPolicy.ShouldRetry(job.AttemptCount))
        {
            return "retry-budget-exhausted";
        }

        return job.AttemptCount >= maxRequeueAttempts ? "requeue-limit-reached" : null;
    }
}
