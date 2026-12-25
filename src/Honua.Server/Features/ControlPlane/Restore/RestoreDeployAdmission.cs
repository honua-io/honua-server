// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed class RestoreDeployAdmission : IAsyncDisposable
{
    internal const string CellOwnerId = "restore-cell-exclusive-owner";
    internal const string RdsRefusedPhase = "rds-refused";
    internal const string ReleaseCellAction = "release-cell";
    private const string FencingRestoreKey = "fencing-restore";
    internal static readonly TimeSpan OwnerRetention = TimeSpan.FromDays(365);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly Action<ILogger, string, Exception?> FailedOwnerReleased = LoggerMessage.Define<string>(
        LogLevel.Information, new EventId(9583, "FailedRestoreOwnerReleased"),
        "Released failed restore owner {RestoreOperationId}.");
    private readonly IWorkflowOperationStore _store;
    private readonly string _leaseOwner;
    private readonly string _leaseKey;
    private readonly CancellationTokenSource _cancellation;
    private readonly Task _renewal;

    private RestoreDeployAdmission(IWorkflowOperationStore store, string leaseKey, string leaseOwner, CancellationToken cancellationToken)
    {
        _store = store;
        _leaseOwner = leaseOwner;
        _leaseKey = leaseKey;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _renewal = RenewAsync();
    }

    internal CancellationToken Token => _cancellation.Token;

    internal static async Task<RestoreDeployAdmission> AcquireAsync(IWorkflowOperationStore store, string workflowId, string? restoreOwnerId, bool allowRestorePromotion, CancellationToken cancellationToken, ILogger? logger = null)
    {
        var leaseOwner = $"deploy-admission:{Guid.NewGuid():N}";
        if (!await store.TryAcquireLeaseAsync(CellOwnerId, leaseOwner, Lease, cancellationToken).ConfigureAwait(false))
            throw new ResourceConflictException("Deploy admission is busy with a restore or another deploy.");
        var admission = new RestoreDeployAdmission(store, CellOwnerId, leaseOwner, cancellationToken);
        try
        {
            var owner = await store.GetAsync(CellOwnerId, admission.Token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(owner?.CurrentPhase))
            {
                var restore = await store.GetAsync(owner.CurrentPhase, admission.Token).ConfigureAwait(false);
                if (await CanReleaseOwnerAsync(store, restore, admission.Token).ConfigureAwait(false))
                {
                    // Completion can race another lease holder. Clear only a durably terminal owner,
                    // under the same lease, and fail closed if the versioned write loses a race.
                    if (!await store.TrySetAsync(owner with { CurrentPhase = null, UpdatedAt = DateTimeOffset.UtcNow },
                            OwnerRetention, admission.Token).ConfigureAwait(false))
                        throw new ResourceConflictException("Restore owner cleanup must be retried.");
                    if (EndedUnsuccessfully(restore))
                        LogFailedOwnerReleased(logger, restore.OperationId);
                }
                else
                {
                    var checkpoint = restore?.PreMigrationRestore;
                    if ((!allowRestorePromotion && !string.Equals(owner.CurrentPhase, restoreOwnerId, StringComparison.Ordinal)) ||
                        checkpoint?.Phase is not ("awaiting-deploy" or "awaiting-compatible-deploy" or "awaiting-local-deploy") ||
                        !string.Equals(checkpoint.DeployOperationId, workflowId, StringComparison.Ordinal))
                        throw CellFenced(owner.CurrentPhase, restore);
                }

            }
            return admission;
        }
        catch
        {
            await admission.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static bool IsCellFence(ResourceConflictException exception) => exception.Data.Contains(FencingRestoreKey);

    internal static bool IsReleasedByOperator(WorkflowOperationRecord operation)
        => operation.Audit.DeployHumanApproval?.Action == ReleaseCellAction;

    internal static bool EndedUnsuccessfully([NotNullWhen(true)] WorkflowOperationRecord? operation)
        => operation?.Status is WorkflowOperationStatus.Failed or WorkflowOperationStatus.ManualInterventionRequired;

    private static ResourceConflictException CellFenced(string restoreId, WorkflowOperationRecord? restore)
    {
        var exception = new ResourceConflictException(EndedUnsuccessfully(restore)
            ? $"Deploy admission is blocked by failed restore '{restoreId}'. Once the cell is quiet, release it with the {ReleaseCellAction} action on that operation."
            : $"Deploy admission is blocked by restore '{restoreId}' until it finishes.");
        exception.Data[FencingRestoreKey] = restoreId;
        return exception;
    }

    internal static void LogFailedOwnerReleased(ILogger? logger, string operationId)
    {
        if (logger is not null) FailedOwnerReleased(logger, operationId, null);
    }

    // A failed wrapper is insufficient when its child may still be changing the substrate.
    // Missing records and interrupted provider submissions remain fenced for investigation.
    // Every provider submission checkpoints a later phase or a child id first, so a restore that
    // failed while still "acting" with no child never reached a provider. A database restore the
    // provider refused before creating anything is checkpointed as refused and is equally quiet.
    // Any other failed restore stays fenced until an operator confirms the cell is quiet and releases it.
    internal static async Task<bool> CanReleaseOwnerAsync(
        IWorkflowOperationStore store, WorkflowOperationRecord? operation, CancellationToken cancellationToken)
    {
        if (operation?.Kind != WorkflowOperationKind.PreMigrationRestore) return false;
        if (operation.Status == WorkflowOperationStatus.Succeeded) return true;
        if (!EndedUnsuccessfully(operation)) return false;
        if (IsReleasedByOperator(operation)) return true;
        if (operation.Status == WorkflowOperationStatus.ManualInterventionRequired) return false;
        if (operation.PreMigrationRestore is not { } checkpoint) return false;
        if (string.IsNullOrWhiteSpace(checkpoint.DeployOperationId)) return checkpoint.Phase is "queued" or "acting" or RdsRefusedPhase;
        var child = await store.GetAsync(checkpoint.DeployOperationId, cancellationToken).ConfigureAwait(false);
        // Remote providers can keep executing after a failed response; their terminal records
        // alone do not establish quiescence. Automatic failure recovery is local Compose only.
        return child?.Kind == WorkflowOperationKind.Deploy && child.Deploy?.TargetKind == DeployTargetKind.LocalCompose &&
            child.Status is WorkflowOperationStatus.Succeeded or WorkflowOperationStatus.Failed or WorkflowOperationStatus.RolledBack;
    }

    internal static async Task<RestoreDeployAdmission> AcquireWorkflowAsync(IWorkflowOperationStore store, string workflowId, CancellationToken cancellationToken)
    {
        var leaseOwner = $"deploy-submission:{Guid.NewGuid():N}";
        if (!await store.TryAcquireLeaseAsync(workflowId, leaseOwner, Lease, cancellationToken).ConfigureAwait(false))
            throw new ResourceConflictException("Deploy submission is being reconciled.");
        return new RestoreDeployAdmission(store, workflowId, leaseOwner, cancellationToken);
    }

    private async Task RenewAsync()
    {
        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), _cancellation.Token).ConfigureAwait(false);
                if (!await _store.RenewLeaseAsync(_leaseKey, _leaseOwner, Lease, _cancellation.Token).ConfigureAwait(false))
                {
                    await _cancellation.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // Expected when the admission lease is disposed or cancelled while renewing.
            return;
        }
        catch (Exception)
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cancellation.CancelAsync().ConfigureAwait(false);
        await _renewal.ConfigureAwait(false);
        await _store.ReleaseLeaseAsync(_leaseKey, _leaseOwner, CancellationToken.None).ConfigureAwait(false);
        _cancellation.Dispose();
    }
}
