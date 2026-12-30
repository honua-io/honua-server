// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;

namespace Honua.Core.Features.Operations.Services;

internal sealed record AgentRequestIdentity(string OperationId, string? TenantId, string? SubmittedBy, string RequestHash);

// Finds the request that an agent has filed before and that is still open, so a repeated call stores no second one.
internal sealed class OpenAgentRequests(
    IOperationInstanceStore instances,
    IOperationApprovalBridge approvals,
    TimeProvider clock)
{
    private static readonly TimeSpan TurnDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TurnRetryDelay = TimeSpan.FromMilliseconds(100);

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

    // Two equal calls at the same moment take turns, so the second one finds what the first one filed.
    internal async Task<IAsyncDisposable?> TakeTurnAsync(string requestHash, CancellationToken cancellationToken)
    {
        var leaseId = "same-request:" + requestHash;
        var owner = Guid.NewGuid().ToString("N");
        var giveUpAt = clock.GetUtcNow() + TurnTimeout;
        while (!await instances.TryAcquireLeaseAsync(leaseId, owner, TurnDuration, cancellationToken).ConfigureAwait(false))
        {
            if (clock.GetUtcNow() >= giveUpAt)
            {
                return null;
            }

            await Task.Delay(TurnRetryDelay, clock, cancellationToken).ConfigureAwait(false);
        }

        return new Turn(instances, leaseId, owner);
    }

    private sealed record Turn(IOperationInstanceStore Instances, string LeaseId, string Owner) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
            => await Instances.ReleaseLeaseAsync(LeaseId, Owner, CancellationToken.None).ConfigureAwait(false);
    }
}
