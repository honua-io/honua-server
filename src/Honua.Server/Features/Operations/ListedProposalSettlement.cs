// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Operations;

internal static partial class ListedProposalSettlement
{
    internal static async Task<IReadOnlyList<OperationProposal>> KeepApprovableAsync(
        IEnumerable<OperationProposal> listed, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<IOperationProposalSettlement>() is null)
        {
            return listed.ToArray();
        }

        var kept = new List<OperationProposal>();
        foreach (var proposal in listed)
        {
            var settled = await SettleOrKeepAsync(proposal, services, cancellationToken).ConfigureAwait(false);
            if (settled.Status == proposal.Status)
            {
                kept.Add(settled);
            }
        }

        return kept;
    }

    // One proposal whose target cannot be read must not take the whole approval queue down with it.
    private static async Task<OperationProposal> SettleOrKeepAsync(
        OperationProposal proposal, IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            return await services.GetRequiredService<IOperationProposalSettlement>()
                .SettleAsync(proposal, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSettlementFailed(
                services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ListedProposalSettlement)),
                proposal.ProposalId,
                ex);
            return proposal;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check whether proposal {ProposalId} is still approvable")]
    private static partial void LogSettlementFailed(ILogger logger, string proposalId, Exception exception);
}
