// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal enum RollbackRequestOutcome
{
    Accepted,

    // The operation is missing, already ended without a rollback, or has no backend that could perform one.
    Refused,

    // The deploy kept changing the record, so the request was never stored.
    LostRace
}

internal readonly record struct RollbackAttempt(RollbackRequestOutcome Outcome, WorkflowOperationRecord? Operation)
{
    public static RollbackAttempt LostRace => new(RollbackRequestOutcome.LostRace, null);

    public static RollbackAttempt Accepted(WorkflowOperationRecord? operation) => new(RollbackRequestOutcome.Accepted, operation);

    public static RollbackAttempt Refused(WorkflowOperationRecord? operation) => new(RollbackRequestOutcome.Refused, operation);
}

internal sealed record RollbackRequest(string OperationId, string? RequestedBy, string? Reason)
{
    public bool? ApprovedMetadataReleaseIsDataAffecting { get; init; }

    public bool? ApprovedMetadataReleaseRequiresApproval { get; init; }
}

internal sealed partial class DeployWorkflowService
{
    private const int MaxRollbackRequestAttempts = 5;

    public async Task<WorkflowOperationRecord?> RequestRollbackAsync(RollbackRequest request, CancellationToken cancellationToken = default)
    {
        var attempt = await AttemptRollbackAsync(request, cancellationToken).ConfigureAwait(false);
        return attempt.Outcome == RollbackRequestOutcome.LostRace
            ? throw new ResourceConflictException("The deploy kept changing state while the rollback was requested. Request the rollback again.")
            : attempt.Operation;
    }

    public async Task<RollbackAttempt> AttemptRollbackAsync(RollbackRequest request, CancellationToken cancellationToken)
    {
        EnsureDurableStoreConfigured();
        await using var admission = RestoreAdmissionEnabled
            ? await RestoreDeployAdmission.AcquireAsync(_workflowStore!, request.OperationId, null, false, cancellationToken, _logger).ConfigureAwait(false)
            : null;
        if (admission is not null) cancellationToken = admission.Token;

        for (var attempt = 0; attempt < MaxRollbackRequestAttempts; attempt++)
        {
            var result = await TryRequestRollbackAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.Outcome != RollbackRequestOutcome.LostRace)
            {
                return result;
            }
        }

        return RollbackAttempt.LostRace;
    }
}
