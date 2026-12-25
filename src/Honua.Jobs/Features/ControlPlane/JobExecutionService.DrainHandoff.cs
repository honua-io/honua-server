// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.ServiceDefaults;

namespace Honua.ControlPlane;

// A planned drain whose deadline expires (autoscaling scale-in, a health-check replacement, a Fargate retirement
// or a deploy) hands the attempt back as Queued, stamped with this worker's deployment revision. A worker on the
// same revision runs it again; a worker on another revision fails it once, because a deploy must not re-execute
// work on the replacement image. A worker that cannot name its revision fails the attempt at the drain.
internal sealed partial class JobExecutionService
{
    private const string DrainHandoffReason = "Worker drain deadline expired; handed back to the same deployment revision.";

    internal string? DeploymentRevision { get; set; } = HonuaDeploymentIdentity.Revision;

    internal ITaskDeploymentProbe? DeploymentProbe
    {
        set => _deployment.Probe = value;
    }

    // The replacement deployment's tasks take the queue; a job claimed here would only hold back the update.
    private async Task<bool> IsSupersededAsync(CancellationToken cancellationToken)
        => await _deployment.ReadAsync(cancellationToken).ConfigureAwait(false) is TaskDeploymentState.Superseded;

    private Task HandBackDrainedJobAsync(ExecutionJobRecord running, string workerId)
        => DeploymentRevision is null
            ? TerminateJobAsync(new(running.OperationId, workerId, ExecutionJobStatus.Failed, DrainDeadlineFailureMessage),
                CancellationToken.None)
            : AbandonJobAsync(running, workerId, DrainHandoffReason, CancellationToken.None, forceRequeue: true);

    private string? DrainHandoffRevisionFor(string requeueReason)
        => requeueReason == DrainHandoffReason ? DeploymentRevision : null;

    // A drain hand-back is an infrastructure event, not a failed attempt: the rerun gets its own attempt so the
    // retry budget, including outcome recovery's, is not spent by the hand-back.
    private JobRetryPolicy? RetryPolicyAfterRequeue(ExecutionJobRecord job, string requeueReason)
    {
        if (DrainHandoffRevisionFor(requeueReason) is null)
        {
            return job.RetryPolicy;
        }

        var policy = job.RetryPolicy ?? JobRetryPolicy.Default;
        return policy with { MaxAttempts = Math.Max(policy.MaxAttempts, job.AttemptCount + 1) };
    }

    // A run-to-completion worker is not an ECS service task, so only the serving loop asks for protection.
    private async Task<IAsyncDisposable> HoldScaleInProtectionAsync(JobTimeoutPolicy timeoutPolicy)
        => RequeueOnShutdown
            ? EcsTaskScaleInProtection.NoHold.Instance
            : await _scaleInProtection.HoldAsync(timeoutPolicy.MaxDuration).ConfigureAwait(false);

    // The stamp stays on the record through pre-dispatch recovery and partition-lease contention, so a
    // requeue before the executor starts still hands the attempt back to the same revision. A durable
    // cancellation that arrived since the Running transition is left for the abandon path to honour.
    private async Task<ExecutionJobRecord?> StartDrainedHandoffAsync(
        string operationId, string workerId, CancellationToken cancellationToken)
    {
        var current = await jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (current is null || IsTerminalOrNotOwnedBy(current, workerId) || current.CancellationRequestedAt.HasValue)
        {
            return null;
        }

        var started = current with { DrainHandoffRevision = null };
        return await jobStore.TrySetAsync(started, cancellationToken: cancellationToken).ConfigureAwait(false)
            ? started
            : null;
    }

    private bool WasDrainedFromAnotherRevision(ExecutionJobRecord job)
        => job.DrainHandoffRevision is { } drainedFrom
            && !string.Equals(drainedFrom, DeploymentRevision, StringComparison.Ordinal);
}
