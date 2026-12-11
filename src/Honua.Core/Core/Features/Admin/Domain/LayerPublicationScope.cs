// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Admin.Domain;

/// <summary>Where a publication lands: its service name (as normalized by the publisher) and its folder.</summary>
/// <param name="ServiceName">The service the layer is published into; the publisher normalizes a missing name.</param>
/// <param name="FolderId">The folder a new service is placed in, or null for the root.</param>
public sealed record LayerPublicationTarget(string? ServiceName, string? FolderId);

/// <summary>
/// Fingerprints the catalog entries a publication writes or joins: the target service, that service's
/// layers and the target folder. A change anywhere else in the catalog leaves the fingerprint unchanged,
/// so a pinned publish proposal stays approvable while people keep working.
/// </summary>
public static class LayerPublicationScope
{
    /// <summary>Computes the fingerprint of <paramref name="target"/> in <paramref name="graph"/>.</summary>
    /// <param name="graph">The catalog graph.</param>
    /// <param name="target">The publication target.</param>
    /// <returns>A lowercase hexadecimal SHA-256 fingerprint.</returns>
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

        // Identity and placement only: data refreshes (extents, status) must not make a proposal stale.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var service in services)
        {
            Append(hash, "service", service.Metadata.Id, service.Metadata.Name, service.EffectivePublicName,
                service.Metadata.Namespace, service.Metadata.Tenant, service.FolderId, service.ConnectionId);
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

    /// <summary>Whether <paramref name="service"/> is the one a publication into <paramref name="serviceName"/> joins.</summary>
    /// <param name="service">A catalog service.</param>
    /// <param name="serviceName">The requested service name or id.</param>
    /// <returns>True when the publication joins this service.</returns>
    public static bool NamesService(MetadataV2Service service, string? serviceName)
    {
        ArgumentNullException.ThrowIfNull(service);
        return serviceName is not null
            && (string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(service.Metadata.Id, serviceName, StringComparison.Ordinal));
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
