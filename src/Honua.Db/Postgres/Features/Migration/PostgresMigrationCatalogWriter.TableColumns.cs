// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class PostgresMigrationCatalogWriter
{
    public async Task<MigrationTableColumn[]?> ReadTableColumnsAsync(
        string connectionString,
        MigrationTableName table,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(table);

        await using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var columns = await ReadColumnNamesAsync(connection, table, cancellationToken).ConfigureAwait(false);
        if (columns.Count == 0)
        {
            return null;
        }

        await using var command = SourceRelationColumns.CreateCommand(connection, new(table.Schema, table.Table), transaction: null);
        var attributes = (await SourceRelationColumns.ReadAsync(command, cancellationToken).ConfigureAwait(false))
            .ToDictionary(static column => column.Name, StringComparer.Ordinal);
        var defaultKey = attributes.Values.Any(static attribute => attribute.IsPrimaryKey)
            ? null
            : columns.Find(static column => PostgreSqlLayerPublishingService.IsDefaultPrimaryKeyName(column.Name))?.Name;
        return [.. columns.Select(column => attributes.TryGetValue(column.Name, out var attribute)
            ? column with
            {
                SourceName = attribute.SourceName,
                IsKey = attribute.IsPrimaryKey || column.Name == defaultKey,
                IsBookkeeping = attribute.IsInternalImportColumn
            }
            : column)];
    }

    // Geometry columns are included; SourceRelationColumns lists attributes only.
    private static async Task<List<MigrationTableColumn>> ReadColumnNamesAsync(
        NpgsqlConnection connection,
        MigrationTableName table,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT a.attname, t.typname IN ('geometry', 'geography')
            FROM pg_catalog.pg_attribute AS a
            JOIN pg_catalog.pg_class AS c ON c.oid = a.attrelid
            JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_type AS t ON t.oid = a.atttypid
            WHERE n.nspname = @schema
              AND c.relname = @table
              AND c.relkind IN ('r', 'v', 'm', 'f', 'p')
              AND a.attnum > 0
              AND NOT a.attisdropped
            ORDER BY a.attnum;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("schema", table.Schema);
        command.Parameters.AddWithValue("table", table.Table);
        var columns = new List<MigrationTableColumn>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(new MigrationTableColumn { Name = reader.GetString(0), IsGeometry = reader.GetBoolean(1) });
        }

        return columns;
    }
}
