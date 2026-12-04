// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// The layers published directly from an imported table. Without the metadata catalog there are none.
internal static class PublishedImportLayers
{
    internal sealed record Table(string MetadataSchema, string Schema, string Name);

    internal sealed record Layer(string Name, int Srid);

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
            SELECT layer_name, COALESCE(NULLIF(storage_srid, 0), NULLIF(srid, 0), 0)
            FROM {layersTable}
            WHERE table_schema = @schema
              AND table_name = @table
              AND COALESCE(storage_options ->> 'managedStore', 'false') <> 'true'
            ORDER BY layer_name;
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            layers.Add(new Layer(reader.GetString(0), reader.GetInt32(1)));
        }

        return layers;
    }
}
