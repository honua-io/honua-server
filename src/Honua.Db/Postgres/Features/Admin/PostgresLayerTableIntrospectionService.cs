// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed class PostgresLayerTableIntrospectionService : ILayerTableIntrospectionService
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ISecureConnectionResolver? _secureConnectionResolver;
    private readonly IRequestSecretReferenceResolver? _secretReferenceResolver;

    public PostgresLayerTableIntrospectionService(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ISecureConnectionResolver? secureConnectionResolver = null,
        IRequestSecretReferenceResolver? secretReferenceResolver = null)
    {
        _connectionProvider = connectionProvider.ThrowIfNull();
        _secureConnectionResolver = secureConnectionResolver;
        _secretReferenceResolver = secretReferenceResolver;
    }

    public async Task<IReadOnlyList<IntrospectedTableColumn>?> GetTableColumnsAsync(
        LayerTableIntrospectionTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.TableName);

        var schema = string.IsNullOrWhiteSpace(target.SchemaName) ? "public" : target.SchemaName.Trim();
        var table = target.TableName.Trim();

        return await ExecuteWithTargetConnectionAsync(
            target,
            async (connection, ct) =>
            {
                if (!await TableOrViewExistsAsync(connection, schema, table, ct).ConfigureAwait(false))
                {
                    return (IReadOnlyList<IntrospectedTableColumn>?)null;
                }

                const string sql = """
                    SELECT
                        c.column_name,
                        c.data_type,
                        c.udt_name,
                        c.is_nullable,
                        c.character_maximum_length,
                        CASE WHEN pk.column_name IS NOT NULL THEN true ELSE false END AS is_primary_key,
                        (c.column_name IN ('properties', 'created_at') AND
                         col_description(to_regclass(format('%I.%I', c.table_schema, c.table_name)), c.ordinal_position)
                            = 'honua:import-bookkeeping:v1') IS TRUE AS is_internal_import_column
                    FROM information_schema.columns c
                    LEFT JOIN (
                        SELECT a.attname AS column_name
                        FROM pg_index i
                        JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
                        JOIN pg_class cl ON cl.oid = i.indrelid
                        JOIN pg_namespace n ON n.oid = cl.relnamespace
                        WHERE i.indisprimary
                          AND n.nspname = @schema
                          AND cl.relname = @table
                    ) pk ON pk.column_name = c.column_name
                    WHERE c.table_schema = @schema
                      AND c.table_name = @table
                    ORDER BY c.ordinal_position;
                    """;

                var columns = new List<IntrospectedTableColumn>();
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("@schema", schema);
                command.Parameters.AddWithValue("@table", table);

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var name = reader.GetString(0);
                    var dataType = reader.GetString(1);
                    var udtName = reader.GetString(2);
                    var isNullable = string.Equals(reader.GetString(3), "YES", StringComparison.OrdinalIgnoreCase);
                    var maxLength = reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4);
                    var isPrimaryKey = reader.GetBoolean(5);
                    var isInternalImport = reader.GetBoolean(6);

                    var (fieldType, isGeometry) = MapColumnType(dataType, udtName);
                    columns.Add(new IntrospectedTableColumn(
                        name,
                        dataType,
                        udtName,
                        fieldType,
                        isNullable,
                        maxLength,
                        isPrimaryKey,
                        isGeometry,
                        isInternalImport));
                }

                return (IReadOnlyList<IntrospectedTableColumn>?)columns;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<IntrospectedForeignKey>> GetForeignKeysAsync(
        LayerTableIntrospectionTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.TableName);

        var schema = string.IsNullOrWhiteSpace(target.SchemaName) ? "public" : target.SchemaName.Trim();
        var table = target.TableName.Trim();

        return await ExecuteWithTargetConnectionAsync(
            target,
            async (connection, ct) =>
            {
                const string sql = """
                    SELECT
                        con.conname AS constraint_name,
                        CASE
                            WHEN ref_ns.nspname = @schema AND ref_cls.relname = @table THEN true
                            ELSE false
                        END AS is_incoming,
                        CASE
                            WHEN ref_ns.nspname = @schema AND ref_cls.relname = @table THEN ref_att.attname
                            ELSE src_att.attname
                        END AS origin_field,
                        CASE
                            WHEN ref_ns.nspname = @schema AND ref_cls.relname = @table THEN src_att.attname
                            ELSE ref_att.attname
                        END AS destination_field,
                        CASE
                            WHEN ref_ns.nspname = @schema AND ref_cls.relname = @table THEN src_ns.nspname
                            ELSE ref_ns.nspname
                        END AS related_schema_name,
                        CASE
                            WHEN ref_ns.nspname = @schema AND ref_cls.relname = @table THEN src_cls.relname
                            ELSE ref_cls.relname
                        END AS related_table_name
                    FROM pg_constraint con
                    JOIN pg_class src_cls ON src_cls.oid = con.conrelid
                    JOIN pg_namespace src_ns ON src_ns.oid = src_cls.relnamespace
                    JOIN pg_class ref_cls ON ref_cls.oid = con.confrelid
                    JOIN pg_namespace ref_ns ON ref_ns.oid = ref_cls.relnamespace
                    JOIN pg_attribute src_att ON src_att.attrelid = con.conrelid AND src_att.attnum = con.conkey[1]
                    JOIN pg_attribute ref_att ON ref_att.attrelid = con.confrelid AND ref_att.attnum = con.confkey[1]
                    WHERE con.contype = 'f'
                      AND array_length(con.conkey, 1) = 1
                      AND array_length(con.confkey, 1) = 1
                      AND (
                          (ref_ns.nspname = @schema AND ref_cls.relname = @table)
                          OR (src_ns.nspname = @schema AND src_cls.relname = @table)
                      )
                    ORDER BY is_incoming DESC, related_schema_name, related_table_name, con.conname;
                    """;

                var foreignKeys = new List<IntrospectedForeignKey>();
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("@schema", schema);
                command.Parameters.AddWithValue("@table", table);

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    foreignKeys.Add(new IntrospectedForeignKey(
                        ConstraintName: reader.GetString(0),
                        IsIncoming: reader.GetBoolean(1),
                        OriginField: reader.GetString(2),
                        DestinationField: reader.GetString(3),
                        RelatedSchemaName: reader.GetString(4),
                        RelatedTableName: reader.GetString(5)));
                }

                return (IReadOnlyList<IntrospectedForeignKey>)foreignKeys;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TableOrViewExistsAsync(
        NpgsqlConnection connection,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = @schema
                  AND table_name = @table
                  AND table_type IN ('BASE TABLE', 'FOREIGN TABLE', 'VIEW')
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is bool exists && exists;
    }

    private static (MetadataV2FieldType FieldType, bool IsGeometry) MapColumnType(string dataType, string udtName)
    {
        if (string.Equals(dataType, "geometry", StringComparison.OrdinalIgnoreCase)
            || string.Equals(udtName, "geometry", StringComparison.OrdinalIgnoreCase))
        {
            return (MetadataV2FieldType.Geometry, true);
        }

        if (string.Equals(dataType, "geography", StringComparison.OrdinalIgnoreCase)
            || string.Equals(udtName, "geography", StringComparison.OrdinalIgnoreCase))
        {
            return (MetadataV2FieldType.Geography, true);
        }

        return (PublishFieldTypePolicy.MapPostgresType(dataType), false);
    }

    private async Task<T> ExecuteWithTargetConnectionAsync<T>(
        LayerTableIntrospectionTarget target,
        Func<NpgsqlConnection, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (target.IsManagedConnection
            || string.IsNullOrWhiteSpace(target.ConnectionId)
            || string.Equals(target.ConnectionId, "managed", StringComparison.OrdinalIgnoreCase))
        {
            await using var managed = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await action(managed.Connection, cancellationToken).ConfigureAwait(false);
        }

        string? connectionString = null;
        if (_secureConnectionResolver is not null)
        {
            connectionString = Guid.TryParse(target.ConnectionId, out var guid)
                ? await _secureConnectionResolver.ResolveConnectionStringAsync(guid, cancellationToken).ConfigureAwait(false)
                : await _secureConnectionResolver.ResolveConnectionStringAsync(target.ConnectionId, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(target.SecretRef) && _secretReferenceResolver is not null)
        {
            connectionString = await _secretReferenceResolver.ResolveAsync(target.SecretRef, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Unable to resolve database connection '{target.ConnectionId}' for table introspection.");
        }

        await using var external = new NpgsqlConnection(connectionString);
        await external.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await action(external, cancellationToken).ConfigureAwait(false);
    }
}
