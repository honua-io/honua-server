// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    [IntegrationTest]
    public async Task DeleteOrphanedFeatureRowsBatchAsync_WithForeignConnectionString_DeletesOnlyServerRows()
    {
        var foreignDbName = $"honua_b1_foreign_{Guid.NewGuid():N}";
        var layerId = Random.Shared.Next(500_000, 900_000);
        var foreignConnectionString = BuildDatabaseConnectionString(foreignDbName);
        await CreateTempDatabaseAsync(foreignDbName);
        try
        {
            await SeedForeignFeaturesTableAsync(foreignConnectionString, layerId);
            await SeedServerFeaturesAsync(layerId, rowCount: 2);
            var (publisher, _) = CreatePublisher();

            var deleted = await publisher.DeleteOrphanedFeatureRowsBatchAsync(
                foreignConnectionString,
                new FeatureCleanupBatchRequest([layerId], BatchSize: 100));

            deleted.Should().Be(2);
            (await CountFeaturesAsync(ConnectionString(), layerId)).Should().Be(0);
            (await CountFeaturesAsync(foreignConnectionString, layerId)).Should().Be(
                1, "cleanup must never delete rows from a foreign database");
        }
        finally
        {
            await CleanupServerFeaturesAsync(layerId);
            await DropTempDatabaseAsync(foreignDbName);
        }
    }

    [IntegrationTest]
    public async Task DeleteAsync_ForeignRouteAndSqlThreeValuedNull_CannotDeleteUnownedServiceOrLayer()
    {
        var foreignDbName = $"honua_b1_route_{Guid.NewGuid():N}";
        var foreignConnectionId = Guid.NewGuid();
        var otherForeignConnectionId = Guid.NewGuid();
        var foreignServiceName = $"foreign_svc_{Guid.NewGuid():N}";
        var foreignConnectionString = BuildDatabaseConnectionString(foreignDbName);
        await CreateTempDatabaseAsync(foreignDbName);
        var (publisher, _) = CreatePublisher();
        var foreignLayerId = 0;
        try
        {
            var serverLayerId = (await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest())).StorageLayerId;
            foreignLayerId = await InsertForeignCatalogServiceAndLayerAsync(foreignConnectionId, foreignServiceName);

            await AssertCrossRouteServiceAndLayerDeletesBlockedAsync(
                publisher,
                new CrossRouteDeleteContext
                {
                    ForeignConnectionString = foreignConnectionString,
                    ForeignServiceName = foreignServiceName,
                    OtherForeignConnectionId = otherForeignConnectionId,
                    ServerLayerId = serverLayerId,
                    ForeignLayerId = foreignLayerId
                });

            // Foreign route must NOT return TRUE for a server service with NULL connection_id.
            (await EvaluateServiceOwnershipPredicateAsync(null, null, otherForeignConnectionId)).Should().BeFalse();
            (await EvaluateServiceOwnershipPredicateAsync(foreignConnectionId, null, null)).Should().BeFalse();
            (await EvaluateServiceOwnershipPredicateAsync(foreignConnectionId, foreignConnectionId, foreignConnectionId)).Should().BeTrue();
            (await EvaluateServiceOwnershipPredicateAsync(null, null, null)).Should().BeTrue();
        }
        finally
        {
            await CleanupForeignCatalogRowsAsync(foreignServiceName, foreignLayerId, foreignConnectionId);
            await DropTempDatabaseAsync(foreignDbName);
        }
    }

    private sealed class CrossRouteDeleteContext
    {
        public required string ForeignConnectionString { get; init; }
        public required string ForeignServiceName { get; init; }
        public required Guid OtherForeignConnectionId { get; init; }
        public required int ServerLayerId { get; init; }
        public required int ForeignLayerId { get; init; }
    }

    private async Task AssertCrossRouteServiceAndLayerDeletesBlockedAsync(
        PostgreSqlLayerPublishingService publisher,
        CrossRouteDeleteContext ctx)
    {
        // SQL 3VL regression: server route (connectionId = NULL) must NOT treat foreign service as owned.
        var nullRouteResult = await publisher.DeleteAsync(
            ConnectionString(),
            new LayerDeletionRequest { Target = LayerDeletionTarget.Service(ctx.ForeignServiceName), ConnectionId = null });
        nullRouteResult.Should().BeNull();
        (await ServiceExistsInCatalogAsync(ctx.ForeignServiceName)).Should().BeTrue();
        (await LayerExistsInCatalogAsync(ctx.ForeignLayerId)).Should().BeTrue();

        // Foreign route must NOT delete a server service (s.connection_id IS NULL).
        var foreignDeletesServerService = await publisher.DeleteAsync(
            ctx.ForeignConnectionString,
            new LayerDeletionRequest { Target = LayerDeletionTarget.Service(_serviceName), ConnectionId = ctx.OtherForeignConnectionId });
        foreignDeletesServerService.Should().BeNull();
        (await ServiceExistsInCatalogAsync(_serviceName)).Should().BeTrue();
        (await LayerExistsInCatalogAsync(ctx.ServerLayerId)).Should().BeTrue();

        // Foreign route must NOT delete a server layer directly (source_connection_id IS NULL).
        var foreignDeletesServerLayer = () => publisher.DeleteAsync(
            ctx.ForeignConnectionString,
            new LayerDeletionRequest { Target = LayerDeletionTarget.Layer(ctx.ServerLayerId), ConnectionId = ctx.OtherForeignConnectionId });
        (await foreignDeletesServerLayer.Should().ThrowAsync<LayerPublishingException>())
            .Which.ErrorKind.Should().Be(LayerPublishingErrorKind.NotFound);
        (await LayerExistsInCatalogAsync(ctx.ServerLayerId)).Should().BeTrue();
    }

    private Task CleanupForeignCatalogRowsAsync(string foreignServiceName, int foreignLayerId, Guid foreignConnectionId)
        => fixture.ApplyGlobalSeedSqlAsync("""
            DELETE FROM honua.service_layers WHERE service_name = @foreignServiceName;
            DELETE FROM honua.layers WHERE layer_id = @foreignLayerId;
            DELETE FROM honua.services WHERE service_name = @foreignServiceName;
            DELETE FROM honua.data_connections WHERE connection_id = @foreignConnectionId;
            """, command =>
        {
            command.Parameters.AddWithValue("foreignServiceName", foreignServiceName);
            command.Parameters.AddWithValue("foreignLayerId", foreignLayerId);
            command.Parameters.AddWithValue("foreignConnectionId", foreignConnectionId);
        });

    private string BuildDatabaseConnectionString(string databaseName)
        => new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = databaseName,
            Pooling = false
        }.ConnectionString;

    private async Task CreateTempDatabaseAsync(string databaseName)
    {
        var adminConnectionString = BuildDatabaseConnectionString("postgres");
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\";", connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task DropTempDatabaseAsync(string databaseName)
    {
        var adminConnectionString = BuildDatabaseConnectionString("postgres");
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var terminate = new NpgsqlCommand("""
            SELECT pg_terminate_backend(pid)
            FROM pg_stat_activity
            WHERE datname = @databaseName AND pid <> pg_backend_pid();
            """, connection);
        terminate.Parameters.AddWithValue("databaseName", databaseName);
        await terminate.ExecuteNonQueryAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\";", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private static async Task SeedForeignFeaturesTableAsync(string foreignConnectionString, int layerId)
    {
        await using var connection = new NpgsqlConnection(foreignConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            CREATE SCHEMA IF NOT EXISTS honua;
            CREATE TABLE honua.features (
                objectid bigint PRIMARY KEY,
                layer_id integer NOT NULL
            );
            INSERT INTO honua.features (objectid, layer_id) VALUES (1, @layerId);
            """, connection);
        command.Parameters.AddWithValue("layerId", layerId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task SeedServerFeaturesAsync(int layerId, int rowCount)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO honua.features (layer_id, geometry, attributes)
            SELECT @layerId, ST_SetSRID(ST_MakePoint(-157.8 + g * 0.001, 21.3), 4326), '{}'::jsonb
            FROM generate_series(1, @rowCount) AS g;
            """, connection);
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("rowCount", rowCount);
        await command.ExecuteNonQueryAsync();
    }

    private async Task CleanupServerFeaturesAsync(int layerId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DELETE FROM honua.features WHERE layer_id = @layerId;", connection);
        command.Parameters.AddWithValue("layerId", layerId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountFeaturesAsync(string connectionString, int layerId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM honua.features WHERE layer_id = @layerId;", connection);
        command.Parameters.AddWithValue("layerId", layerId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<int> InsertForeignCatalogServiceAndLayerAsync(
        Guid foreignConnectionId,
        string serviceName)
    {
        var layerId = Random.Shared.Next(500_000, 900_000);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO honua.data_connections (
                connection_id, name, host, database_name, username, connection_string_encrypted)
            VALUES (@connectionId, @serviceName, 'foreign.internal', 'foreign_db', 'reader', '\x01'::bytea);
            INSERT INTO honua.services (service_name, srid, connection_id)
            VALUES (@serviceName, 4326, @connectionId);
            INSERT INTO honua.layers (
                layer_id, layer_name, table_schema, table_name, geometry_type, srid, enabled, source_connection_id)
            VALUES (@layerId, 'Foreign', @schema, 'parcels', 'Point', 4326, TRUE, @connectionId);
            INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
            VALUES (@serviceName, @layerId, 0);
            """, connection);
        command.Parameters.AddWithValue("serviceName", serviceName);
        command.Parameters.AddWithValue("connectionId", foreignConnectionId);
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("schema", _schema);
        await command.ExecuteNonQueryAsync();
        return layerId;
    }

    private async Task<bool> ServiceExistsInCatalogAsync(string serviceName)
        => await ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.services WHERE service_name = @serviceName",
            command => command.Parameters.AddWithValue("serviceName", serviceName)) > 0;

    private async Task<bool> LayerExistsInCatalogAsync(int layerId)
        => await ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.layers WHERE layer_id = @layerId",
            command => command.Parameters.AddWithValue("layerId", layerId)) > 0;

    private async Task<bool> EvaluateServiceOwnershipPredicateAsync(
        Guid? serviceConnectionId,
        Guid? routeConnectionId,
        Guid? foreignConnectionId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        var sql = $"""
            SELECT {PostgreSqlLayerPublishingService.ServiceOwnershipPredicate}
            FROM (SELECT @serviceConnectionId::uuid AS connection_id) AS s;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("@serviceConnectionId", NpgsqlDbType.Uuid)
        {
            Value = serviceConnectionId is { } s ? s : DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("@connectionId", NpgsqlDbType.Uuid)
        {
            Value = routeConnectionId is { } c ? c : DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("@foreignConnectionId", NpgsqlDbType.Uuid)
        {
            Value = foreignConnectionId is { } f ? f : DBNull.Value
        });
        return (bool)(await command.ExecuteScalarAsync())!;
    }
}
