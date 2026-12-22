// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane.Executors;

internal sealed class StuckJobAutonomousOperationConvergence(
    IExecutionJobStore jobStore,
    IOptionsMonitor<OpsFindingsOptions> options,
    TimeProvider timeProvider) : IAutonomousOperationConvergence
{
    public bool CanHandle(OperationGatewayRequest request)
        => request.Kind == OperationClass.AdminConfigChange
            && string.Equals(ResolveAction(request), OpsActionNames.RequeueStuckJob, StringComparison.Ordinal);

    public bool SupportsCompensation(OperationGatewayRequest request) => false;

    public async Task<AutonomousVerificationResult> VerifyAsync(
        OperationGatewayRequest request,
        string? executionOperationId,
        CancellationToken cancellationToken = default)
    {
        if (!CanHandle(request))
        {
            return new AutonomousVerificationResult(
                AutonomousVerificationState.Indeterminate,
                "The stuck-job verifier does not own this action.");
        }

        var operationId = ResolveOperationId(request);
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return new AutonomousVerificationResult(
                AutonomousVerificationState.Indeterminate,
                "The stuck-job requeue payload did not specify an operation id.");
        }

        var (job, failure) = await ReadJobAsync(operationId, cancellationToken).ConfigureAwait(false);
        return failure ?? EvaluateJobState(job!, timeProvider.GetUtcNow(), options.CurrentValue);
    }

    private async Task<(ExecutionJobRecord? Job, AutonomousVerificationResult? Failure)> ReadJobAsync(
        string operationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var job = await jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            return job is null
                ? (null, new AutonomousVerificationResult(
                    AutonomousVerificationState.Indeterminate,
                    $"Execution job '{operationId}' could not be found during verification."))
                : (job, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, new AutonomousVerificationResult(
                AutonomousVerificationState.Indeterminate,
                $"Execution job observation could not complete ({ex.GetType().Name})."));
        }
    }

    public Task<AutonomousCompensationResult> CompensateAsync(
        OperationGatewayRequest request,
        string? executionOperationId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(
            new AutonomousCompensationResult(
                AutonomousCompensationState.NotSupported,
                "Stuck-job requeue cannot be safely compensated because the requeued attempt may already be claimed or executing."));

    private static AutonomousVerificationResult EvaluateJobState(
        ExecutionJobRecord job,
        DateTimeOffset now,
        OpsFindingsOptions currentOptions)
    {
        var operationId = job.OperationId;
        if (job.Status == ExecutionJobStatus.Queued)
        {
            return job.ClaimedBy is null && !job.CancellationRequestedAt.HasValue
                ? new AutonomousVerificationResult(
                    AutonomousVerificationState.Converged,
                    $"Execution job '{operationId}' is cleanly queued for attempt {(job.AttemptCount + 1).ToString(CultureInfo.InvariantCulture)}.")
                : new AutonomousVerificationResult(
                    AutonomousVerificationState.Indeterminate,
                    $"Execution job '{operationId}' is queued in an ambiguous state.");
        }

        if (job.Status == ExecutionJobStatus.Succeeded)
        {
            return new AutonomousVerificationResult(
                AutonomousVerificationState.Converged,
                $"Execution job '{operationId}' succeeded after requeue.");
        }

        if (job.Status is ExecutionJobStatus.Failed or ExecutionJobStatus.Cancelled)
        {
            return new AutonomousVerificationResult(
                AutonomousVerificationState.Failed,
                $"Execution job '{operationId}' entered terminal status {job.Status}.");
        }

        return EvaluateActiveJobHeartbeat(job, now, currentOptions);
    }

    private static AutonomousVerificationResult EvaluateActiveJobHeartbeat(
        ExecutionJobRecord job,
        DateTimeOffset now,
        OpsFindingsOptions currentOptions)
    {
        var lastHeartbeat = job.LastHeartbeatAt ?? job.ClaimedAt;
        if (!lastHeartbeat.HasValue)
        {
            return new AutonomousVerificationResult(
                AutonomousVerificationState.Indeterminate,
                $"Execution job '{job.OperationId}' is active without claim or heartbeat timestamps.");
        }

        var grace = TimeSpan.FromMinutes(Math.Max(1, currentOptions.StuckJobGraceMinutes));
        var threshold = (job.HeartbeatPolicy ?? JobHeartbeatPolicy.Default).Timeout + grace;
        return now - lastHeartbeat.Value < threshold
            ? new AutonomousVerificationResult(
                AutonomousVerificationState.Converged,
                $"Execution job '{job.OperationId}' is active with a fresh heartbeat.")
            : new AutonomousVerificationResult(
                AutonomousVerificationState.Failed,
                $"Execution job '{job.OperationId}' remained stuck with an expired heartbeat.");
    }

    private static string? ResolveAction(OperationGatewayRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.ActionDiscriminator))
        {
            return request.ActionDiscriminator;
        }

        try
        {
            return OpsActionRequest.Parse(request.ExecutionPayload).Name;
        }
        catch (OpsActionException)
        {
            return null;
        }
    }

    private static string? ResolveOperationId(OperationGatewayRequest request)
    {
        try
        {
            var parsed = OpsActionRequest.Parse(request.ExecutionPayload);
            if (!string.IsNullOrWhiteSpace(parsed.OperationId)
                && !string.IsNullOrWhiteSpace(parsed.Target)
                && !string.Equals(parsed.OperationId, parsed.Target, StringComparison.Ordinal))
            {
                return null;
            }

            return !string.IsNullOrWhiteSpace(parsed.OperationId) ? parsed.OperationId : parsed.Target;
        }
        catch (OpsActionException)
        {
            return null;
        }
    }
}
