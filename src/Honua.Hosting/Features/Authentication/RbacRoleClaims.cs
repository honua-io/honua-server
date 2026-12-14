// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;

namespace Honua.Infrastructure.Authentication;

internal static class RbacRoleClaims
{
    public static List<string> Enumerate(
        ClaimsPrincipal principal,
        RbacOptions options,
        IServiceProvider? serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var customClaimType = ResolveEntitledCustomClaimType(options, serviceProvider);
        var roles = new List<string>();
        foreach (var claim in principal.Claims)
        {
            if (!IsAcceptedRoleClaimType(claim.Type, customClaimType) || string.IsNullOrWhiteSpace(claim.Value))
            {
                continue;
            }

            var alreadyPresent = false;
            for (var i = 0; i < roles.Count; i++)
            {
                if (string.Equals(roles[i], claim.Value, StringComparison.OrdinalIgnoreCase))
                {
                    alreadyPresent = true;
                    break;
                }
            }

            if (!alreadyPresent)
            {
                roles.Add(claim.Value);
            }
        }

        return roles;
    }

    public static bool IsAdmin(
        ClaimsPrincipal principal,
        RbacOptions options,
        IServiceProvider? serviceProvider)
        => IsAdmin(principal, ResolveEntitledCustomClaimType(options, serviceProvider));

    public static bool IsAdmin(
        ClaimsPrincipal principal,
        RbacOptions options,
        LicenseSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(options);
        var claimType = snapshot.HasEntitlement(FeatureCatalog.OidcAuthenticationKey)
            ? ResolveCustomClaimType(options)
            : null;
        return IsAdmin(principal, claimType);
    }

    private static bool IsAdmin(ClaimsPrincipal principal, string? customClaimType)
    {
        ArgumentNullException.ThrowIfNull(principal);

        foreach (var claim in principal.Claims)
        {
            if (IsAcceptedRoleClaimType(claim.Type, customClaimType)
                && string.Equals(claim.Value, "admin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ResolveEntitledCustomClaimType(RbacOptions options, IServiceProvider? serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        var customClaimType = ResolveCustomClaimType(options);
        if (customClaimType is null || serviceProvider is null)
        {
            return null;
        }

        // Only custom role selection needs identity.oidc. Check it live so expiry takes effect immediately.
        return LicenseGate.HasLiveEntitlement(serviceProvider, FeatureCatalog.OidcAuthenticationKey)
            ? customClaimType
            : null;
    }

    private static string? ResolveCustomClaimType(RbacOptions options)
    {
        var configuredClaimType = options.EffectiveRoleClaimType;
        if (string.Equals(configuredClaimType, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
            || string.Equals(configuredClaimType, RbacOptions.DefaultRoleClaimType, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return configuredClaimType;
    }

    private static bool IsAcceptedRoleClaimType(string claimType, string? customClaimType)
        => string.Equals(claimType, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
           || string.Equals(claimType, RbacOptions.DefaultRoleClaimType, StringComparison.OrdinalIgnoreCase)
           || (customClaimType is not null && string.Equals(claimType, customClaimType, StringComparison.OrdinalIgnoreCase));
}
