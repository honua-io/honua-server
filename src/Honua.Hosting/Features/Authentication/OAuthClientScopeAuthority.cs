// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

// The permissions of the scopes granted to an OAuth client carry the same authority as an API key holding those grants.
internal static class OAuthClientScopeAuthority
{
    // Unlike an API key, a client granted no permission holds no authority: an unmatched scope must not widen a token.
    public static string[] ResolveRoles(IReadOnlyList<string> grantedPermissions)
    {
        ArgumentNullException.ThrowIfNull(grantedPermissions);
        return [grantedPermissions.Count == 0 ? LayerScopedWriteKey.ScopedKeyRole : ApiKeyRole.For(grantedPermissions)];
    }

    // The server mints approved-operation grants for one replay, so no stored scope may confer one.
    public static bool IsGrantable(IReadOnlyList<string> grantedPermissions)
        => !grantedPermissions.Any(AdminApiKeyPermission.IsApprovedOperationGrant);
}
