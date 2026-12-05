// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Validation;
using AccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;

namespace Honua.Infrastructure.Authentication;

internal sealed class AccessPolicyEvaluator : IAccessPolicyEvaluator
{
    internal const string RequiredRoleDeniedReason = "User does not have the required role.";

    public Task<AccessDecision> EvaluateAsync(ClaimsPrincipal principal, string resource, string action)
        => Task.FromResult(Evaluate(principal, resource, action));

    public AccessDecision Evaluate(ClaimsPrincipal principal, string resource, string action)
    {
        var requiresAuthentication = !string.IsNullOrWhiteSpace(resource) || !string.IsNullOrWhiteSpace(action);
        if (!requiresAuthentication)
        {
            return AccessDecision.Allowed();
        }

        return principal.Identity?.IsAuthenticated == true
            ? AccessDecision.Allowed()
            : AccessDecision.RequiresAuth("Authentication is required.");
    }

    public Task<AccessDecision> EvaluateAsync(
        ClaimsPrincipal principal,
        AccessPolicy? layerPolicy,
        AccessPolicy? servicePolicy,
        object? scope = null)
        => Task.FromResult(Evaluate(principal, layerPolicy, servicePolicy, scope));

    public AccessDecision Evaluate(
        ClaimsPrincipal principal,
        AccessPolicy? layerPolicy,
        AccessPolicy? servicePolicy,
        object? scope = null)
    {
        var requiresWrite = IsWriteScope(scope);

        // Resource-less/coarse evaluation cannot prove that a scoped API key's grant
        // matches a target. Fail closed; resource-aware callers authorize matching
        // grants before reaching this fallback.
        if (LayerScopedWriteKey.IsScopeGovernedPrincipal(principal))
        {
            return AccessDecision.Forbidden("API key permission does not grant access to this resource.");
        }

        var layerDecision = EvaluateSinglePolicy(principal, layerPolicy, requiresWrite);
        var serviceDecision = EvaluateSinglePolicy(principal, servicePolicy, requiresWrite);

        if (layerDecision is null && serviceDecision is null)
        {
            return principal.Identity?.IsAuthenticated == true
                ? AccessDecision.Allowed()
                : AccessDecision.RequiresAuth("Authentication is required.");
        }

        if (layerDecision is { IsAllowed: false })
        {
            return layerDecision.Value;
        }

        if (serviceDecision is { IsAllowed: false })
        {
            return serviceDecision.Value;
        }

        return AccessDecision.Allowed();
    }

    private static AccessDecision? EvaluateSinglePolicy(ClaimsPrincipal principal, AccessPolicy? policy, bool requiresWrite)
    {
        if (policy is null)
        {
            return null;
        }

        var allowAnonymous = requiresWrite ? policy.AllowAnonymousWrite : policy.AllowAnonymous;
        if (allowAnonymous)
        {
            return AccessDecision.Allowed();
        }

        if (principal.Identity?.IsAuthenticated != true)
        {
            return AccessDecision.RequiresAuth("Authentication is required.");
        }

        var allowedRoles = requiresWrite
            ? policy.AllowedWriteRoles is { Length: > 0 }
                ? policy.AllowedWriteRoles
                : policy.AllowedRoles
            : policy.AllowedRoles;

        // A full administrator always passes a role list, so a list naming roles no group
        // carries cannot lock the operator out of their own service.
        if (allowedRoles is { Length: > 0 }
            && !IsInAnyRole(principal, allowedRoles)
            && !AdminApiKeyPermission.IsFullAdminPrincipal(principal))
        {
            return AccessDecision.Forbidden(RequiredRoleDeniedReason);
        }

        return AccessDecision.Allowed();
    }

    private static bool IsWriteScope(object? scope)
    {
        return scope switch
        {
            null => false,
            AccessScope accessScope => accessScope == AccessScope.Write,
            int numeric => numeric != 0,
            string text => string.Equals(text, "write", StringComparison.OrdinalIgnoreCase),
            _ => string.Equals(scope.ToString(), "Write", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static bool IsInAnyRole(ClaimsPrincipal principal, string[] allowedRoles)
    {
        foreach (var allowedRole in allowedRoles)
        {
            if (string.IsNullOrWhiteSpace(allowedRole))
            {
                continue;
            }

            var trimmedRole = allowedRole.AsSpan().Trim();
            foreach (var claim in principal.Claims)
            {
                if (claim.Type == ClaimTypes.Role &&
                    claim.Value.AsSpan().Equals(trimmedRole, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var roleName = trimmedRole.Length == allowedRole.Length ? allowedRole : trimmedRole.ToString();
            if (principal.IsInRole(roleName))
            {
                return true;
            }
        }

        return false;
    }
}
