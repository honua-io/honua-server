// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    public async Task<PublishedLayerAccess?> FindLayerAccessAsync(
        string connectionString,
        PublishedLayerReference layer,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        await using var databases = await OpenPublicationDatabasesAsync(connectionString, null, cancellationToken)
            .ConfigureAwait(false);
        var storageScope = await ResolveLayerStorageScopeAsync(
            databases.Catalog, null, new HashSet<int> { layer.LayerId }, null, cancellationToken).ConfigureAwait(false);
        var (graph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        return ReadLayerAccess(graph, layer, storageScope);
    }

    internal static PublishedLayerAccess? ReadLayerAccess(
        MetadataV2Graph graph, PublishedLayerReference layer, LayerStorageScope? storageScope)
    {
        if (FindLinkableBinding(graph, layer.LayerId, storageScope) is not { } binding ||
            graph.Resources.FirstOrDefault(resource =>
                string.Equals(resource.Metadata.Id, binding.ResourceId, StringComparison.Ordinal)) is not { } resource)
        {
            return null;
        }

        var enabledByLayerId = IndexServicePublicationEnabledByStorageLayer(
            graph, NormalizeServiceName(layer.ServiceName), storageScope);
        var publishedByService = enabledByLayerId.TryGetValue(layer.LayerId, out var enabledInService);
        return new PublishedLayerAccess
        {
            Enabled = (!publishedByService || enabledInService) && binding.IsServed() && resource.IsServed(),
            AccessPolicy = resource.AccessPolicy,
            IsPublishedOnlyByOtherServices = !publishedByService && graph.Publications.Any(publication =>
                publication.ServiceId is not null && string.Equals(publication.ResourceId, binding.ResourceId, StringComparison.Ordinal))
        };
    }

    private static MetadataV2StorageBinding? FindLinkableBinding(
        MetadataV2Graph graph, int layerId, LayerStorageScope? storageScope)
    {
        var bindings = graph.StorageBindings
            .Where(candidate => candidate.StorageLayerId == layerId && BindingMatchesStorageScope(candidate, storageScope))
            .ToArray();
        var canonicalId = BuildStorageBindingId(
            layerId, storageScope?.ManagedLayerIds?.Contains(layerId) == true ? null : storageScope?.ConnectionId);
        return bindings.FirstOrDefault(candidate => string.Equals(candidate.Metadata.Id, canonicalId, StringComparison.Ordinal))
            ?? (bindings.Length == 1 ? bindings[0] : null);
    }
}
