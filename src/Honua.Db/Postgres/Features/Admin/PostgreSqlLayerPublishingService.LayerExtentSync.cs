// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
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

        public bool IsolateLayerFailures { get; init; }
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
            return await RefreshEditedServicesPassAsync(passConnection, window, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseEditedExtentRefreshAsync(passConnection, metadataEnvironment).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<LayerExtentRefreshResult>> RefreshEditedServicesPassAsync(
        NpgsqlConnection passConnection,
        EditedExtentWindow window,
        CancellationToken cancellationToken)
    {
        var results = new List<LayerExtentRefreshResult>();
        var anyFailed = false;
        foreach (var editedService in await ReadEditedLayersByServiceAsync(passConnection, window, cancellationToken)
                     .ConfigureAwait(false))
        {
            var outcome = await TryRefreshServiceInOwnTransactionAsync(passConnection, editedService, cancellationToken)
                .ConfigureAwait(false);
            if (outcome.Result is not null)
            {
                results.Add(outcome.Result);
            }

            anyFailed |= outcome.HasFailure;
        }

        if (!anyFailed)
        {
            await AdvanceEditedExtentCursorAsync(passConnection, window, cancellationToken).ConfigureAwait(false);
        }

        return results;
    }

    private sealed class ServiceExtentOutcome
    {
        public LayerExtentRefreshResult? Result { get; init; }

        public bool HasFailure { get; init; }

        public static ServiceExtentOutcome Failed() => new() { HasFailure = true };
    }

    private async Task<ServiceExtentOutcome> TryRefreshServiceInOwnTransactionAsync(
        NpgsqlConnection connection,
        KeyValuePair<string, List<int>> editedService,
        CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await RefreshServiceInOwnTransactionAsync(connection, editedService, cancellationToken)
                .ConfigureAwait(false);
            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.EditedServiceExtentRefreshFailed(_logger, editedService.Key, editedService.Value.Count, exception);
            return ServiceExtentOutcome.Failed();
        }
    }

    // Each service commits and publishes its graph change before the next one reads the graph.
    // The pass acts for the server, not for a caller, so it refreshes every tenant's layers.
    private async Task<ServiceExtentOutcome> RefreshServiceInOwnTransactionAsync(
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
        var (result, snapshot, hasLayerFailure) = await RefreshServiceLayerExtentsAsync(
                transactions,
                new ServiceLayerExtentRefresh(editedService.Key, editedService.Value, storageScope) { IsolateLayerFailures = true },
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return new ServiceExtentOutcome { Result = result, HasFailure = hasLayerFailure };
    }

    private async Task<(LayerExtentRefreshResult Result, MetadataV2GraphSnapshot? Snapshot, bool HasLayerFailure)> RefreshServiceLayerExtentsAsync(
        PublicationTransactions transactions,
        ServiceLayerExtentRefresh refresh,
        CancellationToken cancellationToken)
    {
        var transaction = transactions.Catalog;
        var refreshed = await RefreshLayersAsync(transactions, refresh, cancellationToken)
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
        return (result, snapshot, refreshed.HasFailure);
    }

    private sealed record RefreshedLayers(
        List<LayerExtentRefreshLayerResult> Layers,
        Dictionary<int, LayerExtentInsert?> Extents,
        Dictionary<int, LayerExtentRefreshMetadata> Sources)
    {
        public bool AnyExtentChanged { get; init; }

        public bool HasFailure { get; init; }
    }

    private readonly record struct LayerExtentRefreshTarget(string ServiceName, int LayerId);

    private sealed class SingleLayerRefreshOutcome
    {
        public (LayerExtentRefreshLayerResult Public, LayerExtentInsert? Extent, LayerExtentRefreshMetadata Source, bool ExtentChanged)? Result { get; init; }

        public bool HoldBackCursor { get; init; }

        public static SingleLayerRefreshOutcome Succeeded(
            (LayerExtentRefreshLayerResult Public, LayerExtentInsert? Extent, LayerExtentRefreshMetadata Source, bool ExtentChanged)? result)
            => new() { Result = result };

        public static SingleLayerRefreshOutcome PermanentFailure() => new();

        public static SingleLayerRefreshOutcome TransientFailure() => new() { HoldBackCursor = true };
    }

    private async Task<RefreshedLayers> RefreshLayersAsync(
        PublicationTransactions transactions,
        ServiceLayerExtentRefresh refresh,
        CancellationToken cancellationToken)
    {
        var layerIds = refresh.LayerIds;
        var layers = new List<LayerExtentRefreshLayerResult>(layerIds.Count);
        var extents = new Dictionary<int, LayerExtentInsert?>(layerIds.Count);
        var sources = new Dictionary<int, LayerExtentRefreshMetadata>(layerIds.Count);
        var anyExtentChanged = false;
        var hasFailure = false;
        // Ascending order, so concurrent refreshes take the layer row locks in the same order.
        foreach (var layerId in layerIds.Order())
        {
            var layerResult = refresh.IsolateLayerFailures
                ? await TryRefreshSingleLayerAsync(transactions, new LayerExtentRefreshTarget(refresh.ServiceName, layerId), cancellationToken).ConfigureAwait(false)
                : SingleLayerRefreshOutcome.Succeeded(
                    await RefreshLayerExtentAsync(transactions.Catalog, transactions.Source, layerId, cancellationToken).ConfigureAwait(false));
            hasFailure |= layerResult.HoldBackCursor;
            if (layerResult.Result is { } refreshed)
            {
                layers.Add(refreshed.Public);
                extents[layerId] = refreshed.Extent;
                sources[layerId] = refreshed.Source;
                anyExtentChanged |= refreshed.ExtentChanged;
            }
        }

        return new RefreshedLayers(layers, extents, sources) { AnyExtentChanged = anyExtentChanged, HasFailure = hasFailure };
    }

    private async Task<SingleLayerRefreshOutcome> TryRefreshSingleLayerAsync(
        PublicationTransactions transactions,
        LayerExtentRefreshTarget target,
        CancellationToken cancellationToken)
    {
        const string savepoint = "honua_layer_extent_item";
        await transactions.Catalog.SaveAsync(savepoint, cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await RefreshLayerExtentAsync(transactions.Catalog, transactions.Source, target.LayerId, cancellationToken)
                .ConfigureAwait(false);
            await transactions.Catalog.ReleaseAsync(savepoint, cancellationToken).ConfigureAwait(false);
            return SingleLayerRefreshOutcome.Succeeded(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.EditedLayerExtentRefreshFailed(_logger, target.ServiceName, target.LayerId, exception);
            await transactions.Catalog.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            return IsPermanentLayerExtentFailure(exception)
                ? SingleLayerRefreshOutcome.PermanentFailure()
                : SingleLayerRefreshOutcome.TransientFailure();
        }
    }

    private static bool IsPermanentLayerExtentFailure(Exception exception)
        => exception is PostgresException pg
           && pg.SqlState is PostgresErrorCodes.UndefinedTable
               or PostgresErrorCodes.UndefinedColumn
               or PostgresErrorCodes.InvalidSchemaName
               or PostgresErrorCodes.InsufficientPrivilege
               or PostgresErrorCodes.InvalidParameterValue;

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

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 8222,
            Level = LogLevel.Warning,
            Message = "Edited layer extent refresh failed for service {ServiceName} ({LayerCount} layers)")]
        public static partial void EditedServiceExtentRefreshFailed(
            ILogger logger, string serviceName, int layerCount, Exception exception);

        [LoggerMessage(
            EventId = 8223,
            Level = LogLevel.Warning,
            Message = "Edited layer extent refresh failed for service {ServiceName} layer {LayerId}")]
        public static partial void EditedLayerExtentRefreshFailed(
            ILogger logger, string serviceName, int layerId, Exception exception);
    }
}
