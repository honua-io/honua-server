// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// The layers published from an imported table, directly or through its geometry-family views. A layer
// without a stored coordinate system serves the catalog default, EPSG:4326. Without the metadata
// catalog there are none. A layer that reads another database is not published from this one's table.
internal static class PublishedImportLayers
{
    internal sealed record Table(string MetadataSchema, string Schema, string Name);

    // ServiceName is null when the import will not be published.
    internal sealed record IntendedPublication(Table Table, string? ServiceName);

    internal enum Binding
    {
        Table,
        GeometryFamilyView
    }

    internal sealed record Layer(string Name, int Srid, Binding Binding)
    {
        public required int Id { get; init; }

        public required string SourceTable { get; init; }

        public required int ServedSrid { get; init; }

        public string? GeometryType { get; init; }

        public string? KeyColumn { get; init; }

        public string? GeometryColumn { get; init; }
    }

    // True for a catalog row "layer" that serves the rows of @tables in @schema of this database.
    public const string ReadsTheTable = """
        layer.table_schema = @schema
              AND layer.table_name = ANY(@tables)
              AND layer.source_connection_id IS NULL
              AND COALESCE(layer.storage_options ->> 'managedStore', 'false') <> 'true'
        """;

    private const int CatalogDefaultSrid = 4326;

    // The imported table and its geometry-family views: every relation a layer can be published from.
    public static string[] BoundTables(string table) => GeometryFamilyViewNames.BoundRelations(table);

    public static async Task<List<Layer>> ReadAsync(
        NpgsqlTransaction transaction, Table table, CancellationToken cancellationToken)
    {
        var layersTable = SchemaSearchPath.QualifyTable("layers", table.MetadataSchema);
        var layers = new List<Layer>();
        if (!await HasLayerCatalogAsync(transaction.Connection!, table, cancellationToken).ConfigureAwait(false))
        {
            return layers;
        }

        await using var command = new NpgsqlCommand($"""
            SELECT layer_name, COALESCE(NULLIF(storage_srid, 0), NULLIF(srid, 0), @defaultSrid), table_name = @table,
                   table_name, COALESCE(NULLIF(srid, 0), NULLIF(storage_srid, 0), @defaultSrid),
                   NULLIF(geometry_type, ''), NULLIF(primary_key_column, ''), layer_id,
                   NULLIF(geometry_column, '')
            FROM {layersTable} layer
            WHERE {ReadsTheTable}
            ORDER BY layer_name;
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        command.Parameters.AddWithValue("@tables", BoundTables(table.Name));
        command.Parameters.AddWithValue("@defaultSrid", CatalogDefaultSrid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            layers.Add(new Layer(reader.GetString(0), reader.GetInt32(1), reader.GetBoolean(2) ? Binding.Table : Binding.GeometryFamilyView)
            {
                Id = reader.GetInt32(7),
                SourceTable = reader.GetString(3),
                ServedSrid = reader.GetInt32(4),
                GeometryType = reader.IsDBNull(5) ? null : reader.GetString(5),
                KeyColumn = reader.IsDBNull(6) ? null : reader.GetString(6),
                GeometryColumn = reader.IsDBNull(8) ? null : reader.GetString(8)
            });
        }

        return layers;
    }

    // An import that will be published to a service is refused while a layer outside that service reads the
    // table, directly or through a geometry-family view: the import would change what that layer serves.
    public static async Task ThrowIfPublishedByAnotherServiceAsync(
        NpgsqlTransaction transaction, IntendedPublication publication, CancellationToken cancellationToken)
    {
        var (table, publishingServiceName) = publication;
        if (publishingServiceName is null || !await HasLayerCatalogAsync(transaction.Connection!, table, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await using var command = new NpgsqlCommand($"""
            SELECT layer.layer_name
            FROM {SchemaSearchPath.QualifyTable("layers", table.MetadataSchema)} layer
            WHERE {ReadsTheTable}
              AND NOT EXISTS (
                  SELECT 1 FROM {SchemaSearchPath.QualifyTable("service_layers", table.MetadataSchema)} link
                  WHERE link.layer_id = layer.layer_id AND link.service_name = @serviceName)
            ORDER BY layer.layer_name
            LIMIT 1;
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@tables", BoundTables(table.Name));
        command.Parameters.AddWithValue("@serviceName", publishingServiceName);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string layerName)
        {
            throw new ImportTargetPublishedElsewhereException(layerName);
        }
    }

    private static async Task<bool> HasLayerCatalogAsync(
        NpgsqlConnection connection, Table table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@layers) IS NOT NULL", connection);
        command.Parameters.AddWithValue("@layers", SchemaSearchPath.QualifyTable("layers", table.MetadataSchema));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    public static async Task<List<string>> ReadManagedLayerNamesAsync(
        NpgsqlConnection connection, Table table, CancellationToken cancellationToken)
    {
        var layersTable = SchemaSearchPath.QualifyTable("layers", table.MetadataSchema);
        var names = new List<string>();
        if (!await HasLayerCatalogAsync(connection, table, cancellationToken).ConfigureAwait(false))
        {
            return names;
        }

        await using var command = new NpgsqlCommand($"""
            SELECT layer_name
            FROM {layersTable}
            WHERE COALESCE(storage_options ->> 'managedStore', 'false') = 'true'
              AND (
                (table_schema = @schema AND table_name = ANY(@tables))
                OR (storage_options ->> 'sourceSchema' = @schema AND storage_options ->> 'sourceTable' = ANY(@tables))
              )
            ORDER BY layer_name;
            """, connection);
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@tables", BoundTables(table.Name));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
