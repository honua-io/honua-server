// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Coordination;
using Microsoft.Extensions.Hosting;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler(
    IWorkflowOperationStore workflowStore,
    IDeployTargetRegistry targetRegistry,
    IEnumerable<IDeployBackend> backends,
    IDeployTelemetrySignalEvaluator telemetrySignalEvaluator,
    ILogger<DeployWorkflowReconciler> logger) : IWorkflowOperationReconciler
{
    private async Task ReconcileCheckpointAsync(
        WorkflowOperationRecord operation, ICheckpointedDeployBackend backend, CancellationToken cancellationToken)
    {
        if (operation.CurrentPhase == ICheckpointedDeployBackend.PendingPhase)
        {
            // The marker is committed before migration starts. An interrupted migration is never
            // automatically repeated because its outcome may be unknown, so admission is decided first.
            await backend.EnsurePreparationAdmittedAsync(operation, cancellationToken).ConfigureAwait(false);
            var preparing = operation with
            {
                CurrentPhase = ICheckpointedDeployBackend.PreparingPhase,
                ErrorMessage = null,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            if (!await workflowStore.TrySetAsync(preparing, cancellationToken: cancellationToken).ConfigureAwait(false)) return;
            var claimed = await workflowStore.GetAsync(operation.OperationId, cancellationToken).ConfigureAwait(false);
            if (claimed is null || claimed.CurrentPhase != ICheckpointedDeployBackend.PreparingPhase) return;
            var checkpoint = await backend.PrepareCheckpointAsync(claimed, cancellationToken).ConfigureAwait(false);
            var prepared = claimed with
            {
                CurrentPhase = ICheckpointedDeployBackend.PreparedPhase,
                ProviderOperationId = checkpoint.CandidateRevision,
                ObservedState = checkpoint.OriginalServiceRevision,
                Deploy = claimed.Deploy! with { CurrentRevision = checkpoint.StableRevision },
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await workflowStore.TrySetAsync(prepared, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation.CurrentPhase == ICheckpointedDeployBackend.RampPhase)
        {
            await ReconcileRampAsync(operation, (IDeployBackend)backend, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation.CurrentPhase == ICheckpointedDeployBackend.CutoverPhase)
        {
            var cutover = await ((IDeployBackend)backend).PromoteAsync(operation, cancellationToken).ConfigureAwait(false);
            if (cutover.RollbackRecommended)
            {
                var rollback = await ((IDeployBackend)backend).RollbackAsync(operation, cancellationToken).ConfigureAwait(false);
                var status = rollback.Status is WorkflowOperationStatus.RollbackRequested or WorkflowOperationStatus.RolledBack
                    ? rollback.Status : WorkflowOperationStatus.ManualInterventionRequired;
                var recovering = operation with
                {
                    Status = status,
                    CurrentPhase = rollback.Message ?? "Cutover failed; rollback requested.",
                    UpdatedAt = DateTimeOffset.UtcNow,
                    CompletedAt = status == WorkflowOperationStatus.ManualInterventionRequired ? DateTimeOffset.UtcNow : null,
                    Deploy = operation.Deploy! with { TrafficExposedAt = operation.Deploy.TrafficExposedAt ?? DateTimeOffset.UtcNow }
                };
                await workflowStore.TrySetAsync(recovering, cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }

            var exposed = operation with
            {
                Status = cutover.Status,
                CurrentPhase = cutover.Message ?? "Deploy traffic shift submitted.",
                ErrorMessage = cutover.Status == WorkflowOperationStatus.Failed ? cutover.Message : null,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = IsTerminal(cutover.Status) ? DateTimeOffset.UtcNow : null,
                Deploy = operation.Deploy! with
                {
                    TrafficExposedAt = cutover.Status == WorkflowOperationStatus.Reconciling
                        ? operation.Deploy.TrafficExposedAt ?? DateTimeOffset.UtcNow : operation.Deploy.TrafficExposedAt
                }
            };
            await workflowStore.TrySetAsync(exposed, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation.CurrentPhase == ICheckpointedDeployBackend.PreparedPhase)
        {
            var result = await backend.ActivateCheckpointAsync(operation, cancellationToken).ConfigureAwait(false);
            var activated = operation with
            {
                Status = result.Status,
                CurrentPhase = result.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling
                    ? ICheckpointedDeployBackend.ActivatedPhase : result.Message ?? operation.CurrentPhase,
                ErrorMessage = result.Status == WorkflowOperationStatus.Failed ? result.Message : null,
                Deploy = operation.Deploy! with
                {
                    TrafficExposedAt = result.Status == WorkflowOperationStatus.Reconciling
                        ? operation.Deploy.TrafficExposedAt ?? DateTimeOffset.UtcNow
                        : operation.Deploy.TrafficExposedAt
                },
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = result.Status is WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired
                    ? DateTimeOffset.UtcNow : null
            };
            await workflowStore.TrySetAsync(activated, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        // Unknown preparation outcomes cannot safely be replayed, including a process loss after
        // a migrate task started but before its result was durably recorded.
        var uncertain = operation with
        {
            Status = WorkflowOperationStatus.ManualInterventionRequired,
            CurrentPhase = "Deploy preparation was interrupted; verify migration and provider state.",
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        };
        await workflowStore.TrySetAsync(uncertain, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultLeaseRenewInterval = TimeSpan.FromSeconds(10);
    private readonly Dictionary<(string Backend, DeployTargetKind TargetKind), IDeployBackend> _backends = backends.ToDictionary(
        backend => (backend.BackendName, backend.TargetKind),
        backend => backend,
        EqualityComparer<(string Backend, DeployTargetKind TargetKind)>.Default);
    private readonly string _ownerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    internal TimeSpan LeaseDuration { get; init; } = DefaultLeaseDuration;

    internal TimeSpan LeaseRenewInterval { get; init; } = DefaultLeaseRenewInterval;

    public Task ReconcileWorkflowOperationAsync(
        string operationId,
        CancellationToken cancellationToken = default)
        => WorkflowOperationLeaseRunner.RunAsync(
            new WorkflowLeaseExecutionOptions
            {
                WorkflowStore = workflowStore,
                OperationId = operationId,
                OwnerId = _ownerId,
                LeaseDuration = LeaseDuration,
                LeaseRenewInterval = LeaseRenewInterval,
                Logger = logger,
                ExecuteAsync = reconciliationCancellation =>
                    ReconcileLeasedOperationAsync(operationId, reconciliationCancellation, cancellationToken),
                OnLeaseLost = () => Log.WorkflowOperationLeaseLost(logger, operationId),
                CallerCancellation = CallerCancellationBehavior.Ignore
            },
            cancellationToken);

    private async Task ReconcileLeasedOperationAsync(
        string operationId,
        CancellationTokenSource reconciliationCancellation,
        CancellationToken cancellationToken)
    {
        WorkflowOperationRecord? reconciledVersion = null;

        try
        {
            var token = reconciliationCancellation.Token;
            var stored = await workflowStore.GetAsync(operationId, token).ConfigureAwait(false);
            reconciledVersion = stored;
            if (!IsReconcilableDeployOperation(stored))
            {
                return;
            }

            await ReconcileStoredOperationAsync(stored!, token).ConfigureAwait(false);
        }
        catch (DeployAdmissionBlockedException ex)
        {
            Log.DeployAdmissionRefused(logger, operationId, ex.Message);
            await RecordAdmissionRefusalAsync(reconciledVersion, ex, reconciliationCancellation.Token).ConfigureAwait(false);
        }
        catch (DeployProviderTransientException ex)
        {
            await RecordTransientDeferralAsync(reconciledVersion, ex, reconciliationCancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException ||
            (!cancellationToken.IsCancellationRequested && !reconciliationCancellation.IsCancellationRequested))
        {
            await MarkDeployReconciliationFailedAsync(reconciledVersion, ex, reconciliationCancellation).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReconcileStoredOperationAsync(WorkflowOperationRecord stored, CancellationToken cancellationToken)
    {
        // A pass that gets through without a transient provider error ends the retry streak. Steps that
        // write their own record start from the cleared copy, and a pass that writes nothing saves it.
        var operation = WithoutTransientDeferral(stored);
        var updated = await EvaluateDeployOperationAsync(operation, cancellationToken).ConfigureAwait(false) ?? operation;
        if (!Equals(updated, stored)
            && await workflowStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            Log.WorkflowOperationReconciled(logger, stored.OperationId, updated.Status.ToString());
        }
    }

    private static bool IsReconcilableDeployOperation(WorkflowOperationRecord? operation)
        => operation is { Kind: WorkflowOperationKind.Deploy, Deploy: not null }
            && !IsTerminal(operation.Status)
            && operation.Status is WorkflowOperationStatus.Submitted
                or WorkflowOperationStatus.Reconciling
                or WorkflowOperationStatus.RollbackRequested;

    private async Task<WorkflowOperationRecord?> EvaluateDeployOperationAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken)
    {
        var target = await targetRegistry.GetAsync(operation.Deploy!.TargetId, cancellationToken).ConfigureAwait(false);
        if (target == null || !_backends.TryGetValue((target.Backend, target.TargetKind), out var backend))
        {
            return CreateMissingBackendRecord(operation);
        }

        if (operation.Deploy.ManualPromotionPending && operation.Status != WorkflowOperationStatus.RollbackRequested)
        {
            await ObserveManualPromotionAsync(operation, backend, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (FindCheckpointedBackend(operation, backend) is { } checkpointed)
        {
            await ReconcileCheckpointAsync(operation, checkpointed, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (FindInterruptedSubmission(operation, backend) is { } resumable)
        {
            return await ResumeSubmissionAsync(operation, resumable, cancellationToken).ConfigureAwait(false);
        }

        return await ObserveAndApplyDeploySignalsAsync(operation, backend, cancellationToken).ConfigureAwait(false);
    }

    private enum CandidateTrafficStaging
    {
        DirectTraffic,
        StagesWithoutTraffic
    }

    private static WorkflowOperationRecord CreateMissingBackendRecord(WorkflowOperationRecord operation) => operation with
    {
        Status = WorkflowOperationStatus.ManualInterventionRequired,
        UpdatedAt = DateTimeOffset.UtcNow,
        CompletedAt = DateTimeOffset.UtcNow,
        CurrentPhase = "Deploy reconciliation requires manual intervention because no backend is registered for this target.",
        ErrorMessage = $"No deploy backend is registered for target '{operation.Deploy!.TargetId}' ({operation.Deploy.Backend})."
    };

    private static ICheckpointedDeployBackend? FindCheckpointedBackend(
        WorkflowOperationRecord operation,
        IDeployBackend backend)
    {
        if (backend is ICheckpointedDeployBackend candidate &&
            candidate.RequiresCheckpoint(operation) &&
            operation.Status != WorkflowOperationStatus.RollbackRequested &&
            operation.CurrentPhase is ICheckpointedDeployBackend.PendingPhase or
                ICheckpointedDeployBackend.PreparingPhase or ICheckpointedDeployBackend.PreparedPhase or
                ICheckpointedDeployBackend.CutoverPhase or ICheckpointedDeployBackend.RampPhase)
        {
            return candidate;
        }

        return null;
    }

    private async Task<WorkflowOperationRecord> ObserveAndApplyDeploySignalsAsync(
        WorkflowOperationRecord operation,
        IDeployBackend backend,
        CancellationToken cancellationToken)
    {
        var observation = await backend.ObserveAsync(operation, cancellationToken).ConfigureAwait(false);
        var stagesCandidateWithoutTraffic = await backend.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false)
            is { StagesCandidateWithoutTraffic: true };
        var staging = stagesCandidateWithoutTraffic
            ? CandidateTrafficStaging.StagesWithoutTraffic
            : CandidateTrafficStaging.DirectTraffic;
        var updated = BuildObservedRecord(operation, observation, staging);

        updated = await ApplyRollbackSignalsAsync(
                operation,
                updated,
                backend,
                stagesCandidateWithoutTraffic,
                observation.PromotionRecommended,
                observation.RollbackRecommended,
                observation.Message,
                telemetrySignalEvaluator,
                cancellationToken)
            .ConfigureAwait(false);

        updated = ApplyRollbackObservationTimeout(operation, updated, observation);
        updated = BeginPostActivationObservationIfPromoted(updated);
        updated = await ApplyPostActivationProtectionWindowAsync(updated, backend, cancellationToken).ConfigureAwait(false);
        return ClearProtectionOnSettledRollback(updated);
    }

    private static WorkflowOperationRecord BuildObservedRecord(
        WorkflowOperationRecord operation,
        DeployObservation observation,
        CandidateTrafficStaging staging)
    {
        var stagesWithoutTraffic = staging == CandidateTrafficStaging.StagesWithoutTraffic;
        var updated = operation with
        {
            Status = observation.Status,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = IsTerminal(observation.Status) ? DateTimeOffset.UtcNow : null,
            ProviderOperationId = observation.ProviderOperationId ?? operation.ProviderOperationId,
            CurrentPhase = observation.Message ?? operation.CurrentPhase,
            ObservedState = observation.ObservedRevision ?? operation.ObservedState,
            ErrorMessage = observation.Status == WorkflowOperationStatus.Failed
                ? observation.Message ?? operation.ErrorMessage
                : null,
            Deploy = operation.Deploy! with
            {
                Parameters = observation.UpdatedDeployParameters ?? operation.Deploy.Parameters,
                CurrentRevision = string.IsNullOrWhiteSpace(operation.Deploy.CurrentRevision)
                    ? observation.ObservedRevision ?? operation.Deploy.CurrentRevision
                    : operation.Deploy.CurrentRevision,
                TrafficExposedAt = StampTrafficExposure(operation, observation.Status, stagesWithoutTraffic)
            }
        };

        return PreserveActiveStatus(operation, updated);
    }

    private static WorkflowOperationRecord PreserveActiveStatus(
        WorkflowOperationRecord operation,
        WorkflowOperationRecord updated)
    {
        if (operation.Status == WorkflowOperationStatus.Reconciling &&
            operation.Deploy!.Protection is { Phase: DeployProtectionPhase.Observing } &&
            updated.Status != WorkflowOperationStatus.Failed)
        {
            return updated with { Status = WorkflowOperationStatus.Reconciling, CompletedAt = null };
        }

        if (operation.Status == WorkflowOperationStatus.RollbackRequested)
        {
            var preserveRetryablePhase =
                updated.Status == WorkflowOperationStatus.RollbackRequested &&
                string.Equals(operation.CurrentPhase, DeployWorkflowService.RollbackSubmissionRetryablePhase, StringComparison.Ordinal);

            if (preserveRetryablePhase ||
                updated.Status is not (WorkflowOperationStatus.RollbackRequested
                    or WorkflowOperationStatus.RolledBack
                    or WorkflowOperationStatus.Failed
                    or WorkflowOperationStatus.ManualInterventionRequired))
            {
                return updated with
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    CompletedAt = null,
                    CurrentPhase = operation.CurrentPhase,
                    ErrorMessage = operation.ErrorMessage
                };
            }
        }

        return updated;
    }

    private async Task MarkDeployReconciliationFailedAsync(
        WorkflowOperationRecord? operation,
        Exception ex,
        CancellationTokenSource reconciliationCancellation)
    {
        if (reconciliationCancellation.IsCancellationRequested)
        {
            return;
        }

        if (operation is { Kind: WorkflowOperationKind.Deploy, Deploy: not null } && !IsTerminal(operation.Status))
        {
            await SaveUnlessCancelledAsync(
                    RequiringManualIntervention(
                        operation,
                        "Deploy reconciliation failed and requires manual intervention.",
                        $"Deploy reconciliation failed due to {ex.GetType().Name}."),
                    reconciliationCancellation)
                .ConfigureAwait(false);
        }
    }

    private static WorkflowOperationRecord RequiringManualIntervention(
        WorkflowOperationRecord operation,
        string phase,
        string errorMessage)
    {
        var failedAt = DateTimeOffset.UtcNow;
        return operation with
        {
            Status = WorkflowOperationStatus.ManualInterventionRequired,
            UpdatedAt = failedAt,
            CompletedAt = failedAt,
            CurrentPhase = phase,
            ErrorMessage = errorMessage
        };
    }

    private async Task SaveUnlessCancelledAsync(
        WorkflowOperationRecord operation,
        CancellationTokenSource reconciliationCancellation)
    {
        try
        {
            await workflowStore.TrySetAsync(operation, cancellationToken: reconciliationCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (reconciliationCancellation.IsCancellationRequested)
        {
            // Lease or caller cancellation won the race; skip the stale write and let the next pass decide.
        }
    }

    // The exposure stamp stays on the operation, and an operation already serving before exposure tracking keeps its CreatedAt anchor so an upgrade does not restart the bake window.
    private static DateTimeOffset? StampTrafficExposure(
        WorkflowOperationRecord operation,
        WorkflowOperationStatus observedStatus,
        bool stagesCandidateWithoutTraffic)
    {
        if (operation.Deploy?.TrafficExposedAt is { } existing)
        {
            return existing;
        }

        // An open protection window already recorded when the promoted candidate was first exposed.
        if (operation.Deploy?.Protection is { } protection)
        {
            return protection.FirstExposureAt;
        }

        if (stagesCandidateWithoutTraffic ||
            observedStatus is not (WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.Succeeded))
        {
            return null;
        }

        return operation.Status is WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.Succeeded
            ? operation.CreatedAt
            : DateTimeOffset.UtcNow;
    }

    private static bool IsTerminal(WorkflowOperationStatus status)
        => status is WorkflowOperationStatus.Succeeded
            or WorkflowOperationStatus.Failed
            or WorkflowOperationStatus.RolledBack
            or WorkflowOperationStatus.ManualInterventionRequired;

    private async Task<DeployObservation> RequestProviderRollbackAsync(
        WorkflowOperationRecord operation,
        IDeployBackend backend,
        CancellationToken cancellationToken)
    {
        try
        {
            return await backend.RollbackAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            (operation.Status == WorkflowOperationStatus.RollbackRequested ||
                (ex is not DeployProviderTransientException && ReleaseReconciliationTransientErrors.IsTransient(ex))))
        {
            // The claim moved the stored version on, so a thrown error has to settle on the claimed record.
            Log.WorkflowOperationReconcileFailed(logger, operation.OperationId, ex);
            var isTransient = ReleaseReconciliationTransientErrors.IsTransient(ex);
            return new DeployObservation
            {
                Status = isTransient ? operation.Status : WorkflowOperationStatus.Failed,
                IsTransientFailure = isTransient,
                Message = $"Rollback provider submission was not confirmed ({ex.GetType().Name})."
            };
        }
    }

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
                    current = await AdvanceOrPromoteAsync(current, backend, cancellationToken).ConfigureAwait(false);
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
                current = await AdvanceOrPromoteAsync(current, backend, cancellationToken).ConfigureAwait(false);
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

        // An accepted rollback whose provider call failed transiently still has to reach the provider.
        var awaitsProviderEvidence = current.Status == WorkflowOperationStatus.RollbackRequested &&
            !HasPendingRollbackRetry(previous);
        if (string.IsNullOrWhiteSpace(rollbackReason) ||
            awaitsProviderEvidence ||
            current.Status == WorkflowOperationStatus.RolledBack)
        {
            return current;
        }

        var deploySpec = current.Deploy;
        if (deploySpec == null)
        {
            return current;
        }

        if (current.Status == WorkflowOperationStatus.RollbackRequested)
        {
            // An operator retry claims the record the same way, so only one of the two calls the provider.
            var claim = current with { CurrentPhase = "Retrying the rollback with the deploy backend.", UpdatedAt = DateTimeOffset.UtcNow };
            if (!await workflowStore.TrySetAsync(claim, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return current;
            }

            current = claim with { Version = claim.Version + 1 };
        }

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

    // The rollback-failure count is carried in the deploy parameters so the attempt budget survives without a separate store.
    internal const string RollbackTransientAttemptsParameterKey = "deployment.rollback.transient_attempts";

    internal const string RollbackObservationStartedAtParameterKey = "deployment.rollback.observation_started_at";

    // The rollback-settling duration is clamped so provider polling cannot become unbounded.
    internal const string RollbackObservationTimeoutSecondsParameterKey = "deployment.rollback.observation_timeout_seconds";

    internal const string RollbackRetryBudgetParameterKey = "deployment.rollback.retry_budget";

    private const int DefaultRollbackRetryBudget = 3;
    private const int MaximumRollbackRetryBudget = 10;
    private static readonly TimeSpan DefaultRollbackObservationTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumRollbackObservationTimeout = TimeSpan.FromMinutes(30);

    private static WorkflowOperationRecord ApplyRollbackObservationTimeout(
        WorkflowOperationRecord previous,
        WorkflowOperationRecord current,
        DeployObservation observation)
    {
        if (previous.Status != WorkflowOperationStatus.RollbackRequested || current.Deploy == null)
        {
            return current;
        }

        if (observation.Status == WorkflowOperationStatus.RolledBack)
        {
            // The rollback requested on an earlier cycle (by the reconciler or out of band) has settled:
            // the previous revision is fully recovered, so the protection window closes here too,
            // not only when RollbackAsync itself reports RolledBack.
            return current with { Deploy = WithoutProtection(WithoutRollbackAttempts(current.Deploy)) };
        }

        // The bound follows the preserved rollback intent, so a backend that keeps reporting a forward
        // status cannot hold the operation open indefinitely.
        if (current.Status != WorkflowOperationStatus.RollbackRequested)
        {
            return current;
        }

        var now = DateTimeOffset.UtcNow;
        var startedAt = ReadRollbackObservationStartedAt(current.Deploy) ?? now;
        var deploy = WithRollbackObservationStartedAt(current.Deploy, startedAt);
        var detail = observation.Message ?? "Provider evidence remains incomplete.";
        var timeout = ResolveRollbackObservationTimeout(current.Deploy);
        if (now - startedAt < timeout)
        {
            var isRetryable = string.Equals(
                current.CurrentPhase,
                DeployWorkflowService.RollbackSubmissionRetryablePhase,
                StringComparison.Ordinal);
            return current with
            {
                Deploy = deploy,
                CurrentPhase = isRetryable
                    ? current.CurrentPhase
                    : $"Rollback evidence remains incomplete and will be retried until the {timeout.TotalSeconds:0}-second observation timeout. {detail}",
                ErrorMessage = isRetryable ? current.ErrorMessage : null
            };
        }

        return current with
        {
            Status = WorkflowOperationStatus.ManualInterventionRequired,
            UpdatedAt = now,
            CompletedAt = now,
            Deploy = WithProtectionPhase(deploy, DeployProtectionPhase.Unavailable, "rollback-observation-timeout"),
            CurrentPhase = $"Automatic rollback could not prove the requested prior revision within the {timeout.TotalSeconds:0}-second observation timeout and requires manual intervention. {detail}",
            ErrorMessage = $"Automatic rollback evidence remained incomplete after the {timeout.TotalSeconds:0}-second observation timeout: {detail}"
        };
    }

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

    private static async Task<WorkflowOperationRecord> ApplyPostActivationProtectionWindowCoreAsync(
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
        if (finalize.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling)
        {
            return current with
            {
                Status = WorkflowOperationStatus.Reconciling,
                UpdatedAt = now,
                CompletedAt = null,
                CurrentPhase = finalize.Message ?? "Post-activation handoff is still in progress."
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

    private const string PendingRollbackRetryReason = "Retrying the automatic rollback that a transient provider error interrupted.";

    private static bool HasPendingRollbackRetry(WorkflowOperationRecord operation)
        => operation.Deploy is { } spec && ReadRollbackAttempts(spec) > 0;

    private static int ReadRollbackAttempts(DeployOperationSpec spec)
        => spec.Parameters.TryGetValue(RollbackTransientAttemptsParameterKey, out var raw) &&
           int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var attempts) &&
           attempts > 0
            ? attempts
            : 0;

    private static DateTimeOffset? ReadRollbackObservationStartedAt(DeployOperationSpec spec)
        => spec.Parameters.TryGetValue(RollbackObservationStartedAtParameterKey, out var raw) &&
           DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var startedAt)
            ? startedAt
            : null;

    private static int ResolveRollbackRetryBudget(DeployOperationSpec spec)
    {
        if (spec.Parameters.TryGetValue(RollbackRetryBudgetParameterKey, out var raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var budget) &&
            budget > 0)
        {
            // Clamp so a misconfiguration can never create an unbounded retry loop — a
            // persistently-failing rollback always escalates eventually.
            return Math.Min(budget, MaximumRollbackRetryBudget);
        }

        return DefaultRollbackRetryBudget;
    }

    internal static DeployOperationSpec WithRollbackAttempts(DeployOperationSpec spec, int attempts)
        => spec with
        {
            Parameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal)
            {
                [RollbackTransientAttemptsParameterKey] = attempts.ToString(CultureInfo.InvariantCulture)
            }
        };

    private static TimeSpan ResolveRollbackObservationTimeout(DeployOperationSpec spec)
    {
        if (spec.Parameters.TryGetValue(RollbackObservationTimeoutSecondsParameterKey, out var raw) &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, MaximumRollbackObservationTimeout.TotalSeconds));
        }

        return DefaultRollbackObservationTimeout;
    }

    private static DeployOperationSpec WithRollbackObservationStartedAt(DeployOperationSpec spec, DateTimeOffset startedAt)
        => spec with
        {
            Parameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal)
            {
                [RollbackObservationStartedAtParameterKey] = startedAt.ToString("O", CultureInfo.InvariantCulture)
            }
        };

    internal static DeployOperationSpec WithoutRollbackAttempts(DeployOperationSpec spec)
    {
        if (!spec.Parameters.ContainsKey(RollbackTransientAttemptsParameterKey) &&
            !spec.Parameters.ContainsKey(RollbackObservationStartedAtParameterKey))
        {
            return spec;
        }

        var parameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal);
        parameters.Remove(RollbackTransientAttemptsParameterKey);
        parameters.Remove(RollbackObservationStartedAtParameterKey);
        return spec with { Parameters = parameters };
    }

    private const string CanaryWeightParameterKey = "deployment.canary_weight_percentage";

    private static WorkflowOperationRecord? GetCanaryRampBakeHold(WorkflowOperationRecord current)
    {
        var deploy = current.Deploy;
        var ramp = deploy?.CanaryRamp;
        if (deploy == null || ramp == null || !ramp.IsValid)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var stepWeight = ramp.CurrentStepWeight ?? 100;

        if (ramp.CurrentStepStartedAt == null)
        {
            // First observation of this step: start its bake clock and pin the step weight onto
            // the spec parameters so the backend serves the configured share on the next apply.
            var initialized = current with
            {
                UpdatedAt = now,
                CurrentPhase = $"Canary ramp baking step {ramp.CurrentStepIndex + 1} of {ramp.StepWeights.Count} at {stepWeight}% for {DescribeDuration(ramp.StepBakeDuration)} before the telemetry gate.",
                Deploy = deploy with
                {
                    Parameters = WithCanaryWeight(deploy.Parameters, stepWeight),
                    CanaryRamp = ramp with { CurrentStepStartedAt = now }
                }
            };

            return initialized;
        }

        var elapsed = now - ramp.CurrentStepStartedAt.Value;
        if (elapsed >= ramp.StepBakeDuration)
        {
            return null;
        }

        var remaining = ramp.StepBakeDuration - elapsed;
        return current with
        {
            Status = WorkflowOperationStatus.Reconciling,
            UpdatedAt = now,
            CompletedAt = null,
            CurrentPhase = $"Canary ramp baking step {ramp.CurrentStepIndex + 1} of {ramp.StepWeights.Count} at {stepWeight}% ({Math.Ceiling(Math.Max(remaining.TotalSeconds, 0)).ToString("0", CultureInfo.InvariantCulture)}s remaining before the telemetry gate).",
            ErrorMessage = null
        };
    }

    private async Task RecordAdmissionRefusalAsync(
        WorkflowOperationRecord? operation, DeployAdmissionBlockedException refusal, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || operation is null || IsTerminal(operation.Status) || operation.ErrorMessage == refusal.Message)
        {
            return;
        }

        try
        {
            await workflowStore.TrySetAsync(
                operation with { ErrorMessage = refusal.Message, UpdatedAt = DateTimeOffset.UtcNow },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            // The refusal is already logged; the operation stays open and the next pass records it.
            Log.WorkflowOperationReconcileFailed(logger, operation.OperationId, ex);
        }
    }

    private static async Task<WorkflowOperationRecord> AdvanceOrPromoteCoreAsync(
        WorkflowOperationRecord current,
        IDeployBackend backend,
        CancellationToken cancellationToken)
    {
        var deploy = current.Deploy;
        var ramp = deploy?.CanaryRamp;

        if (deploy is { TrafficExposedAt: null } && backend is ICheckpointedDeployBackend checkpointed &&
            checkpointed.RequiresCheckpoint(current))
        {
            // Persist the gate decision before the routing write. The next leased reconciliation
            // performs the idempotent cutover, including after process loss.
            return current with
            {
                Status = WorkflowOperationStatus.Submitted,
                CurrentPhase = ICheckpointedDeployBackend.CutoverPhase,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }

        if (deploy != null && ramp != null && ramp.IsValid && !ramp.IsFinalStep)
        {
            var nextIndex = ramp.CurrentStepIndex + 1;
            var nextWeight = ramp.StepWeights[nextIndex];
            var rampedSpec = deploy with
            {
                Parameters = WithCanaryWeight(deploy.Parameters, nextWeight),
                CanaryRamp = ramp with
                {
                    CurrentStepIndex = nextIndex,
                    CurrentStepStartedAt = DateTimeOffset.UtcNow
                }
            };
            var rampedOperation = current with { Deploy = rampedSpec };
            if (backend is ICheckpointedDeployBackend rampCheckpoint && rampCheckpoint.RequiresCheckpoint(current))
            {
                return rampedOperation with
                {
                    Status = WorkflowOperationStatus.Reconciling,
                    CurrentPhase = ICheckpointedDeployBackend.RampPhase,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Deploy = rampedSpec with { CanaryRamp = rampedSpec.CanaryRamp! with { CurrentStepStartedAt = null } }
                };
            }

            // Re-apply the deploy at the next step weight. StartAsync resolves the canary share
            // from the synchronized parameter, so backends shift traffic without a new contract.
            var stepObservation = await backend.StartAsync(rampedOperation, cancellationToken).ConfigureAwait(false);
            var stepStatus = stepObservation.Status == WorkflowOperationStatus.Failed
                ? WorkflowOperationStatus.Failed
                : WorkflowOperationStatus.Reconciling;

            return rampedOperation with
            {
                Status = stepStatus,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = IsTerminal(stepStatus) ? DateTimeOffset.UtcNow : null,
                ProviderOperationId = stepObservation.ProviderOperationId ?? current.ProviderOperationId,
                CurrentPhase = stepObservation.Message
                    ?? $"Canary ramp advanced to step {nextIndex + 1} of {ramp.StepWeights.Count} at {nextWeight}%.",
                ObservedState = stepObservation.ObservedRevision ?? current.ObservedState,
                ErrorMessage = stepStatus == WorkflowOperationStatus.Failed
                    ? stepObservation.Message ?? current.ErrorMessage
                    : null
            };
        }

        var promotionObservation = await backend.PromoteAsync(current, cancellationToken).ConfigureAwait(false);
        return current with
        {
            Status = promotionObservation.Status,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = IsTerminal(promotionObservation.Status) ? DateTimeOffset.UtcNow : null,
            ProviderOperationId = promotionObservation.ProviderOperationId ?? current.ProviderOperationId,
            CurrentPhase = promotionObservation.Message ?? current.CurrentPhase,
            ObservedState = promotionObservation.ObservedRevision ?? current.ObservedState,
            ErrorMessage = promotionObservation.Status == WorkflowOperationStatus.Failed
                ? promotionObservation.Message ?? current.ErrorMessage
                : current.ErrorMessage
        };
    }

    private static Dictionary<string, string> WithCanaryWeight(
        IReadOnlyDictionary<string, string> parameters,
        int weight)
        => new(parameters, StringComparer.Ordinal)
        {
            [CanaryWeightParameterKey] = weight.ToString(CultureInfo.InvariantCulture)
        };

    private static string DescribeDuration(TimeSpan duration)
        => duration.TotalMinutes >= 1
            ? $"{duration.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)}m"
            : $"{Math.Ceiling(duration.TotalSeconds).ToString("0", CultureInfo.InvariantCulture)}s";

    internal static partial class Log
    {
        [LoggerMessage(9022, LogLevel.Debug, "Reconciled deploy workflow operation {OperationId} to status {Status}")]
        public static partial void WorkflowOperationReconciled(ILogger logger, string operationId, string status);

        [LoggerMessage(9023, LogLevel.Warning, "Deploy workflow reconciliation failed for operation {OperationId}")]
        public static partial void WorkflowOperationReconcileFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9024, LogLevel.Warning, "Deploy workflow reconciliation poll loop failed")]
        public static partial void WorkflowOperationPollLoopFailed(ILogger logger, Exception exception);

        [LoggerMessage(9029, LogLevel.Warning, "Deploy workflow operation {OperationId} will be retried next pass: {Reason}")]
        public static partial void TransientProviderErrorDeferred(ILogger logger, string operationId, string reason);

        [LoggerMessage(9028, LogLevel.Error, "Deploy workflow operation {OperationId} needs manual intervention after transient provider errors past the retry limit: {Reason}")]
        public static partial void TransientProviderErrorEscalated(ILogger logger, string operationId, string reason);

        [LoggerMessage(9026, LogLevel.Debug, "Deploy workflow reconciliation lease was lost for operation {OperationId}; another node may continue processing.")]
        public static partial void WorkflowOperationLeaseLost(ILogger logger, string operationId);
    }

    internal static partial class BackgroundLog
    {
        [LoggerMessage(9025, LogLevel.Information, "Started deploy workflow reconciliation background service")]
        public static partial void BackgroundServiceStarted(ILogger logger);
    }
}

internal sealed class DeployWorkflowReconcilerBackgroundService(
    IWorkflowOperationStore workflowStore,
    IWorkflowOperationReconciler reconciler,
    ILogger<DeployWorkflowReconcilerBackgroundService> logger,
    PollWakeSignal<IWorkflowOperationStore>? wake = null) : BackgroundService
{
    private readonly IdlePollPacer _pacer = new(wake);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DeployWorkflowReconciler.BackgroundLog.BackgroundServiceStarted(logger);

        while (!stoppingToken.IsCancellationRequested)
        {
            _pacer.BeginPoll();
            var idle = false;
            try
            {
                var activeOperations = await workflowStore.ListActiveAsync(WorkflowOperationKind.Deploy, stoppingToken).ConfigureAwait(false);
                idle = activeOperations.Count == 0;
                foreach (var operation in activeOperations)
                {
                    stoppingToken.ThrowIfCancellationRequested();

                    try
                    {
                        await reconciler.ReconcileWorkflowOperationAsync(operation.OperationId, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    // Intentional catch-all: this is a per-operation attempt inside the reconciliation
                    // loop; one operation's failure must not abort reconciliation of the rest.
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        DeployWorkflowReconciler.Log.WorkflowOperationReconcileFailed(logger, operation.OperationId, ex);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            // Intentionally generic: this is a long-running background reconciliation loop. A single
            // failed iteration must not kill the host's background service; log and keep polling.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DeployWorkflowReconciler.Log.WorkflowOperationPollLoopFailed(logger, ex);
            }

            await (idle ? _pacer.WaitIdleAsync(stoppingToken) : _pacer.WaitAfterWorkAsync(stoppingToken)).ConfigureAwait(false);
        }
    }
}
