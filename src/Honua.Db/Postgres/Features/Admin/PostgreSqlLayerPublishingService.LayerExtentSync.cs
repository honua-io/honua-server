// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// One way to bring stored layer and service extents, and the metadata graph every protocol reads,
// in line with the data: an operator refresh and the edit pass both recompute through
// RefreshServiceLayerExtentsAsync. The edit pass reads the feature change log, so no edit
// transaction scans a table or locks the layer catalog row.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private const string EditedExtentRefreshLockKey = "honua.layer_extent_refresh";

    // Edited layers with no legacy service link are refreshed under this empty service name.
    private const string UnlinkedLayers = "";

    // Each metadata environment keeps its own progress and lock, because it writes its own graph.
    private sealed record EditedExtentWindow(string Environment, long Horizon);

    private string ExtentRefreshCursorTable => SchemaSearchPath.QualifyTable("layer_extent_refresh_cursor", MetadataSchemaName);

    // VerifyAccess re-checks the caller against the graph the extents are written into; the edit pass
    // acts for the server and leaves it unset.
    private sealed record ServiceLayerExtentRefresh(string ServiceName, IReadOnlyCollection<int> LayerIds, LayerStorageScope StorageScope)
    {
        public Action<MetadataV2Graph>? VerifyAccess { get; init; }
    }

    public async Task<IReadOnlyList<LayerExtentRefreshResult>> RefreshEditedLayerExtentsAsync(
        string connectionString,
        string metadataEnvironment,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataEnvironment);
        // Unpooled and unmultiplexed: the session lock lives on one backend and ends with it.
        await using var passConnection = new NpgsqlConnection(PostgresSessionLockConnections.BuildUnpooledConnectionString(connectionString));
        await passConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!await TryClaimEditedExtentRefreshAsync(passConnection, metadataEnvironment, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        try
        {
            var window = new EditedExtentWindow(metadataEnvironment,
                await FeatureChangePrefix.SettleAndReadHorizonAsync(passConnection, cancellationToken).ConfigureAwait(false));
            var results = new List<LayerExtentRefreshResult>();
            foreach (var editedService in await ReadEditedLayersByServiceAsync(passConnection, window, cancellationToken)
                         .ConfigureAwait(false))
            {
                results.Add(await RefreshServiceInOwnTransactionAsync(passConnection, editedService, cancellationToken)
                    .ConfigureAwait(false));
            }

            await AdvanceEditedExtentCursorAsync(passConnection, window, cancellationToken).ConfigureAwait(false);
            return results;
        }
        finally
        {
            await ReleaseEditedExtentRefreshAsync(passConnection, metadataEnvironment).ConfigureAwait(false);
        }
    }

    // Each service commits and publishes its graph change before the next one reads the graph.
    // The pass acts for the server, not for a caller, so it refreshes every tenant's layers.
    private async Task<LayerExtentRefreshResult> RefreshServiceInOwnTransactionAsync(
        NpgsqlConnection connection,
        KeyValuePair<string, List<int>> editedService,
        CancellationToken cancellationToken)
    {
        // The pass reads sources in the server's own database; a layer over another database keeps its extent until an
        // operator refresh through its connection.
        await using var databases = new PublicationDatabases(connection);
        await using var transactions = await databases.BeginAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var transaction = transactions.Catalog;
        var storageScope = await ResolveLayerStorageScopeAsync(
                connection, transaction, editedService.Value.ToHashSet(), connectionId: null, cancellationToken)
            .ConfigureAwait(false);
        var (result, snapshot) = await RefreshServiceLayerExtentsAsync(
                transactions, new ServiceLayerExtentRefresh(editedService.Key, editedService.Value, storageScope), cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<(LayerExtentRefreshResult Result, MetadataV2GraphSnapshot? Snapshot)> RefreshServiceLayerExtentsAsync(
        PublicationTransactions transactions,
        ServiceLayerExtentRefresh refresh,
        CancellationToken cancellationToken)
    {
        var transaction = transactions.Catalog;
        var refreshed = await RefreshLayersAsync(transactions, refresh.LayerIds, cancellationToken)
            .ConfigureAwait(false);
        var (layers, refreshedExtents, refreshedLayers) = (refreshed.Layers, refreshed.Extents, refreshed.Sources);
        var anyLayerExtentChanged = refreshed.AnyExtentChanged;

        var (serviceExtentUpdated, serviceExtentRowChanged) = await UpdateLinkedServiceExtentAsync(transaction, refresh.ServiceName, cancellationToken)
            .ConfigureAwait(false);
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = await SyncRefreshedExtentsIntoV2GraphAsync(
                new ExtentRefreshChange(refreshedExtents, refresh.StorageScope)
                {
                    VerifyAccess = refresh.VerifyAccess,
                    TimeSource = new LayerTimeSource(transactions.Source.Transaction, refreshedLayers),
                },
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
        var layersWithExtent = layers.Count(layer => layer.HasExtent);
        var result = new LayerExtentRefreshResult
        {
            ServiceName = refresh.ServiceName,
            RefreshedLayerCount = layers.Count,
            LayersWithExtent = layersWithExtent,
            LayersWithoutExtent = layers.Count - layersWithExtent,
            ServiceExtentUpdated = serviceExtentUpdated,
            ServedExtentChanged = snapshot is not null || anyLayerExtentChanged || serviceExtentRowChanged,
            Layers = layers
        };
        return (result, snapshot);
    }

    private sealed record RefreshedLayers(
        List<LayerExtentRefreshLayerResult> Layers,
        Dictionary<int, LayerExtentInsert?> Extents,
        Dictionary<int, LayerExtentRefreshMetadata> Sources)
    {
        public bool AnyExtentChanged { get; init; }
    }

    private async Task<RefreshedLayers> RefreshLayersAsync(
        PublicationTransactions transactions,
        IReadOnlyCollection<int> layerIds,
        CancellationToken cancellationToken)
    {
        var layers = new List<LayerExtentRefreshLayerResult>(layerIds.Count);
        var extents = new Dictionary<int, LayerExtentInsert?>(layerIds.Count);
        var sources = new Dictionary<int, LayerExtentRefreshMetadata>(layerIds.Count);
        var anyExtentChanged = false;
        // Ascending order, so concurrent refreshes take the layer row locks in the same order.
        foreach (var layerId in layerIds.Order())
        {
            if (await RefreshLayerExtentAsync(transactions.Catalog, transactions.Source, layerId, cancellationToken).ConfigureAwait(false) is { } layerResult)
            {
                layers.Add(layerResult.Public);
                extents[layerId] = layerResult.Extent;
                sources[layerId] = layerResult.Source;
                anyExtentChanged |= layerResult.ExtentChanged;
            }
        }

        return new RefreshedLayers(layers, extents, sources) { AnyExtentChanged = anyExtentChanged };
    }

    // A layer with no legacy service link still serves its own extent; there is no service extent to update.
    private async Task<(bool Linked, bool ExtentChanged)> UpdateLinkedServiceExtentAsync(
        NpgsqlTransaction transaction, string serviceName, CancellationToken cancellationToken)
    {
        if (serviceName == UnlinkedLayers)
        {
            return (false, false);
        }

        var changed = await UpdateServiceExtentAsync(transaction.Connection!, transaction, serviceName, cancellationToken).ConfigureAwait(false);
        return (true, changed);
    }

    // One task refreshes at a time; a task that finds the lock taken leaves the same changes to the holder.
    private static async Task<bool> TryClaimEditedExtentRefreshAsync(
        NpgsqlConnection connection, string metadataEnvironment, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtext(@key))", connection);
        command.Parameters.AddWithValue("@key", EditedExtentRefreshLockName(metadataEnvironment));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task ReleaseEditedExtentRefreshAsync(NpgsqlConnection connection, string metadataEnvironment)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@key))", connection);
        command.Parameters.AddWithValue("@key", EditedExtentRefreshLockName(metadataEnvironment));
        await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static string EditedExtentRefreshLockName(string metadataEnvironment)
        => $"{EditedExtentRefreshLockKey}:{metadataEnvironment}";

    private async Task<Dictionary<string, List<int>>> ReadEditedLayersByServiceAsync(
        NpgsqlConnection connection,
        EditedExtentWindow window,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT DISTINCT COALESCE(link.service_name, @unlinked), change.layer_id
            FROM honua.feature_changes change
            INNER JOIN {LayersTable} layer ON layer.layer_id = change.layer_id
            LEFT JOIN {ServiceLayersTable} link ON link.layer_id = change.layer_id
            WHERE change.generation > COALESCE(
                    (SELECT generation FROM {ExtentRefreshCursorTable} WHERE environment = @environment), 0)
              AND change.generation <= @horizon
            ORDER BY 1, 2;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@horizon", window.Horizon);
        command.Parameters.AddWithValue("@environment", window.Environment);
        command.Parameters.AddWithValue("@unlinked", UnlinkedLayers);
        var layersByService = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var serviceName = reader.GetString(0);
            if (!layersByService.TryGetValue(serviceName, out var layerIds))
            {
                layerIds = [];
                layersByService[serviceName] = layerIds;
            }

            layerIds.Add(reader.GetInt32(1));
        }

        return layersByService;
    }

    private async Task AdvanceEditedExtentCursorAsync(
        NpgsqlConnection connection, EditedExtentWindow window, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {ExtentRefreshCursorTable} AS progress (environment, generation)
            VALUES (@environment, @horizon)
            ON CONFLICT (environment) DO UPDATE SET generation = GREATEST(progress.generation, EXCLUDED.generation);
            """, connection);
        command.Parameters.AddWithValue("@environment", window.Environment);
        command.Parameters.AddWithValue("@horizon", window.Horizon);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
