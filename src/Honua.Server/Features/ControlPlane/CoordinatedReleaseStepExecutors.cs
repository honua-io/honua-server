// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed class CoordinatedContainerStepExecutor(
    DeployWorkflowService deployService,
    IWorkflowOperationReconciler deployReconciler,
    IEnumerable<IWorkflowOperationStore> workflowStores) : ICoordinatedContainerStepExecutor
{
    private readonly IWorkflowOperationStore? _workflowStore = workflowStores.FirstOrDefault();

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
            Detail = DescribeBlockedPlan(deploy) ?? deploy.CurrentPhase ?? "Container rollout submitted.",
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

        return new CoordinatedStepResult
        {
            Outcome = MapOutcome(deploy),
            ChildOperationId = childOperationId,
            Detail = DescribeBlockedPlan(deploy) ?? deploy.CurrentPhase,
            ObservedRevision = deploy.ObservedState,
            ExpectedRevision = deploy.Deploy?.CurrentRevision
        };
    }

    public async Task<CoordinatedStepResult> RollbackAsync(
        string childOperationId,
        CancellationToken cancellationToken = default)
    {
        var deploy = await deployService.RequestRollbackAsync(
                childOperationId,
                requestedBy: null,
                reason: "Coordinated rollback unwinding the container rollout.",
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return deploy is null
            ? new CoordinatedStepResult
            {
                Outcome = CoordinatedStepOutcome.Failed,
                ChildOperationId = childOperationId,
                Detail = "Container rollout rollback request could not be read back."
            }
            : new CoordinatedStepResult
            {
                Outcome = MapOutcome(deploy),
                ChildOperationId = childOperationId,
                Detail = deploy.CurrentPhase,
                ObservedRevision = deploy.ObservedState,
                ExpectedRevision = deploy.Deploy?.CurrentRevision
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

    private static string? DescribeBlockedPlan(WorkflowOperationRecord deploy)
        => IsBlockedPlan(deploy)
            ? $"Container rollout cannot be submitted: {string.Join(" ", deploy.BlockingReasons)}"
            : null;

    private static bool IsBlockedPlan(WorkflowOperationRecord deploy)
        => deploy.Status is WorkflowOperationStatus.Planned or WorkflowOperationStatus.AwaitingApproval &&
           deploy.BlockingReasons.Count > 0;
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

        var metadata = await _workflowStore.GetAsync(childOperationId, cancellationToken).ConfigureAwait(false);
        if (metadata is null || metadata.MetadataRelease is null)
        {
            return;
        }

        // Flip the metadata operation into RollbackRequested and drive its reconciler so it reactivates
        // the prior revision and executes the reversible inverse script. Idempotent.
        if (metadata.Status is not (WorkflowOperationStatus.RolledBack or WorkflowOperationStatus.RollbackRequested))
        {
            var rollbackRequested = metadata with
            {
                Status = WorkflowOperationStatus.RollbackRequested,
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Coordinated rollback unwinding the metadata/schema step.",
                MetadataRelease = metadata.MetadataRelease with { CurrentStage = MetadataReleaseStage.RollbackRequested }
            };
            await _workflowStore.SetAsync(rollbackRequested, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await metadataReconciler.ReconcileMetadataReleaseAsync(childOperationId, cancellationToken).ConfigureAwait(false);
    }

    private static CoordinatedStepOutcome MapOutcome(WorkflowOperationStatus status) => status switch
    {
        WorkflowOperationStatus.Succeeded => CoordinatedStepOutcome.Succeeded,
        WorkflowOperationStatus.RolledBack => CoordinatedStepOutcome.RolledBack,
        WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired => CoordinatedStepOutcome.Failed,
        _ => CoordinatedStepOutcome.Pending
    };
}
