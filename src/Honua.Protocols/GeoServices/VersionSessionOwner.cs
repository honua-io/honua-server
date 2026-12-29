// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.GeoServices;

internal static class VersionSessionOwner
{
    public static (string? Owner, bool RequiresForbidden) TryResolve(HttpContext context)
    {
        var user = context.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            var unauthenticatedName = user?.Identity?.Name;
            return string.IsNullOrWhiteSpace(unauthenticatedName)
                ? ("admin", false)
                : (unauthenticatedName.Trim(), false);
        }

        var owner = ResolveAuthenticatedOwner(user);
        return string.IsNullOrWhiteSpace(owner)
            ? (null, true)
            : (owner.Trim(), false);
    }

    // Returns the authenticated caller's durable version owner, or null when unauthenticated
    // so visibility and ownership checks never grant anonymous callers access to "admin" versions.
    public static string? ResolveCallerOwner(HttpContext context)
    {
        var user = context.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var owner = ResolveAuthenticatedOwner(user);
        return string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();
    }

    private static string? ResolveAuthenticatedOwner(ClaimsPrincipal user)
    {
        var stampedOwner = CanonicalSecurityActor.FindStampedValue(user, OwnerIdentityScope.OwnerClaim);
        if (!string.IsNullOrWhiteSpace(stampedOwner))
        {
            return stampedOwner;
        }

        // Bootstrap admin password and dev-bypass principals carry synthetic sentinel api_key_id
        // GUIDs rather than persisted key records; preserve their canonical "admin" owner name
        // while persisted API keys and OIDC/Bearer principals bind to their immutable identifier.
        var stampedAuthType = CanonicalSecurityActor.FindStampedValue(user, "auth_type");
        if (stampedAuthType is "dev-bypass" or "admin")
        {
            return user.Identity?.Name;
        }

        return user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("sub")
            ?? user.FindFirstValue("api_key_id")
            ?? user.Identity?.Name;
    }
}
