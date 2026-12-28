// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Shared.Services;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Infrastructure;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.ControlPlane;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

internal sealed partial class GeoprocessingJobService
{
    public Task CancelJobAsync(
        string jobId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
        => CancelJobCoreAsync(jobId, principal, requireApproval: true, cancellationToken: cancellationToken);

    public Task CancelAbandonedJobAsync(
        string jobId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
        => CancelJobCoreAsync(jobId, principal, requireApproval: false, cancellationToken: cancellationToken);

    private async Task CancelJobCoreAsync(
        string jobId,
        ClaimsPrincipal principal,
        bool requireApproval,
        string? gpServiceId = null,
        string? gpTaskName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            throw new GeoprocessingValidationException("Job identifier is required.");
        }

        var gpJob = gpServiceId is null ? null
            : await GetGPServerJobAsync(jobId, gpServiceId, gpTaskName, principal, cancellationToken).ConfigureAwait(false);
        var hasGPGrant = gpJob is not null && HasGPServerJobGrant(gpJob, gpServiceId!, gpTaskName, principal);
        if (!hasGPGrant)
        {
            await _authorizer.EnsureAuthorizedAsync(
                principal, OperatorResourceType.Job, OperatorOperation.Execute, cancellationToken).ConfigureAwait(false);
        }

        var jobStore = RequireJobStore();
        var job = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job == null)
        {
            GeoprocessingServiceLog.JobNotFound(_logger, jobId);
            throw new GeoprocessingNotFoundException($"Job '{jobId}' not found.");
        }

        EnsureJobOwnership(job, principal);
        if (hasGPGrant && !HasGPServerJobGrant(job, gpServiceId!, gpTaskName, principal))
        {
            throw new GeoprocessingNotFoundException($"Job '{jobId}' no longer matches its authorized GPServer binding.");
        }


        if (job.Status == ExecutionJobStatus.Cancelled)
        {
            await _dispatcher.TryRemoveFromQueueAsync(jobId, cancellationToken).ConfigureAwait(false);

            var staleProgress = await _progressStore.GetProgressAsync<GeoprocessingProgress>(
                jobId, cancellationToken).ConfigureAwait(false);
            if (staleProgress != null && staleProgress.Status != OperationStatus.Cancelled)
            {
                var reconciledProgress = staleProgress.WithCancellation(DateTimeOffset.UtcNow, "Cancelled");
                await _progressStore.SetProgressAsync(
                    jobId, reconciledProgress, ProgressRetention, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (job.Status.IsTerminal())
        {
            await ExecutionJobSubmissionHelper.BridgeTerminalSubmissionProgressAsync(
                _progressStore, job, ProgressRetention, cancellationToken: cancellationToken).ConfigureAwait(false);
            GeoprocessingServiceLog.CancelRejectedTerminal(_logger, jobId, job.Status.ToString());
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{jobId}' is in terminal state '{job.Status}' and cannot be cancelled.");
        }

        // Interactive cancellation is destructive and requires approval. Cleanup of a
        // job abandoned by this same principal's bounded synchronous request is a
        // server-owned lifecycle action; authorization and ownership were still enforced
        // above, but requiring a new interactive approval would make cleanup impossible.
        if (requireApproval)
        {
            var approval = _authorizer.EvaluateApproval(
                principal,
                new OperatorAuthorizationRequest
                {
                    ResourceType = OperatorResourceType.Job,
                    Operation = OperatorOperation.Execute,
                    IsDestructive = true
                });

            if (approval.IsRequired)
            {
                GeoprocessingServiceLog.CancelRejectedApprovalRequired(_logger, approval.PolicyRef ?? "unknown");
                throw new GeoprocessingApprovalRequiredException(
                    approval.PolicyRef ?? "unknown",
                    "Job cancellation requires approval.");
            }
        }

        var workerOwnsTerminalState = _cancellationNotifiers.CancelAny(jobId);

        if (workerOwnsTerminalState)
        {
            GeoprocessingServiceLog.JobCancellationDelegated(_logger, jobId);
            return;
        }

        var latest = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (latest == null)
        {
            GeoprocessingServiceLog.JobNotFound(_logger, jobId);
            throw new GeoprocessingNotFoundException(
                $"Job '{jobId}' was not found on re-read and could not be cancelled.");
        }

        if (!latest.Status.IsTerminal())
        {
            var backendResult = await _dispatcher.TryCancelViaBackendAsync(latest, jobStore, cancellationToken).ConfigureAwait(false);
            switch (backendResult.Outcome)
            {
                case RemoteCancelOutcome.Delegated:
                    GeoprocessingServiceLog.JobCancellationDelegated(_logger, jobId);
                    return;
                case RemoteCancelOutcome.TerminalConflict:
                    var terminalStatus = backendResult.TerminalStatus ?? latest.Status;
                    GeoprocessingServiceLog.CancelRejectedTerminal(_logger, jobId, terminalStatus.ToString());
                    throw new GeoprocessingPreconditionFailedException(
                        $"Job '{jobId}' reached terminal state '{terminalStatus}' before cancellation could be applied.");
                case RemoteCancelOutcome.Missing:
                    GeoprocessingServiceLog.JobNotFound(_logger, jobId);
                    throw new GeoprocessingNotFoundException(
                        $"Job '{jobId}' was deleted during cancellation.");
                case RemoteCancelOutcome.Unconfirmed:
                    GeoprocessingServiceLog.RemoteCancelCasExhausted(_logger, jobId);
                    throw new GeoprocessingCancellationUnconfirmedException(
                        $"Job '{jobId}' remote cancellation could not be confirmed after retries.");
                case RemoteCancelOutcome.Unsupported:
                    GeoprocessingServiceLog.RemoteCancelUnavailable(_logger, jobId, latest.Spec.Backend);
                    throw new GeoprocessingCancellationUnsupportedException(
                        $"Job '{jobId}' runs on backend '{latest.Spec.Backend}' which does not support cancellation.");
                case RemoteCancelOutcome.BackendNotFound:
                    GeoprocessingServiceLog.RemoteCancelUnavailable(_logger, jobId, latest.Spec.Backend);
                    throw new GeoprocessingCancellationUnsupportedException(
                        $"Job '{jobId}' runs on backend '{latest.Spec.Backend}' which is not registered.");
                case RemoteCancelOutcome.NotRemote:
                    break;
            }
        }

        if (latest.Status.IsTerminal())
        {
            if (latest.Status == ExecutionJobStatus.Cancelled)
            {
                await _dispatcher.TryRemoveFromQueueAsync(jobId, cancellationToken).ConfigureAwait(false);

                var staleProgress = await _progressStore.GetProgressAsync<GeoprocessingProgress>(
                    jobId, cancellationToken).ConfigureAwait(false);
                if (staleProgress != null && staleProgress.Status != OperationStatus.Cancelled)
                {
                    var reconciledProgress = staleProgress.WithCancellation(DateTimeOffset.UtcNow, "Cancelled");
                    await _progressStore.SetProgressAsync(
                        jobId, reconciledProgress, ProgressRetention, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            await ExecutionJobSubmissionHelper.BridgeTerminalSubmissionProgressAsync(
                _progressStore, latest, ProgressRetention, cancellationToken: cancellationToken).ConfigureAwait(false);
            GeoprocessingServiceLog.CancelRejectedTerminal(_logger, jobId, latest.Status.ToString());
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{jobId}' is in terminal state '{latest.Status}' and cannot be cancelled.");
        }

        var cancelOutcome = await ExecutionJobCancellationHelper.TryApplyAsync(
            jobStore,
            jobId,
            latest,
            "Cancelled",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        switch (cancelOutcome.State)
        {
            case ExecutionJobCancellationState.CancellationRequested:
                GeoprocessingServiceLog.JobCancellationDelegated(_logger, jobId);
                return;
            case ExecutionJobCancellationState.TerminalConflict:
                await ExecutionJobSubmissionHelper.BridgeTerminalSubmissionProgressAsync(
                    _progressStore, cancelOutcome.Job!, ProgressRetention, cancellationToken: cancellationToken).ConfigureAwait(false);
                GeoprocessingServiceLog.CancelRejectedTerminal(_logger, jobId, cancelOutcome.Job!.Status.ToString());
                throw new GeoprocessingPreconditionFailedException(
                    $"Job '{jobId}' reached terminal state '{cancelOutcome.Job.Status}' before cancellation could be applied.");
            case ExecutionJobCancellationState.Missing:
                GeoprocessingServiceLog.JobNotFound(_logger, jobId);
                throw new GeoprocessingNotFoundException(
                    $"Job '{jobId}' was deleted during cancellation.");
            case ExecutionJobCancellationState.Unconfirmed:
                throw new GeoprocessingCancellationUnconfirmedException(
                    $"Job '{jobId}' cancellation could not be confirmed after retries.");
            case ExecutionJobCancellationState.Cancelled:
                break;
            default:
                throw new InvalidOperationException($"Unexpected durable cancellation outcome '{cancelOutcome.State}'.");
        }

        var now = DateTimeOffset.UtcNow;

        await _dispatcher.TryRemoveFromQueueAsync(jobId, cancellationToken).ConfigureAwait(false);

        var progress = await _progressStore.GetProgressAsync<GeoprocessingProgress>(
            jobId, cancellationToken).ConfigureAwait(false);
        if (progress != null)
        {
            var cancelledProgress = progress.WithCancellation(now, "Cancelled");
            await _progressStore.SetProgressAsync(
                jobId, cancelledProgress, ProgressRetention, cancellationToken).ConfigureAwait(false);
        }

        GeoprocessingServiceLog.JobCancelled(_logger, jobId);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    // A job the caller does not own is reported as not found so probing cannot confirm the identifier exists.
    private void EnsureJobOwnership(ExecutionJobRecord job, ClaimsPrincipal principal)
    {
        if (IsJobReadable(job, principal))
        {
            return;
        }

        GeoprocessingServiceLog.JobOwnershipDenied(_logger, job.OperationId);
        throw new GeoprocessingNotFoundException($"Job '{job.OperationId}' not found.");
    }

    private static string? ResolvePrincipalId(ClaimsPrincipal principal)
        => JobOwnershipSecurity.ResolveOwner(principal);

    private async Task EnsureApprovedAsync(
        ClaimsPrincipal principal,
        AnalysisPlan plan,
        string? idempotencyKey,
        IReadOnlyDictionary<string, string>? protocolMetadata,
        bool isCustomCode,
        JobSecurityContext submitterSecurityContext,
        IProcessCatalog processCatalog,
        GPServerExecutionContext? gpExecution,
        CancellationToken cancellationToken)
    {
        var approvalGatedProcessId = ProcessDestructiveClassifier.FindFirstApprovalGatedProcessId(
            plan,
            processCatalog);
        if (approvalGatedProcessId != null)
        {
            GeoprocessingServiceLog.DestructivePlanDetected(_logger, plan.PlanId ?? "", approvalGatedProcessId);
        }

        var approval = AgentPrincipal.IsAgent(principal)
            ? ApprovalRequirement.Required(AgentPlanExecutionPolicyRef, "agent-change-requires-human-approval")
            : _authorizer.EvaluateApproval(
                principal,
                new OperatorAuthorizationRequest
                {
                    ResourceType = OperatorResourceType.Process,
                    Operation = OperatorOperation.Execute,
                    IsDestructive = approvalGatedProcessId != null
                });

        if (!approval.IsRequired)
        {
            return;
        }

        var policyRef = approval.PolicyRef ?? "unknown";
        GeoprocessingServiceLog.SubmitRejectedApprovalRequired(_logger, policyRef);

        if (gpExecution?.IsGranted(principal) == true)
        {
            // A permission snapshot is not a live API-key grant. Do not park a proposal
            // that cannot safely revalidate this scoped authority when approved later.
            throw new GeoprocessingApprovalRequiredException(policyRef,
                "Scoped GPServer execution grants do not support deferred approval. "
                + "Use an operator-authorized approval workflow; no proposal or job was created.");
        }

        // Park the gated plan on the approval lane. The dispatcher owns the durable
        // proposal/gateway surface (ADR-0064): when it is available and the
        // submission is not custom code it persists an AwaitingApproval proposal so the
        // plan is resumable via honua://proposals/{id}, then throws carrying the proposal
        // id; otherwise (custom code, or no gateway on lightweight hosts) it
        // hard-fails without a proposal id. This call always throws.
        await _dispatcher.CreateApprovalProposalOrThrowAsync(
                policyRef,
                plan,
                idempotencyKey,
                submitterSecurityContext.PrincipalId,
                protocolMetadata,
                isCustomCode,
                approvalGatedProcessId,
                submitterSecurityContext,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ExecutionJobRecord> ResumeApprovedJobAsync(
        GeoprocessExecutionPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(payload.Plan);

        // The approval gate was satisfied when the proposal was created; re-run the
        // submission with only that gate bypassed, attributing the job to the original
        // submitter recorded in the payload. A synthetic principal carrying
        // only the submitter identity preserves job ownership and partition-scoped
        // admission without re-deriving the submitter's roles. The baseline execute and
        // resource gates (mutating tier, per-layer read) are NOT bypassed —
        // SubmitJobCoreAsync re-runs them against the payload's revalidated submitter
        // snapshot, so a grant revoked while the proposal waited denies the resume.
        ApprovedProcessDefaults.Verify(payload.Plan, _processCatalog, payload.Metadata);
        var principal = BuildResumePrincipal(payload.RequestedBy);
        return await SubmitJobCoreAsync(
                payload.Plan,
                payload.IdempotencyKey,
                principal,
                payload.Metadata,
                resumingApproved: true,
                // Restore the ORIGINAL submitter's row/field security identity from the
                // proposal. The reconstructed resume principal carries only the
                // submitter's name, so re-capturing from it would pin an empty role set,
                // match zero RLS policies, and hand back an UNRESTRICTED read. Marked
                // inherited so a proposal persisted before the snapshot existed is REFUSED
                // rather than silently recaptured from that name-only principal.
                // A snapshot whose seal does not verify for this proposal is treated as missing.
                submitterSecurityContext: _dispatcher.VerifiedProposalSubmitter(payload),
                inheritsSubmitterSecurityContext: true,
                processCatalog: _processCatalog,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static ClaimsPrincipal BuildResumePrincipal(string? requestedBy)
    {
        var claims = new List<Claim>();
        if (!string.IsNullOrWhiteSpace(requestedBy))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, requestedBy));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "GeoprocessingApprovalResume"));
    }
}
