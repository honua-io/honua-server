// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

// Roles are replaced from the managed-user store on each request so a deprovisioned principal does not keep its sign-in roles.
internal static class ManagedMembershipRevalidation
{
    public static Task<ClaimsPrincipal> ApplyAsync(
        ClaimsPrincipal principal,
        IPrincipalMembershipSource? source,
        CancellationToken cancellationToken = default)
        => ApplyAsync(principal, (source, null), cancellationToken);

    public static async Task<ClaimsPrincipal> ApplyAsync(
        ClaimsPrincipal principal,
        (IPrincipalMembershipSource? Source, string? ExtraRoleClaimType) options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (options.Source is null || principal.Identity is not ClaimsIdentity identity || !identity.IsAuthenticated)
        {
            return principal;
        }

        if (IsExemptAuthType(identity.FindFirst("auth_type")?.Value))
        {
            return principal;
        }

        var principalId = identity.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? identity.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(principalId))
        {
            return principal;
        }

        return await RevalidatePrincipalAsync((principal, identity, principalId), options, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool IsExemptAuthType(string? authType)
        => authType is "admin" or "admin-api-key" or "dev-bypass" or "client-certificate"
            || authType is LayerScopedWriteKey.AuthType or ScopedJobTokenIssuer.AuthTypeClaimValue;

    private static async Task<ClaimsPrincipal> RevalidatePrincipalAsync(
        (ClaimsPrincipal Principal, ClaimsIdentity Identity, string PrincipalId) subject,
        (IPrincipalMembershipSource? Source, string? ExtraRoleClaimType) options,
        CancellationToken cancellationToken)
    {
        var (principal, identity, principalId) = subject;
        var authType = identity.FindFirst("auth_type")?.Value;
        var issuer = CanonicalSecurityActor.FindStampedValue(principal, OwnerIdentityScope.SubjectIssuerClaim)
            ?? identity.FindFirst("iss")?.Value;

        if (string.IsNullOrWhiteSpace(issuer) && authType is ("oidc" or "saml"))
        {
            return Unauthenticated(identity, options.ExtraRoleClaimType);
        }

        PrincipalMembership? membership;
        try
        {
            membership = await options.Source!
                .ResolveMembershipAsync(principalId, issuer, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unauthenticated(identity, options.ExtraRoleClaimType);
        }

        if (membership is null)
        {
            return principal;
        }

        return membership.IsActive
            ? ReplaceRoles(identity, membership, options.ExtraRoleClaimType)
            : Unauthenticated(identity, options.ExtraRoleClaimType);
    }

    private static HashSet<string> BuildRoleClaimTypes(ClaimsIdentity identity, string? extraRoleClaimType)
    {
        var roleClaimTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ClaimTypes.Role,
            "role",
            "roles",
            identity.RoleClaimType,
        };
        if (!string.IsNullOrWhiteSpace(extraRoleClaimType))
        {
            roleClaimTypes.Add(extraRoleClaimType);
        }

        return roleClaimTypes;
    }

    private static ClaimsPrincipal ReplaceRoles(
        ClaimsIdentity identity, PrincipalMembership membership, string? extraRoleClaimType)
    {
        var roleClaimTypes = BuildRoleClaimTypes(identity, extraRoleClaimType);
        var claims = identity.Claims.Where(claim => !roleClaimTypes.Contains(claim.Type)).ToList();
        foreach (var role in membership.Roles
            .Where(static role => !string.IsNullOrWhiteSpace(role))
            .Select(static role => role.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(
            claims,
            identity.AuthenticationType,
            identity.NameClaimType,
            ClaimTypes.Role));
    }

    private static ClaimsPrincipal Unauthenticated(ClaimsIdentity identity, string? extraRoleClaimType)
    {
        var roleClaimTypes = BuildRoleClaimTypes(identity, extraRoleClaimType);
        var claims = identity.Claims.Where(claim => !roleClaimTypes.Contains(claim.Type));
        return new ClaimsPrincipal(new ClaimsIdentity(claims));
    }
}

internal sealed class ManagedMembershipClaimsTransformation(
    IPrincipalMembershipSource? membershipSource = null,
    IOptions<RbacOptions>? rbacOptions = null)
    : IClaimsTransformation
{
    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        => ManagedMembershipRevalidation.ApplyAsync(
            principal, (membershipSource, rbacOptions?.Value.EffectiveRoleClaimType));
}
