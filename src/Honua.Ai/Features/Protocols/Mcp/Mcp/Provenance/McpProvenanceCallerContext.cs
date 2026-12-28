// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp.Provenance;

internal static class McpProvenanceCallerContext
{
    public static McpProvenanceReceiptAccessContext? TryResolve(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var principal = httpContext.User;
        if (principal.Identity is null || !principal.Identity.IsAuthenticated)
        {
            return null;
        }

        var actorId = ResolveActorId(principal);
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return null;
        }

        var tenantId = ResolveTenantId(httpContext, principal);
        var tenantOptions = httpContext.RequestServices?.GetService<IOptions<TenantContextOptions>>()?.Value
            ?? new TenantContextOptions();
        // Fail closed when single-tenant or unbound: PlatformAdminAuthorization treats
        // disabled multi-tenancy and tenant-less principals as authorized, which must
        // not grant one caller access to another caller's provenance receipt.
        var isPlatformAdmin = principal.IsInRole("admin")
            || tenantOptions.MultiTenantAdminRoles.Any(
                role => !string.IsNullOrWhiteSpace(role) && principal.IsInRole(role));

        return new McpProvenanceReceiptAccessContext
        {
            TenantId = tenantId,
            ActorId = actorId,
            IsPlatformAdmin = isPlatformAdmin,
        };
    }

    public static string? ResolveRlsPolicyFingerprint(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (httpContext.User.Identity is null || !httpContext.User.Identity.IsAuthenticated)
        {
            return null;
        }

        var authorityFingerprint = CanonicalSecurityActor.ResolveAuthorityFingerprint(httpContext.User);
        return string.IsNullOrWhiteSpace(authorityFingerprint)
            ? null
            : McpCanonicalDigest.ComputeText(authorityFingerprint);
    }

    private static string? ResolveActorId(ClaimsPrincipal principal)
    {
        var canonical = CanonicalSecurityActor.Resolve(principal)?.ActorId;
        if (!string.IsNullOrWhiteSpace(canonical))
        {
            return canonical;
        }

        var subject = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("sub")?.Value;
        if (!string.IsNullOrWhiteSpace(subject))
        {
            var scheme = principal.Identity?.AuthenticationType ?? "authenticated";
            return $"{scheme}:subject:{subject}";
        }

        return string.IsNullOrWhiteSpace(principal.Identity?.Name)
            ? null
            : $"principal:{principal.Identity.Name}";
    }

    private static string ResolveTenantId(HttpContext httpContext, ClaimsPrincipal principal)
    {
        var tenant = httpContext.RequestServices?.GetService<ITenantContext>()?.TenantId
            ?? CanonicalSecurityActor.FindStampedValue(principal, CanonicalSecurityActor.EffectiveTenantClaim);
        return string.IsNullOrWhiteSpace(tenant) ? string.Empty : tenant.Trim();
    }
}
