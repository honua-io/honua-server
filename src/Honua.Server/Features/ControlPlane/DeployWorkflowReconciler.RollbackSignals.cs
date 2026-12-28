// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler
{
    private async Task<WorkflowOperationRecord> ApplyRollbackSignalsAsync(
        WorkflowOperationRecord previous,
        WorkflowOperationRecord current,
        IDeployBackend backend,
        bool stagesCandidateWithoutTraffic,
        bool promotionRecommended,
        bool backendRollbackRecommended,
        string? backendMessage,
        IDeployTelemetrySignalEvaluator telemetrySignalEvaluator,
        CancellationToken cancellationToken)
    {
        // A rollback that already failed transiently was decided on earlier evidence, so it is
        // re-driven even when this cycle's signals look healthy again.
        var rollbackReason = backendRollbackRecommended
            ? backendMessage ?? "Deploy backend recommended rollback."
            : HasPendingRollbackRetry(previous) ? PendingRollbackRetryReason : null;

        if (current.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.Succeeded)
        {
            var checkpointStaged = backend is ICheckpointedDeployBackend checkpointed &&
                checkpointed.RequiresCheckpoint(current) && current.Deploy?.TrafficExposedAt is null;
            // When a progressive canary ramp is configured the current step must finish its
            // bake window before advancing to the next step, while rollback health/telemetry
            // signals still run so a degrading canary rolls back promptly instead of baking bad traffic.
            WorkflowOperationRecord? rampBakeHold = null;
            if (!checkpointStaged && string.IsNullOrWhiteSpace(rollbackReason) && current.Deploy?.Protection == null &&
                current.CurrentPhase != ICheckpointedDeployBackend.RampPhase)
            {
                rampBakeHold = GetCanaryRampBakeHold(current);
                if (rampBakeHold != null)
                {
                    current = current with { Deploy = rampBakeHold.Deploy };
                }
            }

            var isBakingCanaryRamp = rampBakeHold != null;

            // Which signal must be satisfied before an auto-promotion (cutover) fires. Cloud targets
            // default to the telemetry gate; local Compose defaults to its own health gate so a
            // host with no metrics substrate is not structurally unable to promote.
            var promotionGate = DeployPromotionPolicy.Resolve(current.Deploy);

            // A backend that stages the candidate without traffic gives the metrics gate nothing to measure
            // before cutover: until exposure only the pre-cutover checks run, and the full gate runs
            // from cutover inside the post-activation observation window.
            var stagedBeforeExposure = (stagesCandidateWithoutTraffic || checkpointStaged) &&
                current.Deploy is { TrafficExposedAt: null, Protection: null } &&
                current.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling;
            // Provider-detected failure must not wait on telemetry before restoring traffic.
            var telemetryDecision = !string.IsNullOrWhiteSpace(rollbackReason)
                ? null
                : stagedBeforeExposure
                    ? await telemetrySignalEvaluator.EvaluateStagedCandidateAsync(current, promotionRecommended, cancellationToken).ConfigureAwait(false)
                    : await telemetrySignalEvaluator.EvaluateAsync(current, cancellationToken).ConfigureAwait(false);
            if (telemetryDecision != null)
            {
                // Persist any parameter updates the evaluator carried back (e.g. the anti-flap
                // consecutive-breach streak) so they survive to the next reconcile cycle.
                if (telemetryDecision.UpdatedDeployParameters != null && current.Deploy != null)
                {
                    current = current with
                    {
                        Deploy = current.Deploy with { Parameters = telemetryDecision.UpdatedDeployParameters }
                    };
                }

                if (telemetryDecision.RollbackRecommended)
                {
                    rollbackReason = telemetryDecision.Message;
                }
                else if (telemetryDecision.WaitForMoreTelemetry)
                {
                    current = current with
                    {
                        // A pre-exposure hold keeps Submitted: Reconciling means the candidate is serving,
                        // and the traffic-exposure stamp keys off that distinction.
                        Status = current.Status == WorkflowOperationStatus.Submitted
                            ? WorkflowOperationStatus.Submitted
                            : WorkflowOperationStatus.Reconciling,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        CompletedAt = null,
                        CurrentPhase = telemetryDecision.Message,
                        ErrorMessage = null
                    };
                }
                else if (!string.IsNullOrWhiteSpace(telemetryDecision.Message))
                {
                    current = current with
                    {
                        CurrentPhase = telemetryDecision.Message,
                        ErrorMessage = current.Status == WorkflowOperationStatus.Failed ? telemetryDecision.Message : current.ErrorMessage
                    };
                }

                // An open observation window must not commit on missing evidence: record that the
                // gate is still waiting so the window holds past its deadline until the gate passes or the
                // evaluator's own evidence bound escalates to rollback.
                if (current.Deploy?.Protection is { Phase: DeployProtectionPhase.Observing } observing)
                {
                    var pendingReason = telemetryDecision.WaitForMoreTelemetry
                        ? TelemetryEvidencePendingReasonCode
                        : observing.ReasonCode == TelemetryEvidencePendingReasonCode ? null : observing.ReasonCode;
                    if (!string.Equals(pendingReason, observing.ReasonCode, StringComparison.Ordinal))
                    {
                        current = current with
                        {
                            Deploy = WithProtectionPhase(current.Deploy, DeployProtectionPhase.Observing, pendingReason)
                        };
                    }
                }

                // A configured telemetry gate must clear (not rollback, not still waiting) before
                // promotion — unless the operator pinned the manual gate, in which case only the admin
                // promote endpoint may cut over.
                if (!isBakingCanaryRamp &&
                    !telemetryDecision.RollbackRecommended &&
                    !telemetryDecision.WaitForMoreTelemetry &&
                    promotionRecommended &&
                    (current.Status == WorkflowOperationStatus.Reconciling ||
                        (checkpointStaged && current.Status == WorkflowOperationStatus.Submitted)) &&
                    promotionGate != DeployPromotionGateMode.Manual &&
                    current.Deploy?.Protection == null)
                {
                    string? stepRollback;
                    (current, stepRollback) = await AdvanceOrTriggerRollbackAsync(
                        current, backend, cancellationToken).ConfigureAwait(false);
                    rollbackReason ??= stepRollback;
                }
            }
            else if (
                // Health-gate-only promotion: no telemetry policy is configured, so there is no
                // metrics decision to clear. When the operator's promotion gate is health-only, the
                // backend's own health gate (it set PromotionRecommended after health-probing the new
                // revision) is authoritative and drives the cutover. Cloud targets default to the
                // telemetry gate and keep holding until telemetry is wired or an operator forces
                // promotion; a backend-recommended rollback still short-circuits promotion.
                !isBakingCanaryRamp &&
                promotionGate == DeployPromotionGateMode.Health &&
                string.IsNullOrWhiteSpace(rollbackReason) &&
                promotionRecommended &&
                (current.Status == WorkflowOperationStatus.Reconciling ||
                    (checkpointStaged && current.Status == WorkflowOperationStatus.Submitted)) &&
                // codeql[cs/constant-condition]: Protection is nullable; null means no observation window is open
                current.Deploy?.Protection == null)
            {
                string? stepRollback;
                (current, stepRollback) = await AdvanceOrTriggerRollbackAsync(
                    current, backend, cancellationToken).ConfigureAwait(false);
                rollbackReason ??= stepRollback;
            }

            if (isBakingCanaryRamp && string.IsNullOrWhiteSpace(rollbackReason))
            {
                return current with
                {
                    Status = rampBakeHold!.Status,
                    UpdatedAt = rampBakeHold.UpdatedAt,
                    CompletedAt = null,
                    CurrentPhase = rampBakeHold.CurrentPhase,
                    ErrorMessage = null
                };
            }
        }

        if (string.IsNullOrWhiteSpace(rollbackReason) ||
            AwaitsProviderEvidence(current, previous) ||
            current.Status == WorkflowOperationStatus.RolledBack)
        {
            return current;
        }

        var deploySpec = current.Deploy;
        if (deploySpec == null)
        {
            return current;
        }

        if (await ClaimRollbackRetryAsync(current, cancellationToken).ConfigureAwait(false) is not { } claimed)
        {
            return current;
        }

        current = claimed;
        var rollbackObservation = await RequestProviderRollbackAsync(current, backend, cancellationToken).ConfigureAwait(false);
        var updatedAt = DateTimeOffset.UtcNow;

        // Failure-of-failure handling: a rollback that itself fails must not silently park the
        // deploy, but it must also not page an operator on the FIRST transient provider blip. The
        // backends signal two distinct failure shapes from RollbackAsync, and they require different
        // responses:
        //
        //   * TERMINAL/HARD failure — the backend returns Failed (ECS/Argo/GitOps SanitizedFailure) or
        //     ManualInterventionRequired (e.g. Lambda when no prior version was captured). These are
        //     deterministic; retrying cannot help. Escalate immediately so an operator is paged.
        //
        //   * TRANSIENT failure — the Lambda backend (and any backend that mirrors it) echoes the
        //     operation's pre-rollback status (e.g. Reconciling/Submitted/Succeeded) with a "will
        //     retry" message on a throttle or other transient AWS error. The rollback did not take,
        //     but the next reconcile cycle can re-drive it. A single throttle must NOT abort self-
        //     healing. Retry on a bounded budget (RollbackRetryBudget attempts), then escalate so a
        //     persistently-failing rollback still pages loudly rather than looping forever.
        //
        // Progress statuses (RollbackRequested/RolledBack) fall through to the success path below.
        var rollbackTerminallyFailed = !rollbackObservation.IsTransientFailure && rollbackObservation.Status
            is WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired;
        var rollbackInProgress = !rollbackObservation.IsTransientFailure && rollbackObservation.Status
            is WorkflowOperationStatus.RollbackRequested or WorkflowOperationStatus.RolledBack;
        var rollbackTransientlyFailed = !rollbackTerminallyFailed && !rollbackInProgress;

        if (rollbackTransientlyFailed)
        {
            // Count this cycle's transient failure. The attempt budget is carried in the deploy spec
            // parameters (mirroring the telemetry breach-streak pattern) so it survives to the next
            // reconcile without a separate store. While there is retry budget remaining we keep the
            // operation non-terminal with its attempt count, which re-enters RollbackAsync next cycle.
            var attempts = ReadRollbackAttempts(deploySpec) + 1;
            var budget = ResolveRollbackRetryBudget(deploySpec);
            var transientDetail = rollbackObservation.Message ?? rollbackReason;
            var recoveryDeadline = deploySpec.Protection?.RecoveryDeadline
                ?? updatedAt + ResolveRollbackObservationTimeout(deploySpec);

            if (attempts < budget)
            {
                return current with
                {
                    Status = current.Status == WorkflowOperationStatus.RollbackRequested
                        ? WorkflowOperationStatus.RollbackRequested
                        : WorkflowOperationStatus.Reconciling,
                    UpdatedAt = updatedAt,
                    CompletedAt = null,
                    ProviderOperationId = rollbackObservation.ProviderOperationId ?? current.ProviderOperationId,
                    CurrentPhase = $"Automatic rollback did not take on attempt {attempts} of {budget} and will be retried. {transientDetail}",
                    ObservedState = rollbackObservation.ObservedRevision ?? current.ObservedState,
                    ErrorMessage = null,
                    Deploy = WithProtectionPhase(
                        WithRollbackAttempts(deploySpec, attempts),
                        DeployProtectionPhase.Recovering,
                        "rollback-retry-pending",
                        recoveryDeadline)
                };
            }

            // Budget exhausted: a rollback that never settles after the bounded retries is treated as
            // genuinely stuck. Escalate to manual intervention so an operator is paged.
            return current with
            {
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                UpdatedAt = updatedAt,
                CompletedAt = updatedAt,
                ProviderOperationId = rollbackObservation.ProviderOperationId ?? current.ProviderOperationId,
                CurrentPhase = $"Automatic rollback could not be completed after {attempts} attempts and requires manual intervention. {transientDetail}",
                ObservedState = rollbackObservation.ObservedRevision ?? current.ObservedState,
                ErrorMessage = $"Automatic rollback failed after {attempts} attempts: {transientDetail}",
                Deploy = WithProtectionPhase(
                    WithRollbackAttempts(deploySpec, attempts),
                    DeployProtectionPhase.Unavailable,
                    "rollback-retry-budget-exhausted",
                    recoveryDeadline) with
                {
                    CurrentRevision = string.IsNullOrWhiteSpace(deploySpec.CurrentRevision)
                        ? rollbackObservation.ObservedRevision ?? deploySpec.CurrentRevision
                        : deploySpec.CurrentRevision
                }
            };
        }

        if (rollbackTerminallyFailed)
        {
            var rollbackFailureDetail = rollbackObservation.Message ?? rollbackReason;
            return current with
            {
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                UpdatedAt = updatedAt,
                CompletedAt = updatedAt,
                ProviderOperationId = rollbackObservation.ProviderOperationId ?? current.ProviderOperationId,
                CurrentPhase = $"Automatic rollback could not be completed and requires manual intervention. {rollbackFailureDetail}",
                ObservedState = rollbackObservation.ObservedRevision ?? current.ObservedState,
                ErrorMessage = $"Automatic rollback failed: {rollbackFailureDetail}",
                Deploy = WithProtectionPhase(deploySpec, DeployProtectionPhase.Unavailable, "rollback-failed") with
                {
                    CurrentRevision = string.IsNullOrWhiteSpace(deploySpec.CurrentRevision)
                        ? rollbackObservation.ObservedRevision ?? deploySpec.CurrentRevision
                        : deploySpec.CurrentRevision
                }
            };
        }

        // The rollback took (RollbackRequested/RolledBack). A settled RolledBack fully recovers the
        // previous revision, so the protection window's job is done and it is cleared; a still-settling
        // RollbackRequested keeps the record in Recovering with a bounded deadline so a rollback that
        // never settles is still visible as Unavailable rather than silently pending forever.
        var settledProtection = rollbackObservation.Status == WorkflowOperationStatus.RolledBack
            ? WithoutProtection(WithoutRollbackAttempts(deploySpec))
            : WithProtectionPhase(
                WithoutRollbackAttempts(deploySpec),
                DeployProtectionPhase.Recovering,
                "rollback-requested",
                deploySpec.Protection?.RecoveryDeadline ?? updatedAt + ResolveRollbackObservationTimeout(deploySpec));

        return current with
        {
            Status = rollbackObservation.Status,
            UpdatedAt = updatedAt,
            CompletedAt = IsTerminal(rollbackObservation.Status) ? updatedAt : null,
            ProviderOperationId = rollbackObservation.ProviderOperationId ?? current.ProviderOperationId,
            CurrentPhase = rollbackReason,
            ObservedState = rollbackObservation.ObservedRevision ?? current.ObservedState,
            ErrorMessage = rollbackReason,
            Deploy = settledProtection with
            {
                CurrentRevision = string.IsNullOrWhiteSpace(deploySpec.CurrentRevision)
                    ? rollbackObservation.ObservedRevision ?? deploySpec.CurrentRevision
                    : deploySpec.CurrentRevision
            }
        };
    }
}
