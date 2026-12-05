// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

// The one role an API key authenticates with, derived from its stored grants. Authentication and the approved
// replay of an agent's tool call both derive it here, so a replay never accepts a key authentication would not.
internal static class ApiKeyRole
{
    public const string FullAdmin = "admin";

    // A layer-scoped write key never becomes an administrator, even with an admin grant beside its write grant.
    // Full administrative grants (or none, for the bootstrap credential) confer the admin role; narrower
    // administrative grants get a separate role admitted only by permission-checked policies.
    public static string For(IReadOnlyList<string>? permissions)
    {
        if (LayerScopedWriteKey.IsScopedWriteKey(permissions))
        {
            return LayerScopedWriteKey.Role;
        }

        if (permissions?.Any(AdminApiKeyPermission.IsApprovedOperationGrant) == true)
        {
            return AdminApiKeyPermission.ApprovedOperationRole;
        }

        if (LayerScopedWriteKey.ConfersFullAdmin(permissions))
        {
            return FullAdmin;
        }

        return permissions?.Any(AdminApiKeyPermission.IsAdministrativeGrant) == true
            ? AdminApiKeyPermission.ScopedAdminRole
            : LayerScopedWriteKey.ScopedKeyRole;
    }

    // Operator reads, such as reading a job, are open to the admin role and to a scoped administrative key.
    public static bool ReadsOperatorResources(string role)
        => string.Equals(role, FullAdmin, StringComparison.Ordinal)
            || string.Equals(role, AdminApiKeyPermission.ScopedAdminRole, StringComparison.Ordinal);
}
