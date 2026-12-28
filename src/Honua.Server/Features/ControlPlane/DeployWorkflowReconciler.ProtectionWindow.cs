// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler
{
    // Old-revision retention is clamped so the recovery window is always bounded.
    internal const string ProtectionObservationWindowSecondsParameterKey = "deployment.protection.observation_window_seconds";

    internal const string TelemetryEvidencePendingReasonCode = "telemetry-evidence-pending";

    private static readonly TimeSpan DefaultProtectionObservationWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaximumProtectionObservationWindow = TimeSpan.FromHours(24);

    internal static WorkflowOperationRecord BeginPostActivationObservationIfPromoted(WorkflowOperationRecord promoted)
    {
        var deploy = promoted.Deploy;
        if (promoted.Status != WorkflowOperationStatus.Succeeded || deploy == null || deploy.Protection != null)
        {
            return promoted;
        }

        var now = DateTimeOffset.UtcNow;
        var window = ResolveProtectionObservationWindow(deploy);
        var previousRevision = string.IsNullOrWhiteSpace(deploy.CurrentRevision) ? deploy.DesiredRevision : deploy.CurrentRevision;
        var policyDigest = ComputePolicyDigest(deploy);
        var protection = new DeployProtectionState
        {
            PreviousRevision = previousRevision,
            CandidateRevision = deploy.DesiredRevision,
            FirstExposureAt = now,
            ObservationDeadline = now + window,
            PolicyDigest = policyDigest,
            ApprovalScope = promoted.Audit.ApprovalPolicyRef,
            Phase = DeployProtectionPhase.Observing,
            // Seal the recovery grant at the moment of exposure. Everything a
            // fenced rollback has to quote is fixed here and never re-derived from the request.
            GrantId = ComputeRecoveryGrantId(promoted.OperationId, deploy.TargetId, previousRevision, deploy.DesiredRevision, policyDigest, now),
            Actor = promoted.Audit.RequestedBy,
            TenantId = promoted.Audit.TenantId,
            PermittedCompensation = DeployRecoveryCompensations.RestorePreviousRevision
        };

        return promoted with
        {
            Status = WorkflowOperationStatus.Reconciling,
            UpdatedAt = now,
            CompletedAt = null,
            CurrentPhase = $"Candidate '{deploy.DesiredRevision}' activated; observing for {DescribeDuration(window)} before the deploy is fully committed.",
            Deploy = deploy with
            {
                Protection = protection,
                TrafficExposedAt = deploy.TrafficExposedAt ?? now
            }
        };
    }

    private async Task<WorkflowOperationRecord> ApplyPostActivationProtectionWindowCoreAsync(
        WorkflowOperationRecord current,
        IDeployBackend backend,
        CancellationToken cancellationToken)
    {
        var deploy = current.Deploy;
        var protection = deploy?.Protection;
        if (deploy == null ||
            protection == null ||
            protection.Phase != DeployProtectionPhase.Observing ||
            current.Status != WorkflowOperationStatus.Reconciling)
        {
            return current;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < protection.ObservationDeadline)
        {
            var remaining = protection.ObservationDeadline - now;
            return current with
            {
                CurrentPhase = $"Observing candidate '{protection.CandidateRevision}' ({Math.Ceiling(Math.Max(remaining.TotalSeconds, 0)).ToString("0", CultureInfo.InvariantCulture)}s remaining before the deploy is fully committed).",
                ErrorMessage = null
            };
        }

        // The window elapsed while the telemetry gate is still waiting for evidence. Committing
        // now would be a missing-data success path, so hold uncommitted; the evaluator's evidence bound
        // turns sustained absence into a rollback on a later cycle.
        if (string.Equals(protection.ReasonCode, TelemetryEvidencePendingReasonCode, StringComparison.Ordinal))
        {
            return current with
            {
                CurrentPhase = $"Observation window for candidate '{protection.CandidateRevision}' elapsed, but its telemetry gate has not passed; the deploy stays uncommitted. {current.CurrentPhase}".TrimEnd(),
                ErrorMessage = null
            };
        }

        var finalize = await backend.CompleteProtectionAsync(current, cancellationToken).ConfigureAwait(false);
        if (finalize.RollbackRecommended)
        {
            return await RollBackAsync(new ProtectedCandidate(current, backend), finalize.Message, cancellationToken)
                .ConfigureAwait(false);
        }

        deploy = WithoutAlarmHold(deploy);
        if (finalize.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling)
        {
            return current with
            {
                Status = WorkflowOperationStatus.Reconciling,
                UpdatedAt = now,
                CompletedAt = null,
                CurrentPhase = finalize.Message ?? "Post-activation handoff is still in progress.",
                Deploy = deploy
            };
        }

        if (finalize.Status is WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired)
        {
            return current with
            {
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                UpdatedAt = now,
                CompletedAt = now,
                ProviderOperationId = finalize.ProviderOperationId ?? current.ProviderOperationId,
                CurrentPhase = $"The post-activation observation window elapsed but retained recovery capacity could not be retired and requires manual intervention. {finalize.Message}".TrimEnd(),
                ErrorMessage = $"CompleteProtectionAsync failed after the observation window elapsed: {finalize.Message}",
                Deploy = WithProtectionPhase(deploy, DeployProtectionPhase.Unavailable, "complete-protection-failed")
            };
        }

        return current with
        {
            Status = WorkflowOperationStatus.Succeeded,
            UpdatedAt = now,
            CompletedAt = now,
            ProviderOperationId = finalize.ProviderOperationId ?? current.ProviderOperationId,
            ObservedState = finalize.ObservedRevision ?? current.ObservedState,
            CurrentPhase = $"Post-activation observation window elapsed; deploy is fully committed. {finalize.Message}".TrimEnd(),
            ErrorMessage = null,
            Deploy = WithProtectionPhase(deploy, DeployProtectionPhase.Expired, "observation-window-elapsed")
        };
    }

    private static TimeSpan ResolveProtectionObservationWindow(DeployOperationSpec spec)
    {
        if (spec.Parameters.TryGetValue(ProtectionObservationWindowSecondsParameterKey, out var raw) &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, MaximumProtectionObservationWindow.TotalSeconds));
        }

        return DefaultProtectionObservationWindow;
    }

    // Recovery replays the policy digest captured at activation rather than deciding the policy again.
    private static string ComputePolicyDigest(DeployOperationSpec spec)
    {
        var relevantParameters = spec.Parameters
            .Where(static entry =>
                entry.Key.StartsWith("deployment.", StringComparison.Ordinal) ||
                entry.Key.StartsWith("telemetry.", StringComparison.Ordinal))
            .OrderBy(static entry => entry.Key, StringComparer.Ordinal);

        var builder = new System.Text.StringBuilder();
        builder.Append(spec.TargetKind).Append('|').Append(DeployPromotionPolicy.Resolve(spec));
        foreach (var (key, value) in relevantParameters)
        {
            builder.Append('|').Append(key).Append('=').Append(value);
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash);
    }

    // The recovery grant is bound to the revision pair, the policy digest, and the exposure instant, so a grant from a superseded window cannot satisfy the fence.
    private static string ComputeRecoveryGrantId(
        string operationId,
        string targetId,
        string previousRevision,
        string candidateRevision,
        string policyDigest,
        DateTimeOffset firstExposureAt)
    {
        var material = string.Join(
            '|',
            operationId,
            targetId,
            previousRevision,
            candidateRevision,
            policyDigest,
            firstExposureAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material));
        return "grant-" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    internal static DeployOperationSpec WithProtectionPhase(
        DeployOperationSpec spec,
        DeployProtectionPhase phase,
        string? reasonCode,
        DateTimeOffset? recoveryDeadline = null)
    {
        if (spec.Protection == null)
        {
            return spec;
        }

        return spec with
        {
            Protection = spec.Protection with
            {
                Phase = phase,
                ReasonCode = reasonCode,
                RecoveryDeadline = recoveryDeadline ?? spec.Protection.RecoveryDeadline
            }
        };
    }

    // A settled rollback never carries a protection window.
    private static WorkflowOperationRecord ClearProtectionOnSettledRollback(WorkflowOperationRecord current)
        => current is { Status: WorkflowOperationStatus.RolledBack, Deploy.Protection: not null }
            ? current with { Deploy = WithoutProtection(current.Deploy) }
            : current;

    internal static DeployOperationSpec WithoutProtection(DeployOperationSpec spec)
        => spec.Protection == null ? spec : spec with { Protection = null };
}
