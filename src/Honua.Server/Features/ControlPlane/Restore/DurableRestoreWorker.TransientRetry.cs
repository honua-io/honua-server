// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;

namespace Honua.ControlPlane;

internal sealed partial class DurableRestoreWorker
{
    private async Task HandleReconcileExceptionAsync(string id, Exception ex)
    {
        Log.ReconcileFailed(logger, ex.GetType().Name);
        var record = await store.GetAsync(id, CancellationToken.None).ConfigureAwait(false);
        if (record is null || IsSettled(record))
        {
            return;
        }

        // The cell stays claimed while a restore waits, so the retries are bounded. A queued restore has
        // changed nothing yet and fails at once.
        if (record.PreMigrationRestore?.Phase is "awaiting-local-deploy"
                or "awaiting-rds"
                or "awaiting-compatible-deploy"
                or "awaiting-deploy"
                or ReturningConnectionPhase
            && ReleaseReconciliationTransientErrors.MayRetry(ex, record))
        {
            await ReleaseReconciliationTransientErrors.RecordDeferralAsync(store, record, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await FailAsync(record, new RestoreFailure(PreMigrationRestoreCodes.ProviderFailed,
            "A step of the restore ended with an error."), CancellationToken.None).ConfigureAwait(false);
    }

    private static bool IsSettled(WorkflowOperationRecord record)
        => record.Status is WorkflowOperationStatus.Succeeded
            or WorkflowOperationStatus.Failed
            or WorkflowOperationStatus.ManualInterventionRequired;

    private async Task ClearTransientFailureAsync(string id)
    {
        try
        {
            var record = await store.GetAsync(id, CancellationToken.None).ConfigureAwait(false);
            if (record is { TransientFailureSince: not null } && !IsSettled(record))
            {
                await store.TrySetAsync(record with { TransientFailureSince = null }).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ReleaseReconciliationTransientErrors.IsTransient(ex))
        {
            Log.ReconcileFailed(logger, ex.GetType().Name);
        }
    }
}
