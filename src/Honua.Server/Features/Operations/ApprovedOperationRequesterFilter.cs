// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Infrastructure.Authentication;

namespace Honua.Server.Features.Operations;

// Runs the handler of an approved request as its requester. matchesPlan compares the bound request with the one
// the person approved, because the credential itself is bound to a method and path only.
internal sealed class ApprovedOperationRequesterFilter(
    IAdminHttpOperationDefinition definition,
    Func<EndpointFilterInvocationContext, OperationProposalPlan, bool> matchesPlan) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var credential = context.User;
        if (!credential.IsInRole(AdminApiKeyPermission.ApprovedOperationRole))
        {
            return await next(invocation).ConfigureAwait(false);
        }

        var proposal = await FindApprovedProposalAsync(context).ConfigureAwait(false);
        var requester = proposal is not null && matchesPlan(invocation, proposal.Plan)
            ? await ApprovedOperationRequester.ResolveCurrentAsync(proposal, context.RequestServices, context.RequestAborted).ConfigureAwait(false)
            : null;
        if (requester is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: ApprovedOperationRequester.RightsUnavailable);
        }

        context.User = requester;
        try
        {
            return await next(invocation).ConfigureAwait(false);
        }
        finally
        {
            context.User = credential;
        }
    }

    private async Task<OperationProposal?> FindApprovedProposalAsync(HttpContext context)
    {
        var proposalId = context.Request.Headers[OperationLineageHeaders.ProposalId].ToString();
        if (!AdminApiKeyPermission.IsServerMintedApprovedOperation(context.User)
            || string.IsNullOrWhiteSpace(proposalId)
            || !context.User.HasClaim(AdminApiKeyPermission.PermissionClaimType, FolderOperationCredential.ProposalGrant(proposalId)))
        {
            return null;
        }

        var services = context.RequestServices;
        var proposal = await services.GetRequiredService<IOperationProposalStore>()
            .GetAsync(proposalId, context.RequestAborted).ConfigureAwait(false);
        if (proposal is null
            || proposal.OperationId != definition.OperationId
            || !MetadataV2ServicePaths.SameTenant(proposal.TenantId, services.GetRequiredService<ITenantContext>().TenantId)
            || !MetadataV2ServicePaths.SameTenant(proposal.TenantId, context.User.FindFirstValue(AdminApiKeyPermission.ApprovedOperationTenantClaim)))
        {
            return null;
        }

        var operationInstanceId = context.Request.Headers[OperationLineageHeaders.OperationInstanceId].ToString();
        return await services.GetRequiredService<IOperationApprovalReplayVerifier>()
            .VerifyAsync(proposalId, operationInstanceId, proposal.SealedPlanHash ?? string.Empty, context.RequestAborted).ConfigureAwait(false)
            ? proposal
            : null;
    }
}
