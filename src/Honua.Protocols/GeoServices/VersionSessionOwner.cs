// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.GeoServices;

internal static class VersionSessionOwner
{
    public static (string? Owner, bool RequiresForbidden) TryResolve(HttpContext context)
    {
        var name = context.User?.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return (name.Trim(), false);
        }

        if (context.User?.Identity?.IsAuthenticated == true)
        {
            var subject = context.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? context.User.FindFirstValue("sub");
            return string.IsNullOrWhiteSpace(subject)
                ? (null, true)
                : (subject.Trim(), false);
        }

        return ("admin", false);
    }
}
