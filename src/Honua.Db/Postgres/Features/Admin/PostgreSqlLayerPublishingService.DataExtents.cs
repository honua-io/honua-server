// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// Keeps stored layer and service extents in step with the data after a re-import or snapshot refresh.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private sealed record DataExtentRefresh(PublicationTransactions Transactions, IReadOnlySet<int> LayerIds, LayerStorageScope Scope)
    {
        public NpgsqlTransaction Transaction => Transactions.Catalog;

        public NpgsqlConnection Connection => Transaction.Connection!;
    }

    private sealed record DataExtentTarget(int LayerId, Guid? ConnectionId);

    private async Task RefreshDataExtentsAsync(
        PublicationDatabases databases,
        DataExtentTarget target,
        CancellationToken cancellationToken)
    {
        var connection = databases.Catalog;
        await using var transactions = await databases.BeginAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        var transaction = transactions.Catalog;
        var layerIds = new HashSet<int> { target.LayerId };
        var connectionId = target.ConnectionId
            ?? await ReadPublishedConnectionIdAsync(transaction, target.LayerId, cancellationToken).ConfigureAwait(false);
        var scope = await ResolveLayerStorageScopeAsync(connection, transaction, layerIds, connectionId, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = await RefreshDataExtentsAsync(new DataExtentRefresh(transactions, layerIds, scope), cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    // A refresh that names no connection reaches the layer through the connection it was published with.
    private async Task<Guid?> ReadPublishedConnectionIdAsync(
        NpgsqlTransaction transaction,
        int layerId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT service.connection_id
            FROM {ServiceLayersTable} link
            INNER JOIN {ServicesTable} service ON service.service_name = link.service_name
            WHERE link.layer_id = @layerId AND service.connection_id IS NOT NULL
            LIMIT 1
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;
    }

    private async Task<MetadataV2GraphSnapshot?> RefreshDataExtentsAsync(
        DataExtentRefresh refresh,
        CancellationToken cancellationToken)
    {
        if (refresh.LayerIds.Count == 0)
        {
            return null;
        }

        var extents = new Dictionary<int, LayerExtentInsert?>(refresh.LayerIds.Count);
        var refreshedLayers = new Dictionary<int, LayerExtentRefreshMetadata>(refresh.LayerIds.Count);
        foreach (var layerId in refresh.LayerIds)
        {
            if (await RefreshLayerExtentAsync(refresh.Transaction, refresh.Transactions.Source, layerId, cancellationToken)
                    .ConfigureAwait(false) is { } refreshed)
            {
                extents[layerId] = refreshed.Extent;
                refreshedLayers[layerId] = refreshed.Source;
            }
        }

        foreach (var serviceName in await ListServicesOfLayersAsync(refresh, cancellationToken).ConfigureAwait(false))
        {
            await UpdateServiceExtentAsync(refresh.Connection, refresh.Transaction, serviceName, cancellationToken)
                .ConfigureAwait(false);
        }

        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(refresh.Transaction, cancellationToken)
            .ConfigureAwait(false);
        return await SyncRefreshedExtentsIntoV2GraphAsync(
                new ExtentRefreshChange(extents, refresh.Scope) { TimeSource = new LayerTimeSource(refresh.Transactions.Source.Transaction, refreshedLayers) },
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<List<string>> ListServicesOfLayersAsync(DataExtentRefresh refresh, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT DISTINCT service_name FROM {ServiceLayersTable} WHERE layer_id = ANY(@layerIds)",
            refresh.Connection,
            refresh.Transaction);
        command.Parameters.AddWithValue("@layerIds", refresh.LayerIds.ToArray());
        var services = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            services.Add(reader.GetString(0));
        }

        return services;
    }
}
