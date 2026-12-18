// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

internal static class UnrestrictedReadRolePolicy
{
    public static bool Matches(IReadOnlyList<string> roles, RbacOptions options)
    {
        if (roles.Count == 0 || options.UnrestrictedReadRoles is not { Length: > 0 } configured)
        {
            return false;
        }

        foreach (var candidate in configured)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var trimmed = candidate.Trim();
            foreach (var role in roles)
            {
                if (string.Equals(role.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
