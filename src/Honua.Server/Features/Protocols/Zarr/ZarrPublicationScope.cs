// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Protocols.Zarr;

internal static class ZarrPublicationScope
{
    internal static bool HasVisibleStoragePublications(
        MetadataV2GraphSnapshot snapshot,
        int storageLayerId,
        string? tenantId)
        => !ResolveVisibleStoragePublications(snapshot, storageLayerId, tenantId).IsEmpty;

    internal static ImmutableArray<MetadataV2Layer> ResolveVisibleStoragePublications(
        MetadataV2GraphSnapshot snapshot,
        int storageLayerId,
        string? tenantId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.Index.RoutablePublicationsByStorageLayerId.TryGetValue(storageLayerId, out var publications)
            || publications.IsDefaultOrEmpty)
        {
            return [];
        }

        var builder = ImmutableArray.CreateBuilder<MetadataV2Layer>(publications.Length);
        foreach (var publication in publications)
        {
            if (IsVisibleToTenant(snapshot, publication, tenantId))
            {
                builder.Add(publication);
            }
        }

        return builder.ToImmutable();
    }

    private static bool IsVisibleToTenant(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string? tenantId)
    {
        var service = snapshot.Index.ServicesById.GetValueOrDefault(publication.ServiceId);
        var resource = snapshot.ResolveResource(publication);
        return MetadataV2TenantVisibility.IsVisibleToTenant(publication, resource, service, tenantId);
    }
}
