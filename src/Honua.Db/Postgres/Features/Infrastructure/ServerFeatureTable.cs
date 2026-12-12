// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure;

// Value names the relation by database, server instance (postmaster start time) and relation
// oid; Schema is where that relation lives.
internal sealed record ServerFeatureTableIdentity(string? Value, string? Schema = null, string? Database = null);

// The shared features table is identified by where the server's own connection resolves it, not
// by name: a customer table that is merely called `features`, in another schema or database,
// stays an ordinary table. Reaching it also marks the server's own database, where the routing
// topology tables are the server's too.
internal sealed class ServerFeatureTable(IAdoNetDatabaseConnectionProvider serverConnections, string? metadataSchema)
    : IServerOwnedTableCheck
{
    internal const string IdentitySql = """
        SELECT
            database.oid::bigint,
            pg_postmaster_start_time(),
            to_regclass(@table)::oid::bigint,
            (SELECT namespace.nspname
             FROM pg_catalog.pg_class AS relation
             JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = relation.relnamespace
             WHERE relation.oid = to_regclass(@table))
        FROM pg_database AS database
        WHERE database.datname = current_database();
        """;

    private const string DatabaseIdentitySql = """
        SELECT database.oid::bigint, pg_postmaster_start_time()
        FROM pg_database AS database
        WHERE database.datname = current_database();
        """;

    private readonly string _configuredSchema = PostgresSchemaConfiguration.ResolveFeatureStoreSchema(metadataSchema);
    private ServerFeatureTableIdentity? _captured;

    internal string QualifiedName() => Qualify(_configuredSchema);

    // One capture serves the whole scope, so a caller that captures before leasing from a shared
    // pool never needs a second lease.
    internal async Task<ServerFeatureTableIdentity> CaptureAsync(CancellationToken cancellationToken)
        => _captured ??= await ReadServerIdentityAsync(cancellationToken).ConfigureAwait(false);

    private async Task<ServerFeatureTableIdentity> ReadServerIdentityAsync(CancellationToken cancellationToken)
    {
        var serverConnection = await serverConnections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (serverConnection.ConfigureAwait(false))
        {
            await using var command = serverConnection.CreateCommand();
            command.CommandText = IdentitySql;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "table";
            parameter.Value = QualifiedName();
            command.Parameters.Add(parameter);
            return await ReadIdentityAsync(command, cancellationToken).ConfigureAwait(false);
        }
    }

    // Identifies the server's own PostgreSQL database by (database oid, postmaster start time),
    // even when the configured metadata schema does not hold a features table.
    internal async Task<bool> IsServerDatabaseAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var server = await CaptureAsync(cancellationToken).ConfigureAwait(false);
        if (server.Database is null)
        {
            return false;
        }

        await using var command = new NpgsqlCommand(DatabaseIdentitySql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var reached = string.Create(
            CultureInfo.InvariantCulture,
            $"{reader.GetInt64(0)}:{reader.GetFieldValue<DateTime>(1):O}");
        return string.Equals(reached, server.Database, StringComparison.Ordinal);
    }

    // The server's table under the name this connection reaches it by, or null when the
    // connection reaches another database or server. A database without any relation of that
    // name is answered without borrowing a server connection.
    internal async Task<DatabaseTableName?> FindOnAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (!await HasFeaturesRelationAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var server = await CaptureAsync(cancellationToken).ConfigureAwait(false);
        if (server.Value is null || server.Schema is null)
        {
            return null;
        }

        var serverTable = new DatabaseTableName(server.Schema, DatabaseSchema.FeaturesTable);
        await using var command = new NpgsqlCommand(IdentitySql, connection);
        command.Parameters.AddWithValue("table", Qualify(serverTable.Schema, serverTable.Table));
        var reached = await ReadIdentityAsync(command, cancellationToken).ConfigureAwait(false);
        return string.Equals(reached.Value, server.Value, StringComparison.Ordinal) ? serverTable : null;
    }

    private static async Task<bool> HasFeaturesRelationAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class WHERE relname = @table)", connection);
        command.Parameters.AddWithValue("table", DatabaseSchema.FeaturesTable);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    // Every relation on this connection that is not customer data: the server's feature table and, in the server's
    // own database, the routing topology it builds; in any database, relations an installed extension owns
    // (topology, tiger geocoder and the like).
    internal async Task<IReadOnlySet<DatabaseTableName>> FindAllOnAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var owned = await ExtensionOwnedTables.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        if (await FindOnAsync(connection, cancellationToken).ConfigureAwait(false) is { } featureTable)
        {
            owned.Add(featureTable);
            owned.Add(new DatabaseTableName(RoutingTopologyTables.Schema, RoutingTopologyTables.Edges));
            owned.Add(new DatabaseTableName(RoutingTopologyTables.Schema, RoutingTopologyTables.Vertices));
        }

        return owned;
    }

    internal async Task<bool> IsServerTableAsync(
        NpgsqlConnection connection, DatabaseTableName table, CancellationToken cancellationToken)
        => (await FindAllOnAsync(connection, cancellationToken).ConfigureAwait(false)).Contains(table);

    public Task<bool> IsServerOwnedAsync(
        DbConnection connection, DatabaseTableName table, CancellationToken cancellationToken)
        => IsServerTableAsync(connection.RequireNpgsqlConnection(), table, cancellationToken);

    internal static async Task<ServerFeatureTableIdentity> ReadIdentityAsync(
        DbCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new ServerFeatureTableIdentity(null);
        }

        var database = string.Create(
            CultureInfo.InvariantCulture,
            $"{reader.GetInt64(0)}:{reader.GetFieldValue<DateTime>(1):O}");
        if (reader.IsDBNull(2))
        {
            return new ServerFeatureTableIdentity(null, Database: database);
        }

        return new ServerFeatureTableIdentity(
            string.Create(CultureInfo.InvariantCulture, $"{database}:{reader.GetInt64(2)}"),
            reader.GetString(3),
            database);
    }

    internal static string Qualify(string? schema, string table = DatabaseSchema.FeaturesTable)
        => schema is null
            ? table
            : $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}";
}
