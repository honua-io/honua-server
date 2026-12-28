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

        var owner = CanonicalSecurityActor.FindStampedValue(user, OwnerIdentityScope.OwnerClaim)
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("sub")
            ?? user.FindFirstValue("api_key_id")
            ?? user.Identity.Name;
        return string.IsNullOrWhiteSpace(owner)
            ? (null, true)
            : (owner.Trim(), false);
    }
}
