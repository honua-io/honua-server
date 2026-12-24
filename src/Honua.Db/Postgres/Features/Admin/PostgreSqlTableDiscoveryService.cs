// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Security;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed record PostgreSqlTableDiscoveryOptions(
    ISchemaContext? SchemaContext = null,
    PostgresSchemaConfiguration? SchemaConfiguration = null,
    Func<string, CancellationToken, ValueTask<NpgsqlConnection>>? ConnectionFactory = null)
{
    public ServerFeatureTable? ServerFeatureTable { get; init; }
}

internal sealed class PostgreSqlTableDiscoveryService(
    ILogger<PostgreSqlTableDiscoveryService> logger,
    PostgreSqlTableDiscoveryOptions options) : ITableDiscoveryService
{
    private readonly ILogger<PostgreSqlTableDiscoveryService> _logger = logger;
    private readonly ISchemaContext? _schemaContext = options.SchemaContext;
    private readonly PostgresSchemaConfiguration _schemaConfiguration = options.SchemaConfiguration ?? new PostgresSchemaConfiguration(
        PostgresSchemaConfiguration.DefaultMetadataSchema,
        PostgresSchemaConfiguration.DefaultDataSchema,
        [PostgresSchemaConfiguration.DefaultDataSchema, "public"]);

    public PostgreSqlTableDiscoveryService(
        ILogger<PostgreSqlTableDiscoveryService> logger,
        ISchemaContext? schemaContext = null,
        PostgresSchemaConfiguration? schemaConfiguration = null)
        : this(logger, new PostgreSqlTableDiscoveryOptions(schemaContext, schemaConfiguration))
    {
    }

    private async ValueTask<NpgsqlConnection> CreateConnectionAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        if (options.ConnectionFactory is not null)
        {
            return await options.ConnectionFactory(connectionString, cancellationToken).ConfigureAwait(false);
        }

        return new NpgsqlConnection(connectionString);
    }

    public async Task<List<TableInfo>> DiscoverPostGisTablesAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionString);

        try
        {
            await using var connection = await CreateConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false);
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbException or TimeoutException or System.Security.Authentication.AuthenticationException)
            {
                throw new ServiceUnavailableException("The database connection could not be opened.", ex);
            }

            if (!await PostGisPresence.IsInstalledAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                throw new DataConnectionUnusableException(ConnectionFailureReason.PostGisMissing);
            }

            return await DiscoverPostGisTablesCoreAsync(connection, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            TableDiscoveryLog.PostGisDiscoveryError(_logger, ex);
            throw;
        }
    }

    public async Task<List<TableInfo>> DiscoverPostGisTablesAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        try
        {
            // Unwrap provider wrappers (e.g., SemaphoreReleasingConnection) so
            // this overload accepts both raw NpgsqlConnection and connections
            // handed out by the gated provider.
            var npgsqlConnection = connection.RequireNpgsqlConnection();

            return await DiscoverPostGisTablesCoreAsync(npgsqlConnection, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            TableDiscoveryLog.PostGisDiscoveryError(_logger, ex);
            throw;
        }
    }

    public async Task<TableInfo?> DiscoverNonSpatialTableAsync(
        DbConnection connection,
        string schema,
        string table,
        CancellationToken cancellationToken = default)
    {
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(connection);
        var postgres = connection.RequireNpgsqlConnection();

        return await DiscoverNonSpatialTableAsync(postgres, schema, table, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TableInfo?> DiscoverTableAsync(
        DbConnection connection,
        TableDiscoveryLookup lookup,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lookup);
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, lookup.Schema))
        {
            return null;
        }

        var postgres = connection.RequireNpgsqlConnection();
        return await DiscoverPostGisTableAsync(
                postgres,
                new PostGisTableLookup
                {
                    Schema = lookup.Schema,
                    Table = lookup.Table,
                    GeometryColumn = lookup.GeometryColumn
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<TableInfo?> DiscoverManagedFeatureTableAsync(
        DbConnection connection,
        ManagedFeatureTableLookup lookup,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lookup);
        var postgres = connection.RequireNpgsqlConnection();
        var targetSchema = await ResolveManagedFeatureSchemaAsync(postgres, lookup.Schema, cancellationToken)
            .ConfigureAwait(false);
        if (targetSchema is null)
        {
            return null;
        }

        return await DescribeManagedFeatureTableAsync(
                postgres,
                new ManagedFeatureTableLookup { Schema = targetSchema, GeometryColumn = lookup.GeometryColumn },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string?> ResolveManagedFeatureSchemaAsync(
        NpgsqlConnection postgres,
        string? schema,
        CancellationToken cancellationToken)
    {
        var requestedSchema = string.IsNullOrWhiteSpace(schema) ? null : schema.Trim();
        if (options.ServerFeatureTable is not null)
        {
            var serverTable = await options.ServerFeatureTable.FindOnAsync(postgres, cancellationToken).ConfigureAwait(false);
            if (serverTable is null)
            {
                return null;
            }

            return requestedSchema is null || string.Equals(serverTable.Schema, requestedSchema, StringComparison.OrdinalIgnoreCase)
                ? serverTable.Schema
                : null;
        }

        var configuredSchema = PostgresSchemaConfiguration.ResolveFeatureStoreSchema(_schemaConfiguration.MetadataSchema);
        return requestedSchema is null || string.Equals(requestedSchema, configuredSchema, StringComparison.OrdinalIgnoreCase)
            ? configuredSchema
            : null;
    }

    private const string ManagedFeatureTableLookupSql = """
        SELECT candidate.schema, candidate.table_name, candidate.geometry_column,
               candidate.geometry_type, candidate.srid, candidate.is_geography,
               coalesce(attribute.attnotnull, false) AS is_geometry_required
        FROM (
            SELECT
                f_table_schema as schema,
                f_table_name as table_name,
                f_geometry_column as geometry_column,
                type as geometry_type,
                srid,
                false as is_geography
            FROM geometry_columns
            WHERE f_table_schema = @schema
              AND f_table_name = @table
            UNION ALL
            SELECT
                f_table_schema as schema,
                f_table_name as table_name,
                f_geography_column as geometry_column,
                type as geometry_type,
                srid,
                true as is_geography
            FROM geography_columns
            WHERE f_table_schema = @schema
              AND f_table_name = @table
        ) candidate
        WHERE @geometryColumn::text IS NULL
           OR lower(candidate.geometry_column) = lower(@geometryColumn::text)
        ORDER BY candidate.geometry_column
        LIMIT 1
        """;

    private async Task<TableInfo?> DescribeManagedFeatureTableAsync(
        NpgsqlConnection connection,
        ManagedFeatureTableLookup lookup,
        CancellationToken cancellationToken)
    {
        var schema = lookup.Schema!;
        var spatial = await FindManagedSpatialTableAsync(connection, lookup, cancellationToken).ConfigureAwait(false);
        if (spatial is null
            && !await RelationExistsAsync(connection, new PostGisTableLookup { Schema = schema, Table = DatabaseSchema.FeaturesTable }, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new TableInfo
        {
            Schema = spatial?.Schema ?? schema,
            Table = spatial?.Table ?? DatabaseSchema.FeaturesTable,
            GeometryColumn = spatial?.GeometryColumn,
            GeometryType = spatial?.GeometryType,
            Srid = spatial?.Srid,
            IsGeography = spatial?.IsGeography ?? false,
            EstimatedRows = await GetEstimatedRowCountAsync(connection, schema, DatabaseSchema.FeaturesTable, cancellationToken).ConfigureAwait(false),
            Columns = await GetTableColumnsAsync(connection, schema, DatabaseSchema.FeaturesTable, cancellationToken).ConfigureAwait(false)
        };
    }

    private static async Task<(string Schema, string Table, string GeometryColumn, string GeometryType, int Srid, bool IsGeography)?> FindManagedSpatialTableAsync(
        NpgsqlConnection connection,
        ManagedFeatureTableLookup lookup,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ManagedFeatureTableLookupSql, connection);
        command.Parameters.AddWithValue("schema", lookup.Schema!);
        command.Parameters.AddWithValue("table", DatabaseSchema.FeaturesTable);
        command.Parameters.Add("geometryColumn", NpgsqlDbType.Text).Value =
            string.IsNullOrWhiteSpace(lookup.GeometryColumn) ? DBNull.Value : lookup.GeometryColumn.Trim();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetBoolean(5));
    }

    private const string NonSpatialTableLookupSql = """
        SELECT n.nspname, c.relname
        FROM pg_catalog.pg_class AS c
        JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
        WHERE n.nspname = @schema
          AND c.relname = @table
          AND c.relkind IN ('r', 'p', 'f', 'v', 'm')
          AND n.nspname <> ALL(@metadataSchemas)
          AND n.nspname <> 'information_schema'
          AND n.nspname !~ '^pg_'
          AND c.relname NOT LIKE '\_\_honua\_wfs\_stage\_%' ESCAPE '\'
          AND NOT EXISTS (
              SELECT 1
              FROM pg_catalog.pg_attribute AS a
              JOIN pg_catalog.pg_type AS t ON t.oid = a.atttypid
              LEFT JOIN pg_catalog.pg_type AS bt ON t.typtype = 'd' AND bt.oid = t.typbasetype
              WHERE a.attrelid = c.oid
                AND a.attnum > 0
                AND NOT a.attisdropped
                AND coalesce(bt.typname, t.typname) IN ('geometry', 'geography'));
        """;

    internal async Task<TableInfo?> DiscoverNonSpatialTableAsync(
        NpgsqlConnection postgres, string schema, string table,
        NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand(NonSpatialTableLookupSql, postgres, transaction))
        {
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("table", table);
            command.Parameters.Add("metadataSchemas", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
                _schemaConfiguration.MetadataSchemas.ToArray();
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string)
            {
                return null;
            }
        }

        return new TableInfo
        {
            Schema = schema,
            Table = table,
            EstimatedRows = await GetEstimatedRowCountAsync(postgres, schema, table, cancellationToken, transaction).ConfigureAwait(false),
            Columns = await GetTableColumnsAsync(postgres, schema, table, cancellationToken, transaction).ConfigureAwait(false)
        };
    }

    private async Task<List<TableInfo>> DiscoverPostGisTablesCoreAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await SchemaSearchPath.ApplyAsync(connection, _schemaContext?.CurrentSchema, cancellationToken: cancellationToken).ConfigureAwait(false);

        var discoverySchemas = _schemaConfiguration.ResolveDiscoverySchemas(_schemaContext?.CurrentSchema);
        const string sql = """
            SELECT DISTINCT
                f_table_schema as schema,
                f_table_name as table_name,
                f_geometry_column as geometry_column,
                type as geometry_type,
                srid,
                'geometry' as column_type
            FROM geometry_columns
            WHERE f_table_schema <> ALL(@metadataSchemas)
              AND f_table_name NOT LIKE '\_\_honua\_wfs\_stage\_%' ESCAPE '\'
              AND f_table_schema = ANY(@discoverySchemas)

            UNION ALL

            SELECT DISTINCT
                f_table_schema as schema,
                f_table_name as table_name,
                f_geography_column as geometry_column,
                type as geometry_type,
                srid,
                'geography' as column_type
            FROM geography_columns
            WHERE f_table_schema <> ALL(@metadataSchemas)
              AND f_table_name NOT LIKE '\_\_honua\_wfs\_stage\_%' ESCAPE '\'
              AND f_table_schema = ANY(@discoverySchemas)

            ORDER BY schema, table_name
            """;

        var discoveredTables = new Dictionary<string, (string Schema, string Table, string GeometryColumn, string GeometryType, int Srid, bool IsGeography)>();

        await using (var command = new NpgsqlCommand(sql, connection))
        {
            command.Parameters.Add("discoverySchemas", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = discoverySchemas.ToArray();
            command.Parameters.Add("metadataSchemas", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = _schemaConfiguration.MetadataSchemas.ToArray();

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string schema = reader.GetString(0), tableName = reader.GetString(1), qualifiedName = $"{schema}.{tableName}";
                if (discoveredTables.ContainsKey(qualifiedName))
                    continue;

                discoveredTables[qualifiedName] = (
                    schema, tableName, reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
                    string.Equals(reader.GetString(5), "geography", StringComparison.OrdinalIgnoreCase));
            }
        }

        var tables = await DescribeCustomerTablesAsync(connection, discoveredTables.Values, cancellationToken);
        TableDiscoveryLog.PostGisTablesDiscovered(_logger, tables.Count);
        return tables;
    }

    private async Task<List<TableInfo>> DescribeCustomerTablesAsync(
        NpgsqlConnection connection,
        IEnumerable<(string Schema, string Table, string GeometryColumn, string GeometryType, int Srid, bool IsGeography)> discovered,
        CancellationToken cancellationToken)
    {
        var serverOwned = await FindServerOwnedTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        var tables = new List<TableInfo>();
        foreach (var table in discovered.Where(table => !serverOwned.Contains(new DatabaseTableName(table.Schema, table.Table))))
        {
            tables.Add(new TableInfo
            {
                Schema = table.Schema,
                Table = table.Table,
                GeometryColumn = table.GeometryColumn,
                GeometryType = table.GeometryType,
                Srid = table.Srid,
                IsGeography = table.IsGeography,
                EstimatedRows = await GetEstimatedRowCountAsync(connection, table.Schema, table.Table, cancellationToken),
                Columns = await GetTableColumnsAsync(connection, table.Schema, table.Table, cancellationToken)
            });
        }

        return tables;
    }

    private async Task<IReadOnlySet<DatabaseTableName>> FindServerOwnedTablesAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
        => options.ServerFeatureTable is null
            ? new HashSet<DatabaseTableName>()
            : await options.ServerFeatureTable.FindAllOnAsync(connection, cancellationToken).ConfigureAwait(false);

    // A lookup matches the table name case-insensitively and prefers the exact name, so a
    // server-owned table stays hidden under any casing that does not name another existing table.
    private async Task<bool> IsDiscoverableAsync(
        NpgsqlConnection connection, PostGisTableLookup lookup, CancellationToken cancellationToken)
    {
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, lookup.Schema))
        {
            return false;
        }

        var serverOwned = (await FindServerOwnedTablesAsync(connection, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(owned => string.Equals(owned.Schema, lookup.Schema, StringComparison.Ordinal)
                && string.Equals(owned.Table, lookup.Table, StringComparison.OrdinalIgnoreCase));
        return serverOwned is null
            || (serverOwned.Table != lookup.Table && await RelationExistsAsync(connection, lookup, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<bool> RelationExistsAsync(
        NpgsqlConnection connection, PostGisTableLookup lookup, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(format('%I.%I', @schema::text, @table::text)) IS NOT NULL", connection);
        command.Parameters.AddWithValue("schema", lookup.Schema);
        command.Parameters.AddWithValue("table", lookup.Table);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private const string HiddenSpatialSchemasSql = """
        SELECT DISTINCT spatial.schema_name
        FROM (
            SELECT f_table_schema AS schema_name FROM geometry_columns
            UNION
            SELECT f_table_schema FROM geography_columns) AS spatial
        WHERE spatial.schema_name <> ALL(@discoverySchemas)
          AND spatial.schema_name <> ALL(@metadataSchemas)
          AND spatial.schema_name <> 'information_schema'
          AND spatial.schema_name !~ '^pg_'
        ORDER BY spatial.schema_name
        """;

    public async Task<List<string>> DiscoverHiddenSpatialSchemasAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        try
        {
            await using var connection = await CreateConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(HiddenSpatialSchemasSql, connection);
            command.Parameters.Add("discoverySchemas", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
                _schemaConfiguration.ResolveDiscoverySchemas(_schemaContext?.CurrentSchema).ToArray();
            command.Parameters.Add("metadataSchemas", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
                _schemaConfiguration.MetadataSchemas.ToArray();
            var schemas = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                schemas.Add(reader.GetString(0));
            }

            return schemas;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // A hint for the operator only; discovery itself already succeeded.
            TableDiscoveryLog.PostGisDiscoveryError(_logger, ex);
            return [];
        }
    }

    internal async Task<TableInfo?> DiscoverPostGisTableAsync(
        string connectionString,
        string schema,
        string table,
        CancellationToken cancellationToken = default)
    {
        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(connectionString);

        try
        {
            await using var connection = await CreateConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false);
            await connection.OpenAsync(cancellationToken);

            await SchemaSearchPath.ApplyAsync(connection, _schemaContext?.CurrentSchema, cancellationToken: cancellationToken).ConfigureAwait(false);

            return await DiscoverPostGisTableAsync(
                    connection, new PostGisTableLookup { Schema = schema, Table = table }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            TableDiscoveryLog.PostGisDiscoveryError(_logger, ex);
            throw;
        }
    }

    private const string PostGisTableLookupSql = """
        SELECT candidate.schema, candidate.table_name, candidate.geometry_column,
               candidate.geometry_type, candidate.srid, candidate.is_geography
        FROM (
            SELECT
                f_table_schema as schema,
                f_table_name as table_name,
                f_geometry_column as geometry_column,
                type as geometry_type,
                srid,
                false as is_geography
            FROM geometry_columns
            WHERE f_table_schema = @schema
              AND lower(f_table_name) = lower(@table)
              AND f_table_schema <> ALL(@metadataSchemas)
              AND f_table_name NOT LIKE '\_\_honua\_wfs\_stage\_%' ESCAPE '\'
              AND f_table_schema = ANY(@discoverySchemas)

            UNION ALL

            SELECT
                f_table_schema as schema,
                f_table_name as table_name,
                f_geography_column as geometry_column,
                type as geometry_type,
                srid,
                true as is_geography
            FROM geography_columns
            WHERE f_table_schema = @schema
              AND lower(f_table_name) = lower(@table)
              AND f_table_schema <> ALL(@metadataSchemas)
              AND f_table_name NOT LIKE '\_\_honua\_wfs\_stage\_%' ESCAPE '\'
              AND f_table_schema = ANY(@discoverySchemas)
        ) candidate
        LEFT JOIN pg_attribute attribute
          ON attribute.attrelid = to_regclass(format('%I.%I', candidate.schema, candidate.table_name))
         AND attribute.attname = candidate.geometry_column
        WHERE @geometryColumn::text IS NULL
           OR lower(candidate.geometry_column) = lower(@geometryColumn::text)
        ORDER BY candidate.table_name = @table DESC, attribute.attnum NULLS LAST, candidate.geometry_column
        LIMIT 1
        """;

    internal async Task<TableInfo?> DiscoverPostGisTableAsync(
        NpgsqlConnection connection, PostGisTableLookup lookup, CancellationToken cancellationToken)
    {
        var schema = lookup.Schema;
        var table = lookup.Table;
        var transaction = lookup.Transaction;
        if (!await IsDiscoverableAsync(connection, lookup, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var discoverySchemas = CommittedSinkSchemaGate.DiscoverySchemas(
            _schemaConfiguration, _schemaContext?.CurrentSchema, schema);

        (string Schema, string Table, string GeometryColumn, string GeometryType, int Srid, bool IsGeography, bool IsGeometryRequired) found;

        await using (var command = new NpgsqlCommand(PostGisTableLookupSql, connection, transaction))
        {
            _ = command.Parameters.AddWithValue("schema", schema);
            _ = command.Parameters.AddWithValue("table", table);
            command.Parameters.Add("geometryColumn", NpgsqlDbType.Text).Value =
                string.IsNullOrWhiteSpace(lookup.GeometryColumn) ? DBNull.Value : lookup.GeometryColumn.Trim();
            command.Parameters.Add("discoverySchemas", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = discoverySchemas.ToArray();
            command.Parameters.Add("metadataSchemas", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = _schemaConfiguration.MetadataSchemas.ToArray();

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            found = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetBoolean(5), reader.GetBoolean(6));
        }

        return new TableInfo
        {
            Schema = found.Schema,
            Table = found.Table,
            GeometryColumn = found.GeometryColumn,
            GeometryType = found.GeometryType,
            Srid = found.Srid,
            IsGeography = found.IsGeography,
            IsGeometryRequired = found.IsGeometryRequired,
            EstimatedRows = await GetEstimatedRowCountAsync(connection, found.Schema, found.Table, cancellationToken, transaction),
            Columns = await GetTableColumnsAsync(connection, found.Schema, found.Table, cancellationToken, transaction)
        };
    }

    private async Task<long?> GetEstimatedRowCountAsync(
        NpgsqlConnection connection,
        string schema,
        string tableName,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        try
        {
            const string sql = """
                SELECT reltuples::bigint
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema AND c.relname = @tableName
                """;

            await using var command = new NpgsqlCommand(sql, connection, transaction);
            _ = command.Parameters.AddWithValue("schema", schema);
            _ = command.Parameters.AddWithValue("tableName", tableName);

            object? result = await command.ExecuteScalarAsync(cancellationToken);
            return result != DBNull.Value ? Convert.ToInt64(result, CultureInfo.InvariantCulture) : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Row count is an approximate hint (pg_class.reltuples), not correctness-critical; log and
            // return null so callers degrade gracefully instead of failing table discovery.
            TableDiscoveryLog.RowCountEstimateFailed(_logger, schema, tableName, ex);
            return null;
        }
    }

    private async Task<List<ColumnInfo>> GetTableColumnsAsync(
        NpgsqlConnection connection,
        string schema,
        string tableName,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        try
        {
            await using var command = SourceRelationColumns.CreateCommand(
                connection, new SourceRelationName(schema, tableName), transaction);
            return await SourceRelationColumns.ReadAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort column introspection: on failure, log and return no columns rather than
            // failing the caller's table discovery entirely.
            TableDiscoveryLog.ColumnDiscoveryFailed(_logger, schema, tableName, ex);
            return [];
        }
    }
}
