// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Operations;

// An approved operation is replayed with a credential that is good for one request and holds no rights to a Layer.
// An operation that checks rights to a Layer makes that check for whoever asked, with the rights they hold now.
internal static class ApprovedOperationRequester
{
    internal const string RightsUnavailable =
        "The requester's rights changed or could not be confirmed after approval. Submit a new proposal.";

    internal const string ExchangedTokenRefused =
        "A token that was exchanged for another credential cannot propose this change. Use that credential itself.";

    internal static bool ChecksRequesterRights(string? operationId) => operationId is "admin.exports.create"
        or LayerStyleProposalAuthorization.SetOperationId or LayerStyleProposalAuthorization.ImportSldOperationId;

    internal static bool IsSignedIn(OperationGatewayRequest request, [NotNullWhen(true)] HttpContext? context)
        => context?.User.Identity?.IsAuthenticated == true
            && !context.User.IsInRole(AdminApiKeyPermission.ApprovedOperationRole)
            && CanonicalSecurityActor.Resolve(context.User) is { IsDurablyRevalidatable: true } actor
            && actor.ActorId == request.RequestedBy;

    // The requester's credential is read again when the change runs, and the subject of an exchanged token does not identify one.
    internal static bool HasExchangedToken(HttpContext context)
        => string.Equals(CanonicalSecurityActor.Resolve(context.User)?.AuthenticationScheme,
            PortalTokenAuthenticationExtensions.PortalTokenScheme, StringComparison.OrdinalIgnoreCase);

    internal static async Task<bool> MayAdministerAsync(ClaimsPrincipal requester, HttpContext context)
        => (await context.RequestServices.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(requester, context, AuthenticationExtensions.AdminPolicy).ConfigureAwait(false)).Succeeded;

    internal static Dictionary<string, string?>? ReadParameters(string? executionPayload)
    {
        try
        {
            return executionPayload is null ? null : JsonSerializer.Deserialize(
                executionPayload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload)?.Parameters;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The credential passed the route's own check. The requester has to pass it too, because their sign-in stays
    // active after they lose the role that let them make the request.
    internal static async Task<ClaimsPrincipal?> ResolveCurrentAsync(OperationProposal proposal, HttpContext context)
    {
        var requester = await ReadRequesterAsync(proposal, context.RequestServices, context.RequestAborted).ConfigureAwait(false);
        return requester is not null && await MayAdministerAsync(requester, context).ConfigureAwait(false) ? requester : null;
    }

    private static async Task<ClaimsPrincipal?> ReadRequesterAsync(
        OperationProposal proposal, IServiceProvider services, CancellationToken cancellationToken)
    {
        var apiKeys = new OperationProposerApiKeyAuthority(
            services.GetRequiredService<TimeProvider>(), services.GetService<IAdminApiKeyStore>());
        var actor = proposal.RequestedBy ?? proposal.RequestedByAgent;
        try
        {
            if (OperationProposerApiKeyAuthority.IsApiKeyActor(actor))
            {
                var key = await apiKeys.GetCurrentRecordAsync(actor, cancellationToken).ConfigureAwait(false);
                return ApiKeyAuthenticationHandler.CreatePrincipal(key);
            }

            var roles = await OperationProposalRoleAuthority.ResolveReplayRolesAsync(
                new ProposalReplayRoleContext(proposal, apiKeys, services), cancellationToken).ConfigureAwait(false);
            return CreateSubjectPrincipal(proposal, roles, services.GetRequiredService<IOptions<RbacOptions>>().Value);
        }
        catch (InvalidOperationException exception) when (exception is not ServiceUnavailableException)
        {
            return null;
        }
    }

    private static ClaimsPrincipal? CreateSubjectPrincipal(OperationProposal proposal, string[] roles, RbacOptions options)
    {
        var actor = proposal.RequestedBy ?? proposal.RequestedByAgent;
        if (!OperationGateway.TryParseSubjectActor(actor, out var subjectId, out var subjectIssuer))
        {
            return null;
        }

        var identity = new ClaimsIdentity("ApprovedOperationRequester");
        CanonicalSecurityActor.StampFrameworkClaim(identity, CanonicalSecurityActor.CanonicalActorClaim, actor);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, subjectId));
        if (!string.IsNullOrWhiteSpace(proposal.TenantId))
        {
            CanonicalSecurityActor.StampFrameworkClaim(
                identity, AdminApiKeyPermission.ApprovedOperationTenantClaim, proposal.TenantId);
        }

        if (subjectIssuer is not null)
        {
            identity.AddClaim(new Claim("iss", subjectIssuer));
        }

        string[] roleClaimTypes = [ClaimTypes.Role, options.EffectiveRoleClaimType];
        foreach (var claimType in roleClaimTypes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            identity.AddClaims(roles.Select(role => new Claim(claimType, role)));
        }

        return new ClaimsPrincipal(identity);
    }
}
