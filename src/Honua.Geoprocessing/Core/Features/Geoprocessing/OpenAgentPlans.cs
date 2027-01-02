// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Security;

namespace Honua.Geoprocessing;

// Finds the proposal that an agent has filed before for the same plan and that is still open,
// so a repeated call stores no second one.
internal sealed class OpenAgentPlans(IOperationProposalStore proposals, IOperationInstanceStore instances, TimeProvider clock)
{
    internal async Task<SameRequestTurn> TakeTurnAsync(GeoprocessExecutionPayload payload, CancellationToken cancellationToken)
    {
        var turnKey = JobOwnershipSecurity.CreateOwnerScopedKey(
            GeoprocessingJobService.CreateRequestFingerprint(payload.Plan),
            payload.RequestedBy,
            payload.SubmitterSecurityContext?.TenantId)!;
        return await new SameRequestTurns(instances, clock).TakeAsync(turnKey, cancellationToken).ConfigureAwait(false)
            ?? throw new GeoprocessingPreconditionFailedException(SameRequestTurns.TakenReason);
    }

    internal async Task<string?> FindAsync(GeoprocessExecutionPayload payload, CancellationToken cancellationToken)
    {
        var fingerprint = GeoprocessingJobService.CreateRequestFingerprint(payload.Plan);
        var active = await proposals.ListActiveAsync(OperationClass.Geoprocess, cancellationToken).ConfigureAwait(false);
        return active.FirstOrDefault(candidate =>
            string.Equals(candidate.RequestedBy, payload.RequestedBy, StringComparison.Ordinal)
            && candidate.Audit.IdempotencyKey is null
            && string.Equals(candidate.IdempotencyRequestFingerprint, fingerprint, StringComparison.Ordinal)
            && IsOpen(candidate)
            && GeoprocessExecutionPayload.Parse(candidate.Plan.ExecutionPayload) is { } filed
            && string.Equals(filed.SubmitterSecurityContext?.TenantId, payload.SubmitterSecurityContext?.TenantId, StringComparison.Ordinal)
            && SameMetadata(filed.Metadata, payload.Metadata))?.ProposalId;
    }

    // A Planned proposal never reached a person, so it does not stand for the request.
    private bool IsOpen(OperationProposal proposal)
        => proposal.Status switch
        {
            OperationProposalStatus.Planned => false,
            OperationProposalStatus.AwaitingApproval => !OperationProposalApprovalWindow.IsElapsed(proposal, clock.GetUtcNow()),
            _ => !OperationProposalStatuses.HasEnded(proposal.Status),
        };

    private static bool SameMetadata(Dictionary<string, string>? filed, Dictionary<string, string>? requested)
        => (filed?.Count ?? 0) == (requested?.Count ?? 0)
            && (filed ?? []).All(entry => requested!.TryGetValue(entry.Key, out var value) && value == entry.Value);
}
