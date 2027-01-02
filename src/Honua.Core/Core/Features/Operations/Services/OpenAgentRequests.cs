// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;

namespace Honua.Core.Features.Operations.Services;

internal sealed record AgentRequestIdentity
{
    public required string OperationId { get; init; }

    public string? TenantId { get; init; }

    public string? SubmittedBy { get; init; }

    public required string RequestHash { get; init; }
}

// Finds the request that an agent has filed before and that is still open, so a repeated call stores no second one.
internal sealed class OpenAgentRequests(
    IOperationInstanceStore instances,
    IOperationApprovalBridge approvals)
{
    internal async Task<OperationHandle?> FindAsync(AgentRequestIdentity request, CancellationToken cancellationToken)
    {
        var binding = OperationEnvelopeFactory.RequestBinding(request.RequestHash);
        var active = await instances.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        foreach (var candidate in active.Where(candidate => candidate.ProposalId is not null
            && candidate.OperationId == request.OperationId
            && candidate.TenantId == request.TenantId
            && candidate.SubmittedBy == request.SubmittedBy
            && candidate.EvidenceRefs.Contains(binding, StringComparer.Ordinal)))
        {
            if (candidate.Status != OperationHandleStatus.RequiresApproval
                || await approvals.IsOpenAsync(candidate.ProposalId!, cancellationToken).ConfigureAwait(false))
            {
                return candidate;
            }
        }

        return null;
    }
}
