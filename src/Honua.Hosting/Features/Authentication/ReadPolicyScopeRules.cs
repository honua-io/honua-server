// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;

namespace Honua.Infrastructure.Authentication;

internal static class ReadPolicyScopeRules
{
    public static bool IsWildcardRole(string role)
        => string.Equals(role.Trim(), "*", StringComparison.Ordinal);

    public static bool IsGlobalWildcardScope(string service, string layer)
        => string.Equals(service.Trim(), "*", StringComparison.Ordinal)
           && string.Equals(layer.Trim(), "*", StringComparison.Ordinal);

    public static bool IsScopedLayerPolicy(string role, string service, string layer)
        => IsWildcardRole(role) || !IsGlobalWildcardScope(service, layer);

    public static bool IsScopedNamedRolePolicy(string role, string service, string layer)
        => !IsWildcardRole(role) && !IsGlobalWildcardScope(service, layer);

    public static bool HasNamedRoleMatch(IEnumerable<RlsPolicy> policies)
        => policies.Any(static policy => !IsWildcardRole(policy.Role));

    public static bool HasNamedRoleMatch(IEnumerable<FieldMaskPolicy> policies)
        => policies.Any(static policy => !IsWildcardRole(policy.Role));

    public static bool HasUnrestrictedReadRole(IReadOnlyList<string> roles, RbacOptions options)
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
