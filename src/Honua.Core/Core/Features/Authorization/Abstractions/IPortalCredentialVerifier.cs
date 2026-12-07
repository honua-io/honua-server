// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Authorization.Abstractions;

public interface IPortalCredentialVerifier
{
    Task<PortalCredentialPrincipal?> VerifyAsync(
        string username,
        string password,
        CancellationToken cancellationToken);
}

public sealed record PortalCredentialPrincipal(
    string PrincipalId,
    string? DisplayName,
    string? TenantId,
    IReadOnlyList<string> Roles,
    bool RolesRequireClaimsMappingEntitlement = false,
    bool TenantRequiresClaimsMappingEntitlement = false,
    IReadOnlyList<string>? RolesWithoutClaimsMapping = null,
    PortalCredentialSource? Source = null)
{
    // Roles flagged by RolesRequireClaimsMappingEntitlement that differ from the fallback only through the configured role claim types are revalidated against identity.oidc instead of identity.claims-mapping.
    public bool RolesDependOnlyOnRoleClaimSelection { get; init; }

    // Resource grants carried beside the roles, such as a layer-scoped write key's write grants.
    public IReadOnlyList<string> Permissions { get; init; } = [];

    /// <summary>
    /// Optional human-readable login claim (such as preferred_username or verified email) used for
    /// portal usernames and editor tracking while PrincipalId keeps the immutable subject identifier.
    /// </summary>
    public string? Username { get; init; }
}
