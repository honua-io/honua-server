// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

internal sealed class AgentOriginFeature
{
    internal static readonly AgentOriginFeature Instance = new();

    private AgentOriginFeature()
    {
    }
}

// An agent is any credential carrying agent identity (agent role, agent grant, MCP resource
// audience, agent client type, configured OIDC agent audience/client id, or an MCP-bound bearer),
// any caller on the MCP route, or a request carrying an attested agent-origin feature. Recording
// origin on HttpContext.Features ensures principal replacement during authorization cannot drop it.
internal static class AgentPrincipal
{
    public const string AgentGrant = "agent";

    // Marks the synthetic ClaimsIdentity added by MarkAgent so IsAgentCredential never confuses
    // a route-stamped agent role with a credential issued for an agent.
    internal const string RouteStampedAgentClaimType = "honua:route_stamped_agent";

    private const string McpRoutePath = "/mcp";
    private const string McpAudienceName = "mcp";
    private const string HonuaMcpAudienceName = "honua-mcp";

    private static readonly string[] ClientIdClaimTypes = ["azp", "client_id"];
    private static readonly string[] ClientTypeClaimTypes = ["client_type", "actor_type"];

    public static bool IsAgent(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return HasAgentRole(principal)
            || HasAgentGrant(principal)
            || HasAgentCredentialBinding(principal);
    }

    public static bool IsAgent(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return HasAgentOrigin(context)
            || IsAgent(context.User)
            || HasConfiguredAgentBinding(context);
    }

    public static bool HasAgentOrigin(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Features.Get<AgentOriginFeature>() is not null;
    }

    public static void MarkAgentOrigin(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Features.Set(AgentOriginFeature.Instance);
        MarkAgent(context.User);
        SyncFeatureWriteGuard(context);
    }

    public static void ClearAgentOrigin(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Features.Set<AgentOriginFeature>(null);
        SyncFeatureWriteGuard(context);
    }

    // The policy context's roles, with the agent role whenever the principal is an agent, so the
    // operation policy and the approval gate classify the caller the same way.
    public static string[] EffectiveRoles(ClaimsPrincipal principal)
    {
        var roles = principal.FindAll(ClaimTypes.Role).Select(static claim => claim.Value).Distinct(StringComparer.Ordinal);
        return IsAgent(principal) ? [.. roles.Append(AgentApprovalRule.AgentRole).Distinct(StringComparer.OrdinalIgnoreCase)] : [.. roles];
    }

    public static string[] EffectiveRoles(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var roles = EffectiveRoles(context.User);
        return IsAgent(context)
            ? [.. roles.Append(AgentApprovalRule.AgentRole).Distinct(StringComparer.OrdinalIgnoreCase)]
            : roles;
    }

    public static bool IsAgentRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return HasAgentOrigin(context)
            || context.Request.Path.StartsWithSegments(McpRoutePath, StringComparison.OrdinalIgnoreCase)
            || IsAgent(context.User)
            || HasConfiguredAgentBinding(context);
    }

    public static void MarkRequestPrincipal(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.Path.StartsWithSegments(McpRoutePath, StringComparison.OrdinalIgnoreCase)
            && context.User.Identity?.IsAuthenticated == true)
        {
            context.RequestServices?.GetService<McpAgentTokenRegistry>()?.RecordAuthenticatedMcpRequest(context);
        }

        if (!IsAgentRequest(context))
        {
            SyncFeatureWriteGuard(context);
            return;
        }

        MarkAgentOrigin(context);
    }

    // Marks an authenticated principal as an agent; the operation loopback uses it for a hop whose
    // attestation says the original caller was an agent.
    public static void MarkAgent(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity?.IsAuthenticated != true || HasAgentRole(principal))
        {
            return;
        }

        principal.AddIdentity(new ClaimsIdentity(
        [
            CanonicalSecurityActor.CreateStampedClaim(ClaimTypes.Role, AgentApprovalRule.AgentRole),
            CanonicalSecurityActor.CreateStampedClaim(RouteStampedAgentClaimType, bool.TrueString),
        ]));
    }

    // True only when the credential itself was issued for an agent (an "agent" API-key grant,
    // an MCP/agent credential binding, or an agent role present on the credential's own identity).
    // Route-stamped identities and McpAgentTokenRegistry recordings do not count.
    internal static bool IsAgentCredential(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var oidcOptions = context.RequestServices?.GetService<IOptions<OidcAuthenticationOptions>>()?.Value;
        return HasAgentGrant(principal)
            || HasAgentCredentialBinding(principal, oidcOptions)
            || HasCredentialAgentRole(principal);
    }

    public static IApplicationBuilder UseAgentPrincipalMarking(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            MarkRequestPrincipal(context);
            using var writeGuard = AgentFeatureWriteGuard.Begin(ResolveFeatureWriteAccess(context));
            await next(context).ConfigureAwait(false);
        });
    }

    // Synchronizes the primitive feature-write guard after UseAuthorization so policy-scheme
    // re-authentication updates the guard without capturing HttpContext in AsyncLocal.
    public static IApplicationBuilder UseAgentFeatureWriteGuardSync(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            MarkRequestPrincipal(context);
            await next(context).ConfigureAwait(false);
        });
    }

    internal static void SyncFeatureWriteGuard(HttpContext context)
        => AgentFeatureWriteGuard.Update(ResolveFeatureWriteAccess(context));

    internal static AgentFeatureWriteAccess ResolveFeatureWriteAccess(HttpContext context)
        => IsUnapprovedAgentFeatureWrite(context)
            ? AgentFeatureWriteAccess.Blocked
            : AgentFeatureWriteAccess.Allowed;

    internal static bool IsUnapprovedAgentFeatureWrite(HttpContext context)
        => IsAgent(context) && !AdminApiKeyPermission.IsServerMintedApprovedOperation(context.User);

    internal static bool HasAgentCredentialBinding(ClaimsPrincipal principal, OidcAuthenticationOptions? oidcOptions = null)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (HasMcpResourceAudience(principal) || HasAgentClientTypeClaim(principal))
        {
            return true;
        }

        if (oidcOptions is null)
        {
            return false;
        }

        return MatchesConfiguredAudiences(principal, oidcOptions.AgentAudiences)
            || MatchesConfiguredClientIds(principal, oidcOptions.AgentClientIds);
    }

    private static bool HasConfiguredAgentBinding(HttpContext context)
    {
        var services = context.RequestServices;
        if (services is null)
        {
            return false;
        }

        var oidcOptions = services.GetService<IOptions<OidcAuthenticationOptions>>()?.Value;
        if (HasAgentCredentialBinding(context.User, oidcOptions))
        {
            return true;
        }

        var tokenRegistry = services.GetService<McpAgentTokenRegistry>();
        return tokenRegistry is not null && tokenRegistry.IsRecordedRequest(context);
    }

    private static bool HasMcpResourceAudience(ClaimsPrincipal principal)
        => principal.FindAll("aud").Any(static claim => IsMcpResourceAudience(claim.Value));

    internal static bool IsMcpResourceAudience(string? audience)
    {
        if (string.IsNullOrWhiteSpace(audience))
        {
            return false;
        }

        var trimmed = audience.Trim();
        if (string.Equals(trimmed, McpAudienceName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, HonuaMcpAudienceName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return string.Equals(path, McpRoutePath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasAgentClientTypeClaim(ClaimsPrincipal principal)
        => ClientTypeClaimTypes.Any(claimType => principal.FindAll(claimType).Any(static claim =>
            string.Equals(claim.Value?.Trim(), AgentGrant, StringComparison.OrdinalIgnoreCase)
            || string.Equals(claim.Value?.Trim(), McpAudienceName, StringComparison.OrdinalIgnoreCase)));

    private static bool MatchesConfiguredAudiences(ClaimsPrincipal principal, string[] configuredAudiences)
    {
        if (configuredAudiences.Length == 0)
        {
            return false;
        }

        return principal.FindAll("aud").Any(claim =>
            configuredAudiences.Any(configured =>
                !string.IsNullOrWhiteSpace(configured)
                && string.Equals(claim.Value?.Trim(), configured.Trim(), StringComparison.Ordinal)));
    }

    private static bool MatchesConfiguredClientIds(ClaimsPrincipal principal, string[] configuredClientIds)
    {
        if (configuredClientIds.Length == 0)
        {
            return false;
        }

        return ClientIdClaimTypes.Any(claimType => principal.FindAll(claimType).Any(claim =>
            configuredClientIds.Any(configured =>
                !string.IsNullOrWhiteSpace(configured)
                && string.Equals(claim.Value?.Trim(), configured.Trim(), StringComparison.Ordinal))));
    }

    private static bool HasAgentRole(ClaimsPrincipal principal)
        => AgentApprovalRule.IsAgent([.. principal.Identities
            .SelectMany(static identity => identity.FindAll(identity.RoleClaimType).Concat(identity.FindAll(ClaimTypes.Role)))
            .Select(static claim => claim.Value)]);

    private static bool HasCredentialAgentRole(ClaimsPrincipal principal)
        => AgentApprovalRule.IsAgent([.. principal.Identities
            .Where(static identity => !IsRouteStampedIdentity(identity))
            .SelectMany(static identity => identity.FindAll(identity.RoleClaimType).Concat(identity.FindAll(ClaimTypes.Role)))
            .Select(static claim => claim.Value)]);

    private static bool IsRouteStampedIdentity(ClaimsIdentity identity)
        => identity.FindAll(RouteStampedAgentClaimType).Any(CanonicalSecurityActor.IsFrameworkOwnedClaim);

    private static bool HasAgentGrant(ClaimsPrincipal principal)
        => principal.FindAll(AdminApiKeyPermission.PermissionClaimType)
            .Any(static claim => string.Equals(claim.Value?.Trim(), AgentGrant, StringComparison.OrdinalIgnoreCase));
}
