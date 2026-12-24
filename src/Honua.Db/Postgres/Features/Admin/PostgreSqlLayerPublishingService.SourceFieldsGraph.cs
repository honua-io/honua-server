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
    // database, when it has no connection or reads the same table through a connection to that database.
    internal sealed record RefreshedSource(Guid? ConnectionId, IReadOnlyList<RefreshedSourceLayer> Layers)
    {
        public IReadOnlySet<Guid> ConnectionsToServerDatabase { get; init; } = new HashSet<Guid>();
    }

    internal sealed record RefreshedSourceLayer(int LayerId, string Schema, string Table);

    private sealed record SourceRefresh(string ConnectionString, IReadOnlyList<MaterializeRefreshMetadata> Layers, Guid? ConnectionId)
    {
        public IReadOnlySet<Guid> ConnectionsToServerDatabase { get; init; } = new HashSet<Guid>();

        public int[] SourceLayerIds => [.. Layers.Where(static layer => !layer.IsManagedStore).Select(static layer => layer.LayerId)];

        public RefreshedSource Source => SourceOf(Layers);

        public RefreshedSource SourceOf(IEnumerable<MaterializeRefreshMetadata> layers) => new(
            ConnectionId, [.. layers.Select(static layer => new RefreshedSourceLayer(layer.LayerId, layer.Schema, layer.Table))])
        {
            ConnectionsToServerDatabase = ConnectionsToServerDatabase,
        };
    }

    private async Task<SourceRefresh> DescribeSourceRefreshAsync(SourceRefresh refresh, CancellationToken cancellationToken)
        => refresh.ConnectionId is null
            ? refresh with
            {
                ConnectionsToServerDatabase = await ReadConnectionsToSameDatabaseAsync(refresh.ConnectionString, cancellationToken)
                    .ConfigureAwait(false),
            }
            : refresh;

    // Registered connections whose host, port and database are the ones this connection string reaches once opened.
    private static async Task<IReadOnlySet<Guid>> ReadConnectionsToSameDatabaseAsync(
        string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var reached = new RegisteredDatabase(connection.Host ?? string.Empty, connection.Port, connection.Database);
        await using var command = new NpgsqlCommand(
            $"SELECT connection_id, host, port, database_name FROM {PostgresSchemaConfiguration.DefaultMetadataSchema}.data_connections",
            connection);
        var matches = new HashSet<Guid>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (ReachesSameDatabase(reached, new RegisteredDatabase(reader.GetString(1), reader.GetInt32(2), reader.GetString(3))))
                {
                    matches.Add(reader.GetGuid(0));
                }
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return matches;
        }

        return matches;
    }

    internal sealed record RegisteredDatabase(string Host, int Port, string Database);

    internal static bool ReachesSameDatabase(RegisteredDatabase reached, RegisteredDatabase registered)
        => string.Equals(reached.Host, registered.Host, StringComparison.OrdinalIgnoreCase)
           && reached.Port == registered.Port
           && string.Equals(reached.Database, registered.Database, StringComparison.Ordinal);

    private sealed record LayerFieldsChange(
        SourceRefresh Refresh,
        IReadOnlySet<int> LayerIds,
        Func<int, IReadOnlyList<MetadataV2Field>, IReadOnlyList<MetadataV2Field>> Apply)
    {
        // Read before the change touches the catalog rows; a change that neither adds nor removes fields needs none.
        public Dictionary<int, PublishedFieldSettings> Settings { get; init; } = [];

        public CarriedFieldSettings ApplyTo(int layerId, IReadOnlyList<MetadataV2Field> published)
        {
            var changed = Apply(layerId, published);
            return Settings.TryGetValue(layerId, out var settings)
                ? settings.CarryToReturning(published, changed)
                : new CarriedFieldSettings(changed, [], []);
        }

        // The stored field rows stand in for a layer that no metadata graph resource publishes.
        public Dictionary<int, CarriedFieldSettings> ApplyToStoredFields()
            => Settings.ToDictionary(static layer => layer.Key, layer => ApplyTo(layer.Key, layer.Value.StoredFields));
    }

    private sealed record SyncedLayerFields(
        MetadataV2GraphSnapshot? Snapshot, Dictionary<int, CarriedFieldSettings> CarriedByLayer);

    private async Task<SyncedLayerFields?> SyncLayerFieldsIntoV2GraphAsync(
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

        var carriedByResource = CarryFieldSettings(change, graph, resourceLayers);
        var updated = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = [.. graph.Resources.Select(resource => carriedByResource.TryGetValue(resource.Metadata.Id, out var carried)
                ? WithFieldReferencesReconciled(resource with { SchemaFields = carried.Fields })
                : resource)]
        };
        var mutation = await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updated, snapshot.Etag), sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        return new SyncedLayerFields(
            mutation.PendingCommitSnapshot,
            carriedByResource
                .Where(entry => change.Settings.ContainsKey(resourceLayers[entry.Key]))
                .GroupBy(entry => resourceLayers[entry.Key], static entry => entry.Value)
                .ToDictionary(static layer => layer.Key, static layer => layer.MaxBy(static carried => carried.Fields.Count)!));
    }

    private static Dictionary<string, CarriedFieldSettings> CarryFieldSettings(
        LayerFieldsChange change, MetadataV2Graph graph, Dictionary<string, int> resourceLayers)
        => graph.Resources
            .Where(resource => resourceLayers.ContainsKey(resource.Metadata.Id))
            .ToDictionary(
                static resource => resource.Metadata.Id,
                resource => change.ApplyTo(resourceLayers[resource.Metadata.Id], resource.SchemaFields),
                StringComparer.Ordinal);

    // The catalog rows written in the transaction and the graph change commit together; no change commits the rows alone.
    private async Task CommitLayerFieldsChangeAsync(
        NpgsqlTransaction transaction, LayerFieldsChange? change, CancellationToken cancellationToken)
    {
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var synced = change is null ? null : await RetryMetadataGraphConflictAsync(
                () => SyncLayerFieldsIntoV2GraphAsync(change, sharedMetadataTransaction, cancellationToken))
            .ConfigureAwait(false);
        foreach (var (layerId, carried) in synced?.CarriedByLayer ?? change?.ApplyToStoredFields() ?? [])
        {
            await SaveFieldSettingsAsync(FieldRowsOf(transaction, layerId), carried, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(synced?.Snapshot, cancellationToken).ConfigureAwait(false);
    }

    internal static Dictionary<string, int> SelectChangedResources(
        MetadataV2Graph graph, RefreshedSource source, IReadOnlySet<int> layerIds)
    {
        var layers = source.Layers.ToDictionary(static layer => layer.LayerId);
        return graph.StorageBindings
            .Where(binding => binding.StorageLayerId is { } layerId
                && layerIds.Contains(layerId)
                && layers.TryGetValue(layerId, out var layer)
                && BindingReadsRefreshedSource(binding, layer, source))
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

    private static bool BindingReadsRefreshedSource(MetadataV2StorageBinding binding, RefreshedSourceLayer layer, RefreshedSource source)
        => source.ConnectionId is not null
            ? BindingMatchesStorageScope(binding, new LayerStorageScope(source.ConnectionId))
            : binding.ConnectionId is null
              || (Guid.TryParse(binding.ConnectionId, out var bindingConnection)
                  && source.ConnectionsToServerDatabase.Contains(bindingConnection)
                  && (string.Equals(binding.Locator, $"{layer.Schema}.{layer.Table}", StringComparison.Ordinal)
                      || string.Equals(binding.Locator, layer.Table, StringComparison.Ordinal)));
}
