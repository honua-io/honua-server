// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: canonical feature snapshot refresh.
//
// Rebuilds a published layer's rows in the canonical `features` table from its live source
// table. Publishing materializes a one-time snapshot (MaterializeLayerFeaturesAsync) that the
// server-side MVT/tile path reads, while the feature-query paths read the live source table.
// Re-importing or updating the source therefore leaves the snapshot â€” and the tiles built from
// it â€” silently stale. These helpers delete the layer's stale snapshot rows
// and re-insert them from the live source within a single transaction so tiles stay consistent
// with the live data the query paths serve.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Npgsql;
using NpgsqlTypes;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    public Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
        string connectionString,
        int layerId,
        CancellationToken cancellationToken = default)
        => RefreshMaterializedFeaturesAsync(connectionString, layerId, null, cancellationToken);

    public async Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
        string connectionString,
        int layerId,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
        => await RefreshMaterializedFeaturesAsync(new SourceLayerRefreshRequest(connectionString, layerId, connectionId), cancellationToken)
            .ConfigureAwait(false);

    public async Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
        SourceLayerRefreshRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (connectionString, layerId, connectionId) = request;
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var metadata = await ResolveMaterializeRefreshMetadataByIdAsync(
                new SourceRefresh(connectionString, [], connectionId),
                layerId,
                cancellationToken)
            .ConfigureAwait(false);
        if (metadata == null)
        {
            return null;
        }

        var storageScope = new LayerStorageScope(connectionId,
            metadata.IsManagedStore ? new HashSet<int> { layerId } : null);
        await ValidateTenantAccessAsync(null, new HashSet<int> { layerId }, storageScope, cancellationToken).ConfigureAwait(false);

        if (metadata.IsManagedStore)
        {
            // A managed-store layer has no source table: its rows ARE the managed store and
            // carry the layer's edits, so rebuilding them would delete every edit.
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"Layer {layerId.ToString(CultureInfo.InvariantCulture)} keeps its features in the managed feature store and has no source table to refresh from.");
        }

        var refresh = await DescribeSourceRefreshAsync(new(connectionString, [metadata], connectionId), cancellationToken).ConfigureAwait(false);
        return await RefreshSourceLayerAsync(refresh, request.ColumnsToPublish, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
        string connectionString,
        string? schema,
        string table,
        CancellationToken cancellationToken = default)
        => RefreshMaterializedFeaturesForSourceTableAsync(connectionString, schema, table, null, cancellationToken);

    public async Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
        string connectionString,
        string? schema,
        string table,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        var source = new SourceRefresh(connectionString, [], connectionId);
        var layerMetadata = await ResolveMaterializeRefreshMetadataBySourceAsync(source, schema, table, cancellationToken)
            .ConfigureAwait(false);
        if (layerMetadata.Count == 0)
        {
            return [];
        }

        await ValidateTenantAccessAsync(null, layerMetadata.Select(metadata => metadata.LayerId).ToHashSet(), new LayerStorageScope(connectionId), cancellationToken)
            .ConfigureAwait(false);
        var refresh = await DescribeSourceRefreshAsync(new(connectionString, layerMetadata, connectionId), cancellationToken).ConfigureAwait(false);
        if (await FollowSourceColumnChangesAsync(refresh, cancellationToken).ConfigureAwait(false))
        {
            layerMetadata = await ResolveMaterializeRefreshMetadataBySourceAsync(source, schema, table, cancellationToken)
                .ConfigureAwait(false);
        }

        return await RebuildEachLayerSnapshotAsync(refresh, layerMetadata, cancellationToken).ConfigureAwait(false);
    }

    // Each Layer commits on its own, so one failure leaves the others refreshed. The failure names those
    // committed Layers so their caches are dropped; a Layer whose source is gone counts as not refreshed.
    // Cancellation and access denial stop the loop, still naming the Layers committed before them.
    private async Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RebuildEachLayerSnapshotAsync(
        SourceRefresh refresh, IReadOnlyList<MaterializeRefreshMetadata> layers, CancellationToken cancellationToken)
    {
        var committed = new List<MaterializedFeatureRefreshResult>(layers.Count);
        var failures = new List<Exception>();
        foreach (var metadata in layers)
        {
            try
            {
                committed.Add(await RebuildLayerSnapshotAsync(refresh, metadata, cancellationToken).ConfigureAwait(false)
                    ?? throw SourceNoLongerExists(metadata));
            }
            catch (SnapshotRefreshIncompleteException partial)
            {
                committed.AddRange(partial.Committed);
                failures.Add(partial.InnerException ?? partial);
            }
            catch (Exception exception) when (!StopsSourceRefresh(exception))
            {
                failures.Add(exception);
            }
            catch (Exception stop) when (committed.Count > 0)
            {
                throw SnapshotRefreshIncompleteException.ForFailures(committed, [.. failures, stop]);
            }
        }

        return failures.Count == 0 ? committed : throw SnapshotRefreshIncompleteException.ForFailures(committed, failures);
    }

    private static bool StopsSourceRefresh(Exception exception)
        => exception is OperationCanceledException or UnauthorizedAccessException
            or LayerPublishingException { ErrorKind: LayerPublishingErrorKind.NotFound };

    private static LayerPublishingException SourceNoLongerExists(MaterializeRefreshMetadata metadata)
        => new(
            LayerPublishingErrorKind.Validation,
            $"Layer '{metadata.LayerName}' was not refreshed: its source '{metadata.Schema}.{metadata.Table}' no longer exists.",
            metadata.LayerId);

    private sealed record CommittedSnapshot(DataExtentTarget Target, MaterializedFeatureRefreshResult Refreshed);

    // The rows are already committed, so a failed extent refresh still reports the Layer as serving them.
    private async Task<MaterializedFeatureRefreshResult> RefreshCommittedSnapshotExtentsAsync(
        PublicationDatabases databases, CommittedSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            await RefreshDataExtentsAsync(databases, snapshot.Target, cancellationToken).ConfigureAwait(false);
            return snapshot.Refreshed;
        }
        catch (Exception exception)
        {
            throw new SnapshotRefreshIncompleteException(
                $"Layer '{snapshot.Refreshed.LayerName}' serves its refreshed rows, but its extent was not updated.",
                [snapshot.Refreshed],
                exception);
        }
    }

    private async Task<MaterializedFeatureRefreshResult?> RebuildLayerSnapshotAsync(
        SourceRefresh refresh, MaterializeRefreshMetadata metadata, CancellationToken cancellationToken)
    {
        var connectionString = refresh.ConnectionString;
        var connectionId = refresh.ConnectionId;
        await ValidateTenantAccessAsync(null, new HashSet<int> { metadata.LayerId }, new LayerStorageScope(connectionId), cancellationToken).ConfigureAwait(false);
        // Re-introspect the live source table so the rebuilt snapshot picks up any source
        // schema changes and so the projected attributes match what the layer published.
        var tableInfo = string.IsNullOrWhiteSpace(metadata.GeometryColumn)
            ? await ResolveTableInfoForValidationAsync(
                    connectionString,
                    metadata.Schema,
                    metadata.Table,
                    cancellationToken)
                .ConfigureAwait(false)
            : await ResolveTableInfoAsync(
                    connectionString,
                    metadata.Schema,
                    metadata.Table,
                    cancellationToken)
                .ConfigureAwait(false);
        if (tableInfo == null)
        {
            // Source table is gone; leave the existing snapshot untouched rather than
            // wiping the canonical rows the tile path still serves.
            return null;
        }

        var sourceColumns = await ReadSourceColumnsAsync(refresh.SourceOf([metadata]), cancellationToken).ConfigureAwait(false);
        var snapshotAttributes = SelectMaterializedAttributes(
            tableInfo,
            metadata.FieldNames
                .Select(name => new SnapshotAttribute(name, sourceColumns.GetValueOrDefault(name) ?? name))
                .ToList(),
            metadata.GeometryColumn);

        await using var databases = await OpenPublicationDatabasesAsync(connectionString, connectionId, cancellationToken)
            .ConfigureAwait(false);
        // A layer over another database reads its live source and keeps no snapshot rows, but its key is still checked.
        var materializedCount = databases.SourceIsCatalog
            ? await RebuildSnapshotRowsAsync(databases.Source, new SnapshotRebuild(metadata, snapshotAttributes, connectionId), cancellationToken)
                .ConfigureAwait(false)
            : await RequireUniqueLiveSourceKeyAsync(databases.Source, metadata, cancellationToken).ConfigureAwait(false);

        var refreshed = new MaterializedFeatureRefreshResult
        {
            StorageLayerId = metadata.LayerId,
            LayerName = metadata.LayerName,
            Schema = metadata.Schema,
            Table = metadata.Table,
            MaterializedFeatureCount = materializedCount,
            UnpublishedSourceColumns = [.. FindUnpublishedSourceColumns(
                    tableInfo, [.. snapshotAttributes.Select(static attribute => attribute.SourceColumn)], metadata.GeometryColumn)
                .Select(static column => column.Name)],
        };
        return await RefreshCommittedSnapshotExtentsAsync(
            databases, new CommittedSnapshot(new DataExtentTarget(metadata.LayerId, connectionId), refreshed), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<int> RequireUniqueLiveSourceKeyAsync(
        NpgsqlConnection source, MaterializeRefreshMetadata metadata, CancellationToken cancellationToken)
    {
        await using var transaction = await source.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        await RequireUniqueSourceKeyInTransactionAsync(
                transaction, new SourceKeyCandidate(metadata.Schema, metadata.Table, metadata.PrimaryKeyColumn), cancellationToken)
            .ConfigureAwait(false);
        return 0;
    }

    private sealed record SnapshotRebuild(MaterializeRefreshMetadata Layer, List<SnapshotAttribute> Attributes, Guid? ConnectionId);

    private async Task<int> RebuildSnapshotRowsAsync(
        NpgsqlConnection connection, SnapshotRebuild rebuild, CancellationToken cancellationToken)
    {
        var metadata = rebuild.Layer;
        // Keep delete-and-copy atomic, with one source snapshot across the key check and all pages.
        await using var transaction = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        await RequireUniqueSourceKeyInTransactionAsync(
                transaction,
                new SourceKeyCandidate(metadata.Schema, metadata.Table, metadata.PrimaryKeyColumn),
                cancellationToken)
            .ConfigureAwait(false);

        await SkipChangeLogForSnapshotLoadAsync(transaction, cancellationToken).ConfigureAwait(false);
        await DeleteLayerFeaturesAsync(connection, transaction, metadata.LayerId, cancellationToken)
            .ConfigureAwait(false);

        var materializedCount = await MaterializeLayerFeaturesAsync(
                connection,
                transaction,
                metadata.LayerId,
                metadata.Schema,
                metadata.Table,
                metadata.GeometryColumn,
                metadata.Srid,
                rebuild.Attributes,
                featuresSchema: null,
                cancellationToken)
            .ConfigureAwait(false);

        await ValidateTenantAccessAsync(null, new HashSet<int> { metadata.LayerId }, new LayerStorageScope(rebuild.ConnectionId), cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        Log.LayerSnapshotRefreshed(_logger, metadata.LayerId, materializedCount);
        return materializedCount;
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadSourceColumnsAsync(
        RefreshedSource source, CancellationToken cancellationToken)
    {
        var (graph, _) = await LoadCurrentOrEmptyGraphAsync(null, cancellationToken).ConfigureAwait(false);
        return (FindRefreshedResource(graph, source)?.SchemaFields ?? [])
            .Where(static field => field.SourceColumn is not null)
            .ToDictionary(static field => field.Name, static field => field.SourceColumn!, StringComparer.OrdinalIgnoreCase);
    }

    private static List<SnapshotAttribute> SelectMaterializedAttributes(
        TableInfo tableInfo,
        IReadOnlyList<SnapshotAttribute> publishedAttributes,
        string? geometryColumn)
    {
        // Mirror the publish-time projection: every published, non-geometry source column is
        // folded into the canonical `attributes` JSONB (the primary key is included too, exactly
        // as MaterializeLayerFeaturesAsync does at publish). Order by the layer's field order so
        // the rebuilt JSONB matches the original snapshot shape.
        var (exactLookup, caseInsensitiveLookup) = BuildColumnLookups(tableInfo.Columns);
        var selected = new List<SnapshotAttribute>(publishedAttributes.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var published in publishedAttributes)
        {
            if (!string.IsNullOrWhiteSpace(geometryColumn)
                && string.Equals(published.SourceColumn, geometryColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (column, ambiguousMatches) = ResolveColumnByName(published.SourceColumn, exactLookup, caseInsensitiveLookup);
            if (ambiguousMatches is not null)
            {
                throw AmbiguousColumn(published.FieldName, ambiguousMatches);
            }

            if (column is not null && seen.Add(column.Name))
            {
                selected.Add(published with { SourceColumn = column.Name });
            }
        }

        return selected;
    }

    private async Task DeleteLayerFeaturesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int layerId,
        CancellationToken cancellationToken)
    {
        var featuresTable = await ResolveCanonicalFeaturesTableAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        var sql = $"""
            DELETE FROM {featuresTable}
            WHERE layer_id = @layerId;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        await ExecuteSnapshotCommandAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private const string MaterializeRefreshMetadataSelect = """
        SELECT
            layer_id,
            layer_name,
            table_schema,
            table_name,
            geometry_column,
            COALESCE(NULLIF(srid, 0), NULLIF(storage_srid, 0), @catalogSrid) AS layer_srid,
            COALESCE(storage_options ->> 'managedStore', 'false') = 'true' AS managed_store,
            primary_key_column
        """;

    private async Task<MaterializeRefreshMetadata?> ResolveMaterializeRefreshMetadataByIdAsync(
        SourceRefresh source,
        int layerId,
        CancellationToken cancellationToken)
    {
        await using var databases = await OpenPublicationDatabasesAsync(source.ConnectionString, source.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        var connection = databases.Catalog;

        var sql = $"""
            {MaterializeRefreshMetadataSelect}
            FROM {LayersTable}
            WHERE layer_id = @layerId
              AND source_connection_id IS NOT DISTINCT FROM @sourceConnectionId
              AND COALESCE(storage_options->>'managedCopy', 'false') <> 'true';
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@layerId", layerId);
        AddSourceConnectionParameter(command, databases.ForeignConnectionId);
        command.Parameters.AddWithValue("@catalogSrid", CatalogExtentSrid);

        MaterializeRefreshMetadata? metadata;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            metadata = await ReadMaterializeRefreshMetadataAsync(reader, cancellationToken).ConfigureAwait(false);
        }

        if (metadata == null)
        {
            return null;
        }

        var fieldNames = await ReadLayerFieldNamesAsync(connection, metadata.LayerId, cancellationToken)
            .ConfigureAwait(false);
        return metadata with { FieldNames = fieldNames };
    }

    private async Task<IReadOnlyList<MaterializeRefreshMetadata>> ResolveMaterializeRefreshMetadataBySourceAsync(
        SourceRefresh source,
        string? schema,
        string table,
        CancellationToken cancellationToken)
    {
        await using var databases = await OpenPublicationDatabasesAsync(source.ConnectionString, source.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        var connection = databases.Catalog;

        // When the caller knows the resolved schema, constrain by it; otherwise match every
        // published layer for the table name (the import path may not know which schema its
        // table resolved to). @schema is NULL in the latter case.
        var sql = $"""
            {MaterializeRefreshMetadataSelect}
            FROM {LayersTable}
            WHERE (
                table_name = @table
                OR table_name = @pointView
                OR table_name = @lineView
                OR table_name = @polygonView)
              AND (@schema IS NULL OR table_schema = @schema)
              AND source_connection_id IS NOT DISTINCT FROM @sourceConnectionId
              AND NULLIF(geometry_column, '') IS NOT NULL
              -- Managed-store layers own their rows; a source-table refresh must never
              -- rebuild them (honua-server#4859).
              AND COALESCE(storage_options ->> 'managedStore', 'false') <> 'true'
            ORDER BY layer_id;
            """;

        var bases = new List<MaterializeRefreshMetadata>();
        await using (var command = new NpgsqlCommand(sql, connection))
        {
            // Npgsql cannot infer a type for NULL when the parameter is also used by
            // an IS NULL branch. The file-import path intentionally passes no schema,
            // so bind the parameter as text explicitly instead of sending an untyped
            // DBNull that PostgreSQL rejects with 42P08.
            command.Parameters.Add("@schema", NpgsqlDbType.Text).Value =
                string.IsNullOrWhiteSpace(schema) ? DBNull.Value : schema;
            command.Parameters.AddWithValue("@table", table);
            command.Parameters.AddWithValue("@pointView", GeometryFamilyViews.ViewName(table, "Point"));
            command.Parameters.AddWithValue("@lineView", GeometryFamilyViews.ViewName(table, "LineString"));
            command.Parameters.AddWithValue("@polygonView", GeometryFamilyViews.ViewName(table, "Polygon"));
            command.Parameters.AddWithValue("@catalogSrid", CatalogExtentSrid);
            AddSourceConnectionParameter(command, databases.ForeignConnectionId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var metadata = await ReadMaterializeRefreshMetadataAsync(reader, cancellationToken).ConfigureAwait(false);
                if (metadata == null)
                {
                    break;
                }

                bases.Add(metadata);
            }
        }

        if (bases.Count == 0)
        {
            return [];
        }

        var resolved = new List<MaterializeRefreshMetadata>(bases.Count);
        foreach (var metadata in bases)
        {
            var fieldNames = await ReadLayerFieldNamesAsync(connection, metadata.LayerId, cancellationToken)
                .ConfigureAwait(false);
            resolved.Add(metadata with { FieldNames = fieldNames });
        }

        return resolved;
    }

    private static async Task<MaterializeRefreshMetadata?> ReadMaterializeRefreshMetadataAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new MaterializeRefreshMetadata(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt32(5),
            reader.GetBoolean(6),
            [])
        {
            PrimaryKeyColumn = reader.IsDBNull(7) ? null : reader.GetString(7)
        };
    }

    private async Task<IReadOnlyList<string>> ReadLayerFieldNamesAsync(
        NpgsqlConnection connection,
        int layerId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT field_name
            FROM {LayerFieldsTable}
            WHERE layer_id = @layerId
            ORDER BY field_order, field_name;
            """;

        var fieldNames = new List<string>();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@layerId", layerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            fieldNames.Add(reader.GetString(0));
        }

        return fieldNames;
    }

    private sealed record MaterializeRefreshMetadata(
        int LayerId,
        string LayerName,
        string Schema,
        string Table,
        string? GeometryColumn,
        int Srid,
        bool IsManagedStore,
        IReadOnlyList<string> FieldNames)
    {
        public string? PrimaryKeyColumn { get; init; }
    }
}
