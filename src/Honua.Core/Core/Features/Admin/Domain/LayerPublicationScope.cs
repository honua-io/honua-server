// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;

namespace Honua.Core.Features.Admin.Domain;

public sealed record LayerPublicationTarget(string? ServiceName, string? FolderId);

// A change outside the target service, its layers and its folder leaves the fingerprint unchanged,
// so a pinned publish proposal stays approvable while people keep working.
public static class LayerPublicationScope
{
    public static string Fingerprint(MetadataV2Graph graph, LayerPublicationTarget target)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(target);
        var services = graph.Services
            .Where(service => NamesService(service, target.ServiceName))
            .OrderBy(service => service.Metadata.Id, StringComparer.Ordinal)
            .ToArray();
        var serviceIds = services.Select(service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        var layers = graph.Layers
            .Where(layer => serviceIds.Contains(layer.ServiceId))
            .OrderBy(layer => layer.Metadata.Id, StringComparer.Ordinal);
        var folders = graph.Folders
            .Where(folder => target.FolderId is not null
                && string.Equals(folder.Metadata.Id, target.FolderId, StringComparison.Ordinal));

        // Identity, placement and access only: data refreshes (extents, status) must not make a proposal stale.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var service in services)
        {
            Append(hash, "service", service.Metadata.Id, service.Metadata.Name, service.EffectivePublicName,
                service.Metadata.Namespace, service.Metadata.Tenant, service.FolderId, service.ConnectionId);
            AppendAccess(hash, service.AccessPolicy);
        }

        foreach (var layer in layers)
        {
            Append(hash, "layer", layer.Metadata.Id, layer.Metadata.Name, layer.ServiceId,
                layer.LayerIndex?.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var folder in folders)
        {
            Append(hash, "folder", folder.Metadata.Id, folder.Metadata.Name, folder.Deleted ? "deleted" : "live");
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static bool NamesService(MetadataV2Service service, string? serviceName)
    {
        ArgumentNullException.ThrowIfNull(service);
        return serviceName is not null
            && (string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(service.Metadata.Id, serviceName, StringComparison.Ordinal));
    }

    private static void AppendAccess(IncrementalHash hash, AccessPolicy? policy)
    {
        if (policy is null)
        {
            Append(hash, "access", "unset");
            return;
        }

        Append(hash, "access",
            policy.AllowAnonymous ? "anonymous-read" : "authenticated-read",
            policy.AllowAnonymousWrite ? "anonymous-write" : "authenticated-write",
            string.Join(',', policy.AllowedRoles ?? []),
            string.Join(',', policy.AllowedWriteRoles ?? []));
    }

    private static void Append(IncrementalHash hash, params string?[] values)
    {
        foreach (var value in values)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value ?? string.Empty));
            hash.AppendData([0]);
        }

        hash.AppendData([1]);
    }
}
