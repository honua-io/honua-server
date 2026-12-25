// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowService
{
    // A failed restore keeps the deploy cell fenced when its provider may still be working. Once an
    // operator has confirmed the cell is quiet, a human-approved release records that on the restore,
    // and the next deploy admission or restore claim clears the fence.
    public async Task<WorkflowOperationRecord?> ReleaseRestoreCellAsync(
        RestoreCellReleaseCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        EnsureDurableStoreConfigured();
        var restore = await _workflowStore!.GetAsync(command.RestoreOperationId, cancellationToken).ConfigureAwait(false);
        if (restore is null)
        {
            return null;
        }

        await EnsureCellReleasableAsync(restore, cancellationToken).ConfigureAwait(false);
        var approval = await VerifyManualApprovalAsync(restore, RestoreDeployAdmission.ReleaseCellAction, command.RequestedBy, cancellationToken)
            .ConfigureAwait(false);
        var released = restore with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = restore.Audit with
            {
                ApprovedBy = approval.ActorId,
                DeployHumanApproval = approval,
                Reason = command.Reason ?? restore.Audit.Reason
            }
        };
        // The cell owner still names this restore until the next admission reads the release, so both keep one retention.
        if (!await _workflowStore.TrySetAsync(released, RestoreDeployAdmission.OwnerRetention, cancellationToken).ConfigureAwait(false))
        {
            throw new ResourceConflictException("The restore changed while its release was being approved.");
        }

        return released with { Version = released.Version + 1 };
    }

    private async Task EnsureCellReleasableAsync(WorkflowOperationRecord restore, CancellationToken cancellationToken)
    {
        if (restore.Kind != WorkflowOperationKind.PreMigrationRestore || !RestoreDeployAdmission.EndedUnsuccessfully(restore))
        {
            throw new ResourceConflictException("Only a failed restore can be released.");
        }

        if (await HasRunningChildAsync(restore, cancellationToken).ConfigureAwait(false))
        {
            throw new ResourceConflictException("The restore's deployment is still running; wait for it to finish before releasing the cell.");
        }
    }

    private async Task<bool> HasRunningChildAsync(WorkflowOperationRecord restore, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(restore.PreMigrationRestore?.DeployOperationId))
        {
            return false;
        }

        var child = await _workflowStore!.GetAsync(restore.PreMigrationRestore.DeployOperationId, cancellationToken).ConfigureAwait(false);
        return child?.Status is WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling
            or WorkflowOperationStatus.RollbackRequested;
    }
}

internal sealed record RestoreCellReleaseCommand(string RestoreOperationId, string? RequestedBy, string? Reason);
