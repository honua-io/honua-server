// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal static class PlatformConvergenceKey
{
    internal static async Task<string?> ResolveAsync(
        DeployWorkflowService workflows, string version, string targetId, DeployTargetKind targetKind,
        string? servingIncarnation, WorkflowOperationRecord? lastDeployment, CancellationToken cancellationToken)
    {
        if (targetKind == DeployTargetKind.LocalCompose)
        {
            // The replacement container can appear before the restore child succeeds.
            var owner = await workflows.GetAsync(RestoreDeployAdmission.CellOwnerId, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(owner?.CurrentPhase))
            {
                var activeRestore = await workflows.GetAsync(owner.CurrentPhase, cancellationToken).ConfigureAwait(false);
                if (activeRestore?.Kind != WorkflowOperationKind.PreMigrationRestore ||
                    activeRestore.Status is not (WorkflowOperationStatus.Succeeded or WorkflowOperationStatus.Failed))
                    return null;
            }
        }

        string? restoredDeployId = null;
        if (lastDeployment is not null && !string.IsNullOrWhiteSpace(lastDeployment.Deploy?.PreMigrationBackupId))
        {
            var restore = string.IsNullOrWhiteSpace(lastDeployment.Audit.IdempotencyKey)
                ? null
                : await workflows.GetAsync(lastDeployment.Audit.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            var matches = restore?.Kind == WorkflowOperationKind.PreMigrationRestore
                && string.Equals(restore.PreMigrationRestore?.DeployOperationId, lastDeployment.OperationId, StringComparison.Ordinal);
            if (matches)
            {
                if (restore!.Status != WorkflowOperationStatus.Succeeded) return null;
                restoredDeployId = lastDeployment.OperationId;
            }
            else if (targetKind == DeployTargetKind.LocalCompose)
            {
                // Compose backup-bearing deploys always run through a durable restore wrapper.
                return null;
            }
            else
            {
                // A compatible remote rollback can complete directly without a restore wrapper.
                // Its successful deploy still starts a fresh convergence epoch.
                restoredDeployId = lastDeployment.OperationId;
            }
        }

        var incarnationSuffix = servingIncarnation is null ? string.Empty : ":" + servingIncarnation;
        var key = $"converge:{version}:{targetId}{incarnationSuffix}";
        var baseKey = restoredDeployId is null ? key : $"{key}:after:{restoredDeployId}";
        return await AdvancePastUncompletedAsync(workflows, baseKey, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> AdvancePastUncompletedAsync(
        DeployWorkflowService workflows, string baseKey, CancellationToken cancellationToken)
    {
        const int maxPriorLookups = 32;
        var candidate = baseKey;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Count < maxPriorLookups && visited.Add(candidate))
        {
            var prior = await workflows.GetAsync(DeployWorkflowService.CreateOperationId(candidate), cancellationToken)
                .ConfigureAwait(false);
            if (prior?.Kind != WorkflowOperationKind.Deploy || !EndedWithoutTheRelease(prior.Status))
            {
                return candidate;
            }

            candidate = $"{baseKey}:after:{prior.OperationId}";
        }

        return candidate;
    }

    private static bool EndedWithoutTheRelease(WorkflowOperationStatus status)
        => status is WorkflowOperationStatus.Failed
            or WorkflowOperationStatus.RolledBack
            or WorkflowOperationStatus.ManualInterventionRequired;
}
