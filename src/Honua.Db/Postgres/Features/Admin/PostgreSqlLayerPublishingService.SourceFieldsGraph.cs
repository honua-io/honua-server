// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// Mirrors a change to published layer fields, made after an import changed the source table, into the
// persisted metadata graph. Without a persisted graph the layers are served from the catalog rows alone.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private sealed record LayerFieldsChange(
        IReadOnlySet<int> LayerIds,
        Func<int, IReadOnlyList<MetadataV2Field>, IReadOnlyList<MetadataV2Field>> Apply);

    private async Task<MetadataV2GraphSnapshot?> SyncLayerFieldsIntoV2GraphAsync(
        LayerFieldsChange change,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        var snapshot = await LoadExtentWriteBaseAsync(sharedMetadataTransaction, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return null;
        }

        var graph = snapshot.Graph;
        var resourceLayers = graph.StorageBindings
            .Where(binding => binding.StorageLayerId is { } layerId && change.LayerIds.Contains(layerId))
            .GroupBy(binding => binding.ResourceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().StorageLayerId!.Value, StringComparer.Ordinal);
        if (resourceLayers.Count == 0)
        {
            return null;
        }

        var updated = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = [.. graph.Resources.Select(resource => resourceLayers.TryGetValue(resource.Metadata.Id, out var layerId)
                ? resource with { SchemaFields = change.Apply(layerId, resource.SchemaFields) }
                : resource)]
        };
        var mutation = await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updated, snapshot.Etag), sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        return mutation.PendingCommitSnapshot;
    }
}
