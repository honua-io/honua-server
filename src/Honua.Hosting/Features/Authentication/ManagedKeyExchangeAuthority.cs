// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

// The authority a portal token minted from a managed key carries: roles, plus the key's own grants for a layer-scoped write key.
internal sealed record ManagedKeyTokenAuthority(IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions);

// A full-admin key maps to the admin role and a layer-scoped write key keeps exactly its grants; any other constrained key is refused.
internal static class ManagedKeyExchangeAuthority
{
    private static readonly string[] AdminRoles = ["admin"];
    private static readonly string[] LayerWriteRoles = [LayerScopedWriteKey.Role];

    // Referrer and IP restrictions cannot be represented on the portal token, so a key that has them is refused.
    public static IReadOnlyList<string>? ResolveTokenRoles(AdminApiKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        // A portal token is checked against the binding chosen at issuance, not the key's
        // referrer/IP restrictions, so exchanging a restricted key would shed them.
        return ApiKeyRequestRestrictions.IsRestricted(record) ? null : ResolveTokenRoles(record.Permissions);
    }

    public static IReadOnlyList<string>? ResolveTokenRoles(IReadOnlyList<string> permissions)
    {
        // Same grant grammar and approved-operation precedence as the API-key
        // handler: an operation/tenant-bound replay key is not full admin even when
        // it also holds an admin grant.
        if (!LayerScopedWriteKey.ConfersFullAdmin(permissions) ||
            permissions.Any(AdminApiKeyPermission.IsApprovedOperationGrant) ||
            HoldsAgentGrant(permissions))
        {
            return null;
        }

        return AdminRoles;
    }

    // A layer-scoped write key authenticates with the same role and grants as when it is presented directly.
    public static ManagedKeyTokenAuthority? ResolveTokenAuthority(AdminApiKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (ApiKeyRequestRestrictions.IsRestricted(record))
        {
            return null;
        }

        if (string.Equals(ApiKeyRole.For(record.Permissions), LayerScopedWriteKey.Role, StringComparison.Ordinal))
        {
            return HoldsAgentGrant(record.Permissions)
                ? null
                : new ManagedKeyTokenAuthority(LayerWriteRoles, [.. record.Permissions]);
        }

        return ResolveTokenRoles(record.Permissions) is { } roles
            ? new ManagedKeyTokenAuthority(roles, [])
            : null;
    }

    private static bool HoldsAgentGrant(IReadOnlyList<string> permissions)
        => permissions.Any(static permission => string.Equals(
            permission?.Trim(), AgentPrincipal.AgentGrant, StringComparison.OrdinalIgnoreCase));
}
