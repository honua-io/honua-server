// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;

namespace Honua.Server.Features.Admin;

// The grants an API key may be issued with. A grant outside this vocabulary would authenticate but
// match nothing, so the operator learns of the mistake only when the key is refused in use.
internal static class AdminApiKeyGrantVocabulary
{
    private static readonly string[] FixedGrants =
    [
        "admin",
        "*",
        "admin:*",
        "admin:write",
        "admin:manage",
        "admin:read",
        AdminApiKeyPermission.ApproveGrant,
        AdminApiKeyPermission.OpsRead,
        "ops:reader",
        "ops:*",
        AdminApiKeyPermission.OpsPropose,
        AgentPrincipal.AgentGrant,
    ];

    private static readonly string[] ResourceGrantPrefixes =
    [
        LayerScopedWriteKey.ReadPermissionPrefix,
        LayerScopedWriteKey.WritePermissionPrefix,
        LayerScopedWriteKey.ExecutePermissionPrefix,
    ];

    private const string ValidGrants =
        "admin, admin:read, admin:write, admin:manage, admin:approve, ops:read, ops:propose, agent, " +
        "read:{service}, read:{service}/{layer}, read:{service}/*, read:*, write:{service}, " +
        "write:{service}/{layer}, execute:{service}/{process-id}";

    // Resource grants must already be well formed (LayerScopedWriteKey.IsMalformedResourceGrant).
    public static string? Refusal(IReadOnlyList<string> grants, IReadOnlyList<MetadataV2Service> services)
    {
        foreach (var grant in grants.Select(static grant => grant.Trim()))
        {
            if (FixedGrants.Any(known => string.Equals(grant, known, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var prefix = ResourceGrantPrefixes.FirstOrDefault(
                candidate => grant.StartsWith(candidate, StringComparison.OrdinalIgnoreCase));
            if (prefix is null)
            {
                return $"Validation failed: '{grant}' is not a known permission. Valid permissions: {ValidGrants}";
            }

            var scope = grant[prefix.Length..];
            var separator = scope.IndexOf('/', StringComparison.Ordinal);
            var service = (separator < 0 ? scope : scope[..separator]).Trim();
            if (service != LayerScopedWriteKey.ReadWildcard && !services.Any(candidate => Names(candidate, service)))
            {
                return $"Validation failed: '{grant}' names service '{service}', which does not exist";
            }
        }

        return null;
    }

    private static bool Names(MetadataV2Service service, string name)
        => string.Equals(service.Metadata.Name, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(service.Metadata.Id, name, StringComparison.OrdinalIgnoreCase);
}
