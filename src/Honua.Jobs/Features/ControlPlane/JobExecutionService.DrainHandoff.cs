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

    private Task HandBackDrainedJobAsync(ExecutionJobRecord running, string workerId)
        => DeploymentRevision is null
            ? TerminateJobAsync(new(running.OperationId, workerId, ExecutionJobStatus.Failed, DrainDeadlineFailureMessage),
                CancellationToken.None)
            : AbandonJobAsync(running, workerId, DrainHandoffReason, CancellationToken.None, forceRequeue: true);

    private string? DrainHandoffRevisionFor(string requeueReason)
        => requeueReason == DrainHandoffReason ? DeploymentRevision : null;

    // A run-to-completion worker is not an ECS service task, so only the serving loop asks for protection.
    private async Task<IAsyncDisposable> HoldScaleInProtectionAsync(JobTimeoutPolicy timeoutPolicy, CancellationToken cancellationToken)
        => scaleInProtection is null || RequeueOnShutdown
            ? EcsTaskScaleInProtection.NoHold.Instance
            : await scaleInProtection.HoldAsync(timeoutPolicy.MaxDuration, cancellationToken).ConfigureAwait(false);

    private bool WasDrainedFromAnotherRevision(ExecutionJobRecord job)
        => job.DrainHandoffRevision is { } drainedFrom
            && !string.Equals(drainedFrom, DeploymentRevision, StringComparison.Ordinal);
}
