// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Styling.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Operations;

// A style preset proposal whose target layer or before/after style moved can never be approved: the system
// rejects it with the re-proposal reason so it leaves Approvals and tells the caller to propose again.
internal sealed class StylePresetProposalSettlement(IServiceProvider services) : IOperationProposalSettlement
{
    public async Task<OperationProposal> SettleAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (await StylePresetProposalFreshness.ReadPinStateAsync(proposal, services, cancellationToken).ConfigureAwait(false)
            != StylePresetPinState.Stale
            || services.GetService<IOperationGateway>() is not { } gateway)
        {
            return proposal;
        }

        try
        {
            return await gateway.RejectProposalAsync(
                    proposal.ProposalId,
                    OperationSystemActors.StyleTargetGuard,
                    StylePresetProposalTargetChanged.ProposalReason,
                    cancellationToken)
                .ConfigureAwait(false) ?? proposal;
        }
        catch (InvalidOperationException)
        {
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

internal sealed class CompositeOperationProposalSettlement(IServiceProvider services) : IOperationProposalSettlement
{
    private readonly ServicePublishProposalSettlement _publish = new(services);
    private readonly StylePresetProposalSettlement _stylePreset = new(services);

    public async Task<OperationProposal> SettleAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
    {
        var settled = await _publish.SettleAsync(proposal, cancellationToken).ConfigureAwait(false);
        return await _stylePreset.SettleAsync(settled, cancellationToken).ConfigureAwait(false);
    }
}
