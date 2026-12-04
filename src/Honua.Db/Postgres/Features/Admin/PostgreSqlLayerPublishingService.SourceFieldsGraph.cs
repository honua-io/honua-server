// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// Mirrors a change to published layer fields, made after an import changed the source table, into the
// persisted metadata graph. Without a persisted graph the layers are served from the catalog rows alone.
internal sealed partial class PostgreSqlLayerPublishingService
{
    // The source layers a refresh read from one database. Storage layer ids are numbered per database, so
    // a binding is theirs only when it names the refresh's connection or, for a refresh of the server's own
    // database, when it has no connection or reads the same table.
    internal sealed record RefreshedSource(Guid? ConnectionId, IReadOnlyList<RefreshedSourceLayer> Layers);

    internal sealed record RefreshedSourceLayer(int LayerId, string Schema, string Table);

    private sealed record SourceRefresh(string ConnectionString, IReadOnlyList<MaterializeRefreshMetadata> Layers, Guid? ConnectionId)
    {
        public int[] SourceLayerIds => [.. Layers.Where(static layer => !layer.IsManagedStore).Select(static layer => layer.LayerId)];

        public RefreshedSource Source => new(
            ConnectionId, [.. Layers.Select(static layer => new RefreshedSourceLayer(layer.LayerId, layer.Schema, layer.Table))]);
    }

    private sealed record LayerFieldsChange(
        SourceRefresh Refresh,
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
        var resourceLayers = SelectChangedResources(graph, change.Refresh.Source, change.LayerIds);
        if (resourceLayers.Count == 0)
        {
            return null;
        }

        var updated = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = [.. graph.Resources.Select(resource => resourceLayers.TryGetValue(resource.Metadata.Id, out var layerId)
                ? WithFieldReferencesReconciled(resource with { SchemaFields = change.Apply(layerId, resource.SchemaFields) })
                : resource)]
        };
        var mutation = await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updated, snapshot.Etag), sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        return mutation.PendingCommitSnapshot;
    }

    // The catalog rows written in the transaction and the graph change commit together; no change commits the rows alone.
    private async Task CommitLayerFieldsChangeAsync(
        NpgsqlTransaction transaction, LayerFieldsChange? change, CancellationToken cancellationToken)
    {
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = change is null ? null : await RetryMetadataGraphConflictAsync(
                () => SyncLayerFieldsIntoV2GraphAsync(change, sharedMetadataTransaction, cancellationToken))
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    internal static Dictionary<string, int> SelectChangedResources(
        MetadataV2Graph graph, RefreshedSource source, IReadOnlySet<int> layerIds)
    {
        var layers = source.Layers.ToDictionary(static layer => layer.LayerId);
        return graph.StorageBindings
            .Where(binding => binding.StorageLayerId is { } layerId
                && layerIds.Contains(layerId)
                && layers.TryGetValue(layerId, out var layer)
                && BindingReadsRefreshedSource(binding, layer, source.ConnectionId))
            .GroupBy(binding => binding.ResourceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().StorageLayerId!.Value, StringComparer.Ordinal);
    }

    // A layer published before storage bindings existed is found by its legacy resource id.
    private static MetadataV2Object? FindRefreshedResource(MetadataV2Graph graph, RefreshedSource source)
    {
        var layerId = source.Layers[0].LayerId;
        var resourceId = SelectChangedResources(graph, source, new HashSet<int> { layerId }).Keys.FirstOrDefault()
            ?? (graph.StorageBindings.Any(binding => binding.StorageLayerId == layerId) ? null : BuildResourceId(layerId));
        return graph.Resources.FirstOrDefault(resource => string.Equals(resource.Metadata.Id, resourceId, StringComparison.Ordinal));
    }

    private static bool BindingReadsRefreshedSource(MetadataV2StorageBinding binding, RefreshedSourceLayer layer, Guid? connectionId)
        => connectionId is not null
            ? BindingMatchesStorageScope(binding, new LayerStorageScope(connectionId))
            : binding.ConnectionId is null
              || string.Equals(binding.Locator, $"{layer.Schema}.{layer.Table}", StringComparison.Ordinal)
              || string.Equals(binding.Locator, layer.Table, StringComparison.Ordinal);
}
