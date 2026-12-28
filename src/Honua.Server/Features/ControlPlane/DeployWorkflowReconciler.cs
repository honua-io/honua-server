// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler(
    IWorkflowOperationStore workflowStore,
    IDeployTargetRegistry targetRegistry,
    IEnumerable<IDeployBackend> backends,
    IDeployTelemetrySignalEvaluator telemetrySignalEvaluator,
    ILogger<DeployWorkflowReconciler> logger) : IWorkflowOperationReconciler
{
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
        catch (Exception ex) when (ex is DeployProviderTransientException ||
            (!reconciliationCancellation.IsCancellationRequested && ReleaseReconciliationTransientErrors.IsTransient(ex)))
        {
            Log.TransientErrorDeferred(logger, operationId, DescribeTransientFailure(ex), ex);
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
        // A pass that gets through without a transient error ends the retry streak. Steps that
        // write their own record start from the cleared copy, and a pass that writes nothing saves it.
        var operation = WithoutTransientDeferral(stored);
        var updated = await EvaluateDeployOperationAsync(operation, cancellationToken).ConfigureAwait(false) ?? operation;
        if (!Equals(updated, stored)
            && await SaveStepOutcomeAsync(updated, cancellationToken).ConfigureAwait(false))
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
            (candidate.RequiresCheckpoint(operation) || operation.CurrentPhase == ICheckpointedDeployBackend.RampPhase) &&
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
        catch (Exception ex) when (ReleaseReconciliationTransientErrors.IsTransient(ex))
        {
            // The store is unavailable too, so the next pass starts from the record as it was.
            Log.WorkflowOperationReconcileFailed(logger, operation.OperationId, ex);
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

    internal static partial class Log
    {
        [LoggerMessage(9022, LogLevel.Debug, "Reconciled deploy workflow operation {OperationId} to status {Status}")]
        public static partial void WorkflowOperationReconciled(ILogger logger, string operationId, string status);

        [LoggerMessage(9023, LogLevel.Warning, "Deploy workflow reconciliation failed for operation {OperationId}")]
        public static partial void WorkflowOperationReconcileFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9024, LogLevel.Warning, "Deploy workflow reconciliation poll loop failed")]
        public static partial void WorkflowOperationPollLoopFailed(ILogger logger, Exception exception);

        [LoggerMessage(9029, LogLevel.Warning, "Deploy workflow operation {OperationId} will be retried next pass: {Reason}")]
        public static partial void TransientErrorDeferred(ILogger logger, string operationId, string reason, Exception exception);

        [LoggerMessage(9028, LogLevel.Error, "Deploy workflow operation {OperationId} needs manual intervention after transient errors past the retry limit: {Reason}")]
        public static partial void TransientErrorEscalated(ILogger logger, string operationId, string reason);

        [LoggerMessage(9026, LogLevel.Debug, "Deploy workflow reconciliation lease was lost for operation {OperationId}; another node may continue processing.")]
        public static partial void WorkflowOperationLeaseLost(ILogger logger, string operationId);
    }

    internal static partial class BackgroundLog
    {
        [LoggerMessage(9025, LogLevel.Information, "Started deploy workflow reconciliation background service")]
        public static partial void BackgroundServiceStarted(ILogger logger);
    }
}
