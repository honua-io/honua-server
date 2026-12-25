// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed class CoordinatedContainerStepExecutor(
    DeployWorkflowService deployService,
    IWorkflowOperationReconciler deployReconciler,
    IEnumerable<IWorkflowOperationStore> workflowStores) : ICoordinatedContainerStepExecutor
{
    private readonly IWorkflowOperationStore? _workflowStore = workflowStores.FirstOrDefault();

    internal TimeSpan AdmissionHoldLimit { get; init; } = TimeSpan.FromMinutes(30);

    public async Task<CoordinatedStepResult> StartAsync(
        CoordinatedReleaseContext context,
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        var deploy = await deployService.CreateAsync(
                context.Container.TargetId,
                context.Container.DesiredImage,
                context.Container.CurrentImage,
                operation.Audit.RequestedBy,
                $"Coordinated release {operation.OperationId} container rollout.",
                idempotencyKey: $"{operation.OperationId}-container",
                correlationId: operation.Audit.CorrelationId,
                priority: OperationPriority.Normal,
                submitImmediately: true,
                parameterOverrides: null,
                principal: CoordinatedReleasePrincipal.Restore(context),
                cancellationToken)
            .ConfigureAwait(false);

        if (deploy is null)
        {
            return new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Failed,
                Detail = $"No deploy target '{context.Container.TargetId}' is registered for the container rollout."
            };
        }

        return new CoordinatedStepResult
        {
            Outcome = MapOutcome(deploy),
            ChildOperationId = deploy.OperationId,
            Detail = DescribeUnsubmitted(deploy) ?? deploy.CurrentPhase ?? "Container rollout submitted.",
            ObservedRevision = deploy.ObservedState,
            ExpectedRevision = deploy.Deploy?.CurrentRevision
        };
    }

    public async Task<CoordinatedStepResult> ObserveAsync(string childOperationId, CancellationToken cancellationToken = default)
    {
        if (_workflowStore is null)
        {
            return new CoordinatedStepResult { Outcome = CoordinatedStepOutcome.Pending };
        }

        await deployReconciler.ReconcileWorkflowOperationAsync(childOperationId, cancellationToken).ConfigureAwait(false);
        var deploy = await _workflowStore.GetAsync(childOperationId, cancellationToken).ConfigureAwait(false);
        if (deploy is null)
        {
            return new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Failed,
                Detail = "Container rollout operation could not be read back."
            };
        }

        return IsHeldByAdmission(deploy)
            ? await RetryHeldRolloutAsync(childOperationId, deploy, cancellationToken).ConfigureAwait(false)
            : ObservedStep(childOperationId, deploy);
    }

    private async Task<CoordinatedStepResult> RetryHeldRolloutAsync(
        string childOperationId,
        WorkflowOperationRecord deploy,
        CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow - deploy.CreatedAt >= AdmissionHoldLimit)
        {
            return new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Failed,
                ChildOperationId = childOperationId,
                Detail = $"Container rollout was not admitted within {AdmissionHoldLimit.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} minutes: {DescribeAdmissionHold(deploy)}"
            };
        }

        WorkflowOperationRecord retried;
        try
        {
            retried = await deployService.SubmitAsync(
                    childOperationId,
                    deploy.Audit.RequestedBy,
                    "Coordinated release retrying the container rollout held by deploy admission.",
                    cancellationToken)
                .ConfigureAwait(false) ?? deploy;
        }
        // Admission can be busy with another deploy for a moment, so a refused retry waits for
        // the hold limit instead of unwinding the release.
        catch (Exception ex) when (ex is ResourceConflictException or HumanApprovalRequiredException)
        {
            return new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Pending,
                ChildOperationId = childOperationId,
                Detail = $"Container rollout is held before submission and will be retried: {ex.Message}"
            };
        }

        return ObservedStep(childOperationId, retried);
    }

    private static CoordinatedStepResult ObservedStep(string childOperationId, WorkflowOperationRecord deploy)
        => new()
        {
            Outcome = MapOutcome(deploy),
            ChildOperationId = childOperationId,
            Detail = DescribeUnsubmitted(deploy) ?? deploy.CurrentPhase,
            ObservedRevision = deploy.ObservedState,
            ExpectedRevision = deploy.Deploy?.CurrentRevision,
            WithdrawnBeforeSubmission = deploy is
            {
                Status: WorkflowOperationStatus.RolledBack,
                CurrentPhase: DeployWorkflowService.WithdrawnBeforeSubmissionPhase,
                ProviderOperationId: null
            }
        };

    public async Task<CoordinatedStepResult> RollbackAsync(
        string childOperationId,
        CancellationToken cancellationToken = default)
    {
        var request = new RollbackRequest(childOperationId, RequestedBy: null, "Coordinated rollback unwinding the container rollout.");
        var attempt = await deployService.AttemptRollbackAsync(request, cancellationToken).ConfigureAwait(false);
        if (attempt.Outcome == RollbackRequestOutcome.LostRace)
        {
            // A timeout is transient, so the coordinated release repeats the request on its own retry limit.
            throw new TimeoutException($"Timed out requesting rollback on container rollout '{childOperationId}' while it kept changing state.");
        }

        return new CoordinatedStepResult
        {
            Outcome = attempt.Operation is { } deploy ? MapOutcome(deploy) : CoordinatedStepOutcome.Failed,
            ChildOperationId = childOperationId,
            Detail = attempt.Operation is null
                ? "Container rollout rollback request could not be read back."
                : attempt.Operation.CurrentPhase,
            ObservedRevision = attempt.Operation?.ObservedState,
            ExpectedRevision = attempt.Operation?.Deploy?.CurrentRevision,
            RollbackRefused = attempt.Outcome == RollbackRequestOutcome.Refused
        };
    }

    private static CoordinatedStepOutcome MapOutcome(WorkflowOperationRecord deploy) => deploy.Status switch
    {
        WorkflowOperationStatus.Succeeded => CoordinatedStepOutcome.Succeeded,
        WorkflowOperationStatus.Reconciling when deploy.Deploy?.Protection != null => CoordinatedStepOutcome.Observing,
        WorkflowOperationStatus.RolledBack => CoordinatedStepOutcome.RolledBack,
        WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired => CoordinatedStepOutcome.Failed,
        // Submission refuses a plan with blocking reasons, approved or not, so waiting on it would hold the
        // release open indefinitely.
        _ when IsBlockedPlan(deploy) => CoordinatedStepOutcome.Failed,
        _ => CoordinatedStepOutcome.Pending
    };

    private static string? DescribeUnsubmitted(WorkflowOperationRecord deploy)
    {
        if (IsBlockedPlan(deploy))
        {
            return $"Container rollout cannot be submitted: {string.Join(" ", deploy.BlockingReasons)}";
        }

        return IsHeldByAdmission(deploy)
            ? $"Container rollout is held before submission and will be retried: {DescribeAdmissionHold(deploy)}"
            : null;
    }

    private static bool IsBlockedPlan(WorkflowOperationRecord deploy)
        => deploy.Status is WorkflowOperationStatus.Planned or WorkflowOperationStatus.AwaitingApproval &&
           deploy.BlockingReasons.Count > 0;

    // The coordinated child is always created for immediate submission, so a planned child without
    // blocking reasons was held by deploy admission, such as a firing deployment alarm, which can clear.
    private static bool IsHeldByAdmission(WorkflowOperationRecord deploy)
        => deploy.Status == WorkflowOperationStatus.Planned && deploy.BlockingReasons.Count == 0;

    private static string DescribeAdmissionHold(WorkflowOperationRecord deploy)
        => deploy.ErrorMessage
           ?? (deploy.Warnings.Count > 0 ? string.Join(" ", deploy.Warnings) : "Deploy admission refused the rollout.");
}

internal sealed class CoordinatedMetadataStepExecutor(
    MetadataReleaseControlService metadataControlService,
    IMetadataReleaseOperationReconciler metadataReconciler,
    IEnumerable<IWorkflowOperationStore> workflowStores) : ICoordinatedMetadataStepExecutor
{
    private readonly IWorkflowOperationStore? _workflowStore = workflowStores.FirstOrDefault();

    public async Task<CoordinatedStepResult> StartAsync(
        CoordinatedReleaseContext context,
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        WorkflowOperationRecord metadata;
        try
        {
            metadata = await metadataControlService.CreateAsync(
                    context.MetadataPlan,
                    operation.Audit.RequestedBy,
                    $"Coordinated release {operation.OperationId} DB schema + metadata activation.",
                    idempotencyKey: $"{operation.OperationId}-metadata",
                    correlationId: operation.Audit.CorrelationId,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            return new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Failed,
                Detail = $"Metadata/schema validation failed: {ex.Message}"
            };
        }

        return new CoordinatedStepResult
        {
            Outcome = MapOutcome(metadata.Status),
            ChildOperationId = metadata.OperationId,
            Detail = metadata.CurrentPhase ?? "Metadata/schema lifecycle submitted."
        };
    }

    public async Task<CoordinatedStepResult> ObserveAsync(string childOperationId, CancellationToken cancellationToken = default)
    {
        if (_workflowStore is null)
        {
            return new CoordinatedStepResult { Outcome = CoordinatedStepOutcome.Pending };
        }

        // Drive the metadata-release lifecycle forward one stage per observe so the coordinated
        // conductor doesn't depend on the metadata background loop timing.
        await metadataReconciler.ReconcileMetadataReleaseAsync(childOperationId, cancellationToken).ConfigureAwait(false);
        var metadata = await _workflowStore.GetAsync(childOperationId, cancellationToken).ConfigureAwait(false);
        if (metadata is null)
        {
            return new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Failed,
                Detail = "Metadata/schema operation could not be read back."
            };
        }

        return new CoordinatedStepResult
        {
            Outcome = MapOutcome(metadata.Status),
            ChildOperationId = childOperationId,
            Detail = metadata.CurrentPhase,
            ObservedRevision = metadata.MetadataRelease?.PriorRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    public async Task RollbackAsync(string childOperationId, CancellationToken cancellationToken = default)
    {
        if (_workflowStore is null)
        {
            return;
        }

        if (!await TryClaimRollbackAsync(childOperationId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await metadataReconciler.ReconcileMetadataReleaseAsync(childOperationId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryClaimRollbackAsync(string childOperationId, CancellationToken cancellationToken)
    {
        // Flip the metadata operation into RollbackRequested using optimistic concurrency so it
        // reactivates the prior revision and executes the inverse script without clobbering updates.
        // A failed child is claimed too: settling it as rolled back is what lets the container unwind.
        const int maxClaimAttempts = 5;
        for (var attempt = 0; attempt < maxClaimAttempts; attempt++)
        {
            var metadata = await _workflowStore!.GetAsync(childOperationId, cancellationToken).ConfigureAwait(false);
            if (metadata is null || metadata.MetadataRelease is null
                || metadata.Status == WorkflowOperationStatus.ManualInterventionRequired)
            {
                return false;
            }

            if (metadata.Status is WorkflowOperationStatus.RolledBack or WorkflowOperationStatus.RollbackRequested)
            {
                return true;
            }

            var rollbackRequested = metadata with
            {
                Status = WorkflowOperationStatus.RollbackRequested,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = null,
                CurrentPhase = "Coordinated rollback unwinding the metadata/schema step.",
                MetadataRelease = metadata.MetadataRelease with { CurrentStage = MetadataReleaseStage.RollbackRequested }
            };
            if (await _workflowStore.TrySetAsync(rollbackRequested, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        throw new TimeoutException($"Timed out requesting rollback on metadata release '{childOperationId}' after {maxClaimAttempts} version conflicts.");
    }

    private static CoordinatedStepOutcome MapOutcome(WorkflowOperationStatus status) => status switch
    {
        WorkflowOperationStatus.Succeeded => CoordinatedStepOutcome.Succeeded,
        WorkflowOperationStatus.RolledBack => CoordinatedStepOutcome.RolledBack,
        WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired => CoordinatedStepOutcome.Failed,
        _ => CoordinatedStepOutcome.Pending
    };
}
