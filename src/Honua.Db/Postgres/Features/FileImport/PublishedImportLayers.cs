// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// The layers published from an imported table, directly or through its geometry-family views. A layer
// without a stored coordinate system serves the catalog default, EPSG:4326. Without the metadata
// catalog there are none.
internal static class PublishedImportLayers
{
    internal sealed record Table(string MetadataSchema, string Schema, string Name);

    internal enum Binding
    {
        Table,
        GeometryFamilyView
    }

    internal sealed record Layer(string Name, int Srid, Binding Binding);

    private const int CatalogDefaultSrid = 4326;

    // The imported table and its geometry-family views: every relation a layer can be published from.
    public static string[] BoundTables(string table)
        => [.. GeometryFamilyViews.Families.Select(family => GeometryFamilyViews.ViewName(table, family)).Prepend(table)];

    public static async Task<List<Layer>> ReadAsync(
        NpgsqlTransaction transaction, Table table, CancellationToken cancellationToken)
    {
        var layersTable = SchemaSearchPath.QualifyTable("layers", table.MetadataSchema);
        var layers = new List<Layer>();
        await using (var exists = new NpgsqlCommand("SELECT to_regclass(@layers) IS NOT NULL", transaction.Connection, transaction))
        {
            exists.Parameters.AddWithValue("@layers", layersTable);
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return layers;
            }
        }

        await using var command = new NpgsqlCommand($"""
            SELECT layer_name, COALESCE(NULLIF(storage_srid, 0), NULLIF(srid, 0), @defaultSrid), table_name = @table
            FROM {layersTable}
            WHERE table_schema = @schema
              AND table_name = ANY(@tables)
              AND COALESCE(storage_options ->> 'managedStore', 'false') <> 'true'
            ORDER BY layer_name;
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        command.Parameters.AddWithValue("@tables", BoundTables(table.Name));
        command.Parameters.AddWithValue("@defaultSrid", CatalogDefaultSrid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            layers.Add(new Layer(reader.GetString(0), reader.GetInt32(1), reader.GetBoolean(2) ? Binding.Table : Binding.GeometryFamilyView));
        }

        return layers;
    }

    public static async Task<List<string>> ReadManagedLayerNamesAsync(
        NpgsqlConnection connection, Table table, CancellationToken cancellationToken)
    {
        var layersTable = SchemaSearchPath.QualifyTable("layers", table.MetadataSchema);
        var names = new List<string>();
        await using (var exists = new NpgsqlCommand("SELECT to_regclass(@layers) IS NOT NULL", connection))
        {
            exists.Parameters.AddWithValue("@layers", layersTable);
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return names;
            }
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
