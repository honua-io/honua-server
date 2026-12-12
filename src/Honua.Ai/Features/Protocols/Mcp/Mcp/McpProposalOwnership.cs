// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Security;

namespace Honua.Ai.Protocols.Mcp;

internal static class McpProposalOwnership
{
    public static bool IsProposer(HttpContext context, ClaimsPrincipal principal, OperationProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(proposal);

        if (string.IsNullOrWhiteSpace(proposal.RequestedBy))
        {
            return false;
        }

        return Matches(proposal.RequestedBy, CanonicalSecurityActor.Resolve(principal)?.ActorId);
    }

    private static bool Matches(string requestedBy, string? candidate) =>
        !string.IsNullOrWhiteSpace(candidate)
        && string.Equals(requestedBy, candidate, StringComparison.Ordinal);
}
