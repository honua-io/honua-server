// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;

namespace Honua.Server.Features.Admin;

// The grants an API key may be issued with and an OAuth scope may confer. A grant outside this vocabulary would authenticate but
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

    private const int MaxGrantLength = 200;

    private const string ValidGrants =
        "admin, admin:read, admin:write, admin:manage, admin:approve, ops:read, ops:propose, agent, " +
        "read:{service}, read:{service}/{layer}, read:{service}/*, read:*, write:{service}, " +
        "write:{service}/{layer}, execute:{service}/{process-id}";

    public static string? FormRefusal(IReadOnlyList<string> grants)
    {
        if (grants.Any(string.IsNullOrWhiteSpace))
        {
            return "Validation failed: permission labels are required";
        }

        if (grants.Any(static grant => grant.Length > MaxGrantLength))
        {
            return $"Validation failed: permission labels must be {MaxGrantLength} characters or fewer";
        }

        if (grants.Any(AdminApiKeyPermission.IsApprovedOperationGrant))
        {
            return "Validation failed: approved-operation grants are minted internally";
        }

        // Resource grants must name a target. Reject a bare "write:"/"read:" (or
        // "{prefix}{service}/" / "{prefix}/{layer}") so an operator cannot mint a credential
        // that authenticates but matches no resource. Only read grants accept the
        // "read:*" and "read:{service}/*" wildcards; write grants never do.
        return grants.Any(LayerScopedWriteKey.IsMalformedResourceGrant)
            ? "Validation failed: resource grants must be 'write:{service}', 'write:{service}/{layer}', " +
              "'read:{service}', 'read:{service}/{layer}', 'read:{service}/*', 'read:*' or " +
              "'execute:{service}/{canonical-process-id}' (no execution wildcards)"
            : null;
    }

    // Resource grants must already be well formed (LayerScopedWriteKey.IsMalformedResourceGrant). Enforcement
    // matches a grant's service and layer by name, so a grant naming a service Id or an absent layer is refused.
    public static string? Refusal(IReadOnlyList<string> grants, MetadataV2GraphSnapshot snapshot)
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

            if (ResourceRefusal(grant, prefix, snapshot) is { } refusal)
            {
                return refusal;
            }
        }

        return null;
    }

    private static string? ResourceRefusal(string grant, string prefix, MetadataV2GraphSnapshot snapshot)
    {
        var scope = grant[prefix.Length..];
        var separator = scope.IndexOf('/', StringComparison.Ordinal);
        var serviceName = (separator < 0 ? scope : scope[..separator]).Trim();
        if (serviceName == LayerScopedWriteKey.ReadWildcard)
        {
            return null;
        }

        if (snapshot.FindService(serviceName) is not { } service)
        {
            return $"Validation failed: '{grant}' names service '{serviceName}', which does not exist (name the service by its name)";
        }

        var layerName = separator < 0 ? null : scope[(separator + 1)..].Trim();
        var namesProcess = string.Equals(prefix, LayerScopedWriteKey.ExecutePermissionPrefix, StringComparison.OrdinalIgnoreCase);
        if (layerName is null || namesProcess || layerName == LayerScopedWriteKey.ReadWildcard
            || ServiceHasLayer(snapshot, service, layerName))
        {
            return null;
        }

        return $"Validation failed: '{grant}' names layer '{layerName}', which service '{service.Metadata.Name}' does not publish";
    }

    private static bool ServiceHasLayer(MetadataV2GraphSnapshot snapshot, MetadataV2Service service, string layerName)
        => snapshot.PublicationsForService(service.Metadata.Id)
            .Where(publication => snapshot.IsRoutable(publication))
            .Select(snapshot.ResolveResource)
            .Any(resource => string.Equals(resource?.Metadata.Name, layerName, StringComparison.OrdinalIgnoreCase));
}
