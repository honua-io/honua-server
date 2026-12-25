// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;

namespace Honua.Infrastructure.Security;

// The rows a proposed call imports, and the messages of that import, are for its proposer and for a full administrator.
internal static class ProposalContentAccess
{
    public static bool IncludesContent(HttpContext context, OperationProposal proposal)
        => AdminDataReadAuthority.CoversEveryLayer(context) || IsProposer(context.User, proposal);

    public static bool IsProposer(ClaimsPrincipal caller, OperationProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return CanonicalSecurityActor.IsActor(caller, proposal.RequestedBy);
    }

    public static OperationProposal ForCaller(HttpContext context, OperationProposal proposal)
        => IncludesContent(context, proposal)
            ? proposal
            : proposal with
            {
                Plan = proposal.Plan.WithoutInlineData(),
                ResolutionReason = ReasonWithoutContent(proposal, proposal.Status.ToString(), proposal.ResolutionReason),
            };

    public static OperationProposalExecutionView ForCaller(
        HttpContext context, OperationProposal proposal, OperationProposalExecutionView execution)
        => IncludesContent(context, proposal)
            ? execution
            : execution with { ResolutionReason = ReasonWithoutContent(proposal, execution.Status, execution.ResolutionReason) };

    // Only the reason of an import that ran quotes the source; a reviewer's own reason stays.
    private static string? ReasonWithoutContent(OperationProposal proposal, string status, string? reason)
        => proposal.Kind == OperationClass.DataImport && status != nameof(OperationProposalStatus.Rejected)
            ? ImportSourceValues.GenericFailure(reason)
            : reason;
}
