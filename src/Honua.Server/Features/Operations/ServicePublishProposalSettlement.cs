// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Operations;

// A publish proposal whose service or folder changed can never be approved: the system rejects it with the
// re-proposal reason, so it leaves the approval queue and the agent reading it is told to propose again.
internal sealed class ServicePublishProposalSettlement(IServiceProvider services) : IOperationProposalSettlement
{
    public async Task<OperationProposal> SettleAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (await ServicePublishProposalFreshness.ReadPinStateAsync(proposal, services, cancellationToken).ConfigureAwait(false)
            != ServicePublishPinState.Stale
            || services.GetService<IOperationGateway>() is not { } gateway)
        {
            return proposal;
        }

        try
        {
            return await gateway.RejectProposalAsync(
                    proposal.ProposalId,
                    OperationSystemActors.PublicationTargetGuard,
                    LayerPublicationBaseChanged.ProposalReason,
                    cancellationToken)
                .ConfigureAwait(false) ?? proposal;
        }
        catch (InvalidOperationException)
        {
            // Someone resolved it first: report what they decided. Any other failure is not swallowed.
            var current = await services.GetRequiredService<IOperationProposalStore>()
                .GetAsync(proposal.ProposalId, cancellationToken).ConfigureAwait(false);
            if (current is null || current.Status == OperationProposalStatus.AwaitingApproval)
            {
                throw;
            }

            return current;
        }
    }
}
