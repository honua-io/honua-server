// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.RegularExpressions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.AgentWorkspace;

// OAuth scope a workspace route requires; every workspace route declares one.
internal sealed record AgentWorkspaceScope(OperatorResourceType ResourceType, OperatorOperation Operation);

internal static class AgentWorkspaceScopeExtensions
{
    public static RouteHandlerBuilder RequiresScope(this RouteHandlerBuilder builder, OperatorResourceType resourceType, OperatorOperation operation) =>
        builder.WithMetadata(new AgentWorkspaceScope(resourceType, operation));
}

internal sealed partial class AgentWorkspaceAuthorization(AgentWorkspaceIdentityStore store, IConfiguration configuration, IOperatorScopeAuthorizer scopeAuthorizer)
{
    private const string EnvironmentIdKey = "AgentWorkspace:EnvironmentId";
    private const string LegacyEnvironmentIdKey = "Studio:Session:EnvironmentId";

    public async Task<LocalProcessWorkspaceAccess> AuthorizeAsync(HttpContext context, string workspaceId)
    {
        var current = await ResolveCallerAsync(context).ConfigureAwait(false);
        if (!Guid.TryParseExact(workspaceId, "N", out _))
            throw new LocalProcessWorkspaceException(404, "Workspace not found.");
        var identity = await store.GetAsync(workspaceId, context.RequestAborted).ConfigureAwait(false);
        if (identity is null || identity.OwnerActorId != current.ActorId || identity.TenantId != current.TenantId || identity.TargetId != current.TargetId)
            throw new LocalProcessWorkspaceException(404, "Workspace not found.");
        return current with { WorkspaceId = identity.WorkspaceId, OwnerActorId = identity.OwnerActorId };
    }

    public async Task<LocalProcessWorkspaceAccess> ResolveCallerAsync(HttpContext context)
    {
        var actor = CanonicalSecurityActor.Resolve(context.User);
        if (actor is not { IsDurablyRevalidatable: true } || !InteractiveSessionPrincipal.IsInteractive(context.User))
            throw new LocalProcessWorkspaceException(403, "An authenticated human with a stable identity is required.");
        await RequireScopeAsync(context).ConfigureAwait(false);
        var targetId = ResolveEnvironmentId(configuration);
        if (targetId is null)
            throw new LocalProcessWorkspaceException(503, "An explicit workspace environment identity must be configured.");
        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var delegated = AgentPrincipal.IsAgent(context);
        return new LocalProcessWorkspaceAccess(actor.ActorId, actor.ActorId, string.Empty, targetId,
            tenantId, delegated);
    }

    private static string? ResolveEnvironmentId(IConfiguration configuration)
    {
        var configured = configuration[EnvironmentIdKey];
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = configuration[LegacyEnvironmentIdKey];
        }

        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        return EnvironmentIdPattern().IsMatch(configured) ? configured : null;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentIdPattern();

    private async Task RequireScopeAsync(HttpContext context)
    {
        var scope = context.GetEndpoint()?.Metadata.GetMetadata<AgentWorkspaceScope>()
            ?? throw new LocalProcessWorkspaceException(403, "This workspace operation declares no permitted scope.");
        var decision = scopeAuthorizer.Evaluate(context.User, scope.ResourceType, scope.Operation);
        if (!decision.IsAllowed)
            throw new LocalProcessWorkspaceException(403, decision.Reason ?? "The access token's scopes do not permit this workspace operation.");
        var roleEvaluator = context.RequestServices.GetService<IOperatorAuthorizationEvaluator>()
            ?? throw new LocalProcessWorkspaceException(403, "Operator role authorization is unavailable for this workspace operation.");
        var roleDecision = await roleEvaluator
            .EvaluateAsync(context.User, BuildAuthorizationRequest(context.User, scope), context.RequestAborted)
            .ConfigureAwait(false);
        if (!roleDecision.IsAllowed)
        {
            var statusCode = roleDecision.RequiresAuthentication ? 401 : 403;
            throw new LocalProcessWorkspaceException(statusCode, roleDecision.FailureReason ?? "You do not have permission to perform this workspace operation.");
        }
    }

    private static OperatorAuthorizationRequest BuildAuthorizationRequest(ClaimsPrincipal principal, AgentWorkspaceScope scope)
        => scope.ResourceType == OperatorResourceType.Workspace
            ? new OperatorAuthorizationRequest
            {
                ResourceType = scope.ResourceType,
                Operation = scope.Operation,
                WorkspaceVisibility = WorkspaceVisibility.Personal,
                WorkspaceOwnerId = ResolveGrantSubjectId(principal),
            }
            : new OperatorAuthorizationRequest
            {
                ResourceType = scope.ResourceType,
                Operation = scope.Operation,
            };

    private static string? ResolveGrantSubjectId(ClaimsPrincipal principal)
        => FirstNonEmpty(
            principal.FindFirstValue(ClaimTypes.NameIdentifier),
            principal.FindFirstValue("sub"),
            principal.FindFirstValue("api_key_id"),
            principal.FindFirstValue("api_key_name"));

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
