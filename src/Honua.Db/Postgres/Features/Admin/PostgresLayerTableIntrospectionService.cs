// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// Reads single-column foreign keys from the system catalog over one connection to the layer's database.
internal sealed class PostgresLayerTableIntrospectionService(
    IAdoNetDatabaseConnectionProvider serverDatabase,
    ISecureConnectionResolver connectionResolver) : ILayerTableIntrospectionService
{
    private const string ForeignKeySql = """
        WITH layer_table AS (
            SELECT table_class.oid
            FROM pg_catalog.pg_class table_class
            JOIN pg_catalog.pg_namespace table_namespace ON table_namespace.oid = table_class.relnamespace
            WHERE table_namespace.nspname = @schema AND table_class.relname = @table
        ),
        single_column_keys AS (
            SELECT constraint_row.conname, constraint_row.conrelid, constraint_row.confrelid,
                   constraint_row.conkey[1] AS referencing_column, constraint_row.confkey[1] AS referenced_column
            FROM pg_catalog.pg_constraint constraint_row
            WHERE constraint_row.contype = 'f'
              AND pg_catalog.array_length(constraint_row.conkey, 1) = 1
              AND (constraint_row.conrelid IN (SELECT oid FROM layer_table)
                   OR constraint_row.confrelid IN (SELECT oid FROM layer_table))
        )
        SELECT foreign_key.conname,
               foreign_key.confrelid IN (SELECT oid FROM layer_table) AND foreign_key.conrelid NOT IN (SELECT oid FROM layer_table),
               CASE WHEN foreign_key.conrelid IN (SELECT oid FROM layer_table) THEN referencing.attname ELSE referenced.attname END,
               CASE WHEN foreign_key.conrelid IN (SELECT oid FROM layer_table) THEN referenced.attname ELSE referencing.attname END,
               related_namespace.nspname,
               related_class.relname
        FROM single_column_keys foreign_key
        JOIN pg_catalog.pg_attribute referencing
            ON referencing.attrelid = foreign_key.conrelid AND referencing.attnum = foreign_key.referencing_column
        JOIN pg_catalog.pg_attribute referenced
            ON referenced.attrelid = foreign_key.confrelid AND referenced.attnum = foreign_key.referenced_column
        JOIN pg_catalog.pg_class related_class
            ON related_class.oid = CASE WHEN foreign_key.conrelid IN (SELECT oid FROM layer_table)
                                        THEN foreign_key.confrelid ELSE foreign_key.conrelid END
        JOIN pg_catalog.pg_namespace related_namespace ON related_namespace.oid = related_class.relnamespace
        ORDER BY 2 DESC, 5, 6, 1
        """;

    public async Task<IReadOnlyList<IntrospectedForeignKey>> GetForeignKeysAsync(
        LayerTableIntrospectionTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.ConnectionId is null)
        {
            await using var lease = await serverDatabase.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await ReadForeignKeysAsync(lease.Connection, target, cancellationToken).ConfigureAwait(false);
        }

        var connectionString = Guid.TryParse(target.ConnectionId, out var connectionId)
            ? await connectionResolver.ResolveConnectionStringAsync(connectionId, cancellationToken).ConfigureAwait(false)
            : await connectionResolver.ResolveConnectionStringAsync(target.ConnectionId, cancellationToken).ConfigureAwait(false);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadForeignKeysAsync(connection, target, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<IntrospectedForeignKey>> ReadForeignKeysAsync(
        NpgsqlConnection connection, LayerTableIntrospectionTarget target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ForeignKeySql, connection);
        command.Parameters.AddWithValue("@schema", target.SchemaName);
        command.Parameters.AddWithValue("@table", target.TableName);
        var foreignKeys = new List<IntrospectedForeignKey>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            foreignKeys.Add(new IntrospectedForeignKey
            {
                ConstraintName = reader.GetString(0),
                Direction = reader.GetBoolean(1) ? ForeignKeyDirection.Incoming : ForeignKeyDirection.Outgoing,
                OriginField = reader.GetString(2),
                DestinationField = reader.GetString(3),
                RelatedSchemaName = reader.GetString(4),
                RelatedTableName = reader.GetString(5),
            });
        }

        return foreignKeys;
    }
}
