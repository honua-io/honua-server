// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;

namespace Honua.ControlPlane;

internal sealed partial class DurableRestoreWorker
{
    internal const string ReturningConnectionPhase = "returning-connection";
    private const string AttentionPhase = "Restore requires operator attention.";

    private sealed record RestoreFailure(string Code, string FailedStep)
    {
        public static RestoreFailure From(RestoreCompletion completion)
            => new(completion.Code ?? PreMigrationRestoreCodes.RestoreIncomplete, completion.Message ?? AttentionPhase);
    }

    private Task FailAsync(WorkflowOperationRecord record, string code, CancellationToken cancellationToken)
        => FailAsync(record, new RestoreFailure(code, AttentionPhase), cancellationToken);

    private Task FailAsync(WorkflowOperationRecord record, RestoreFailure failure, CancellationToken cancellationToken)
        => record.PreMigrationRestore switch
        {
            { Phase: ReturningConnectionPhase } checkpoint => WriteFinishAsync(
                ConnectionNotReturned(record, $"It was last pointed at the restored database '{checkpoint.RestoredInstanceId}'."),
                cancellationToken),
            { OriginalHost: not null } => SettleChangedConnectionAsync(record, failure, cancellationToken),
            _ => WriteFinishAsync(Failed(record, failure), cancellationToken)
        };

    // The connection has to name the database that the image left in service can read, so the outcome of the
    // prior-image deployment decides whether the change is undone.
    private async Task SettleChangedConnectionAsync(WorkflowOperationRecord record, RestoreFailure failure, CancellationToken cancellationToken)
    {
        var checkpoint = record.PreMigrationRestore!;
        var deployment = string.IsNullOrWhiteSpace(checkpoint.DeployOperationId)
            ? null
            : await store.GetAsync(checkpoint.DeployOperationId, cancellationToken).ConfigureAwait(false);
        var restoredDatabase = $"The connection was last pointed at the restored database '{checkpoint.RestoredInstanceId}'";
        switch (deployment?.Status)
        {
            case WorkflowOperationStatus.Submitted or WorkflowOperationStatus.Reconciling or WorkflowOperationStatus.RollbackRequested:
                // A later pass settles the restore once the deployment has ended.
                return;
            case WorkflowOperationStatus.Succeeded:
                await WriteFinishAsync(Failed(record, failure with
                {
                    FailedStep = $"{failure.FailedStep} {restoredDatabase}, which the prior image uses."
                }), cancellationToken).ConfigureAwait(false);
                return;
            case WorkflowOperationStatus.ManualInterventionRequired:
                await WriteFinishAsync(Failed(record, failure with
                {
                    FailedStep = $"{failure.FailedStep} {restoredDatabase}. Confirm which image is in service before you change it."
                }) with
                { Status = WorkflowOperationStatus.ManualInterventionRequired }, cancellationToken).ConfigureAwait(false);
                return;
            default:
                await CheckpointReturnAsync(record, failure, cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    // The return is its own durable phase, so a restart continues it and never resumes the failed restore.
    private Task<bool> CheckpointReturnAsync(WorkflowOperationRecord record, RestoreFailure failure, CancellationToken cancellationToken)
        => store.TrySetAsync(record with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            TransientFailureSince = null,
            CurrentPhase = $"{failure.FailedStep} Returning the connection to the original database.",
            PreMigrationRestore = record.PreMigrationRestore! with
            {
                Phase = ReturningConnectionPhase,
                FailureCode = failure.Code,
                FailedStep = failure.FailedStep
            }
        }, cancellationToken: cancellationToken);

    private async Task ReturnConnectionAsync(WorkflowOperationRecord record, CancellationToken cancellationToken)
    {
        var checkpoint = record.PreMigrationRestore!;
        var restored = checkpoint.RestoredInstanceId;
        var finished = await verifier.ConnectionReturn.ReturnAsync(checkpoint, cancellationToken).ConfigureAwait(false) switch
        {
            ConnectionReturnOutcome.NamesOriginal => Failed(record, StoredFailure(checkpoint) with
            {
                FailedStep = $"{checkpoint.FailedStep} The connection names the original database '{OriginalDatabase(checkpoint)}' again. "
                    + $"Replace tasks that started while it named the restored database '{restored}'."
            }),
            ConnectionReturnOutcome.NamesRestored => ConnectionNotReturned(record, $"It still names the restored database '{restored}'."),
            ConnectionReturnOutcome.NamesAnother => ConnectionNotReturned(record, "It names a database that this restore did not select, so it was left unchanged."),
            _ => ConnectionNotReturned(record, $"It could not be read and was last pointed at the restored database '{restored}'.")
        };
        await WriteFinishAsync(finished, cancellationToken).ConfigureAwait(false);
    }

    private static WorkflowOperationRecord ConnectionNotReturned(WorkflowOperationRecord record, string databaseInService)
    {
        var checkpoint = record.PreMigrationRestore!;
        return Failed(record, StoredFailure(checkpoint) with
        {
            FailedStep = $"{checkpoint.FailedStep} The connection could not be returned to the original database "
                + $"'{OriginalDatabase(checkpoint)}'. {databaseInService}"
        }) with
        { Status = WorkflowOperationStatus.ManualInterventionRequired };
    }

    private static RestoreFailure StoredFailure(PreMigrationRestoreContext checkpoint)
        => new(checkpoint.FailureCode ?? PreMigrationRestoreCodes.RestoreIncomplete, checkpoint.FailedStep ?? AttentionPhase);

    private static string OriginalDatabase(PreMigrationRestoreContext checkpoint)
        => RestoredDatabaseHost.InstanceName(checkpoint.OriginalHost!);

    private static WorkflowOperationRecord Failed(WorkflowOperationRecord record, RestoreFailure failure)
        => record with
        {
            Status = WorkflowOperationStatus.Failed,
            CurrentPhase = failure.FailedStep,
            ErrorMessage = failure.Code
        };
}
