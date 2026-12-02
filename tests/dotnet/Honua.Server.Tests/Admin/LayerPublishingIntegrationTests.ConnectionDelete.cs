// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    // services.connection_id stays empty when a layer joins an existing service, so the delete
    // guard must read the layer's storage binding, not only the services foreign key.
    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task DeleteConnection_WithPublishedLayerAndNoServiceLink_IsRefusedAndKept()
    {
        var layer = await PublishLayerAsync(BuildDeleteGuardPublishRequest("Delete guard"));
        _layerId = layer.StorageLayerId;
        await using (var connection = await _fixture.Postgres.GetConnectionAsync())
        {
            await using var unlink = connection.CreateCommand();
            unlink.CommandText = "UPDATE honua.services SET connection_id = NULL WHERE service_name = @service";
            unlink.Parameters.AddWithValue("service", _serviceName);
            await unlink.ExecuteNonQueryAsync();
        }

        using var response = await _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        await AssertConnectionExistsAsync("the connection backs a published layer");
    }

    // Publish holds FOR KEY SHARE on honua.data_connections until its transaction commits, so a
    // concurrent DELETE (FOR UPDATE) waits and sees the new Metadata v2 storage binding even when
    // the layer joins an existing service with connection_id = NULL.
    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task DeleteConnection_WhilePublishHoldsConnectionLock_WaitsAndRefusesOnceBound()
    {
        await SeedUnlinkedServiceAsync(_serviceName);

        await using var blockerConnection = await _fixture.Postgres.GetConnectionAsync();
        await using var blockerTx = await blockerConnection.BeginTransactionAsync();
        var blockerPid = await AcquireLayerPublishAdvisoryLockAsync(blockerTx, _schema, _tableName);

        var publishTask = PostPublishLayerAsync(BuildDeleteGuardPublishRequest("Concurrent publish"));
        // Waiting on blockerPid proves publish already acquired FOR KEY SHARE on data_connections.
        _ = await WaitForBlockedBackendAsync(blockerPid);

        var deleteTask = _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}");
        await WaitForDeleteBlockedOnDataConnectionsAsync();
        deleteTask.IsCompleted.Should().BeFalse("delete must wait behind publish's FOR KEY SHARE lock");

        await blockerTx.RollbackAsync();

        var publishResult = await publishTask;
        publishResult.StatusCode.Should().Be(HttpStatusCode.Created, publishResult.Payload);
        _layerId = (await GetPublishedLayerIdByTableAsync(_schema, _tableName))!.Value;

        using var deleteResponse = await deleteTask;
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Conflict, await deleteResponse.Content.ReadAsStringAsync());
        await AssertConnectionExistsAsync("the connection backs the newly published layer");
    }

    // When DELETE acquires FOR UPDATE first and commits, a concurrent publish waiting for
    // FOR KEY SHARE must abort without binding a layer to the deleted connection.
    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task PublishLayer_WhenConnectionDeletedConcurrently_FailsAndLeavesNoBinding()
    {
        await SeedUnlinkedServiceAsync(_serviceName);

        await using var deleterConnection = await _fixture.Postgres.GetConnectionAsync();
        await using var deleterTx = await deleterConnection.BeginTransactionAsync();
        var deleterPid = await LockConnectionForUpdateAsync(deleterTx, _connectionId);

        var publishTask = PostPublishLayerAsync(BuildDeleteGuardPublishRequest("Publish after delete"));
        _ = await WaitForBlockedBackendAsync(deleterPid);

        await DeleteConnectionRowAsync(deleterTx, _connectionId);
        await deleterTx.CommitAsync();
        _connectionCreated = false;

        var publishResult = await publishTask;
        publishResult.StatusCode.Should().Be(HttpStatusCode.NotFound, publishResult.Payload);
        await AssertNoStorageBindingsForConnectionAsync(_connectionId);
    }

    private PublishLayerRequest BuildDeleteGuardPublishRequest(string layerName) => new()
    {
        Schema = _schema,
        Table = _tableName,
        LayerName = layerName,
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        PrimaryKey = "id",
        Fields = _idNamePopulationFields,
        StorageMode = "source",
        Enabled = true
    };

    private async Task AssertConnectionExistsAsync(string because)
    {
        using var scope = _fixture.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        (await registry.GetConnectionAsync(_connectionId)).Should().NotBeNull(because);
    }

    private async Task AssertNoStorageBindingsForConnectionAsync(Guid connectionId)
    {
        using var scope = _fixture.Services.CreateScope();
        var graphProvider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync();
        var connectionKey = connectionId.ToString("D");
        snapshot.Graph.StorageBindings.Should().NotContain(binding =>
            string.Equals(binding.ConnectionId, connectionKey, StringComparison.OrdinalIgnoreCase));
    }

    private async Task SeedUnlinkedServiceAsync(string serviceName)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO honua.services (service_name, description, srid, supported_formats, capabilities, connection_id)
            VALUES (@service, 'Unlinked test service', 4326, ARRAY['JSON'], ARRAY['Query'], NULL)
            ON CONFLICT (service_name) DO UPDATE SET connection_id = NULL;
            """;
        command.Parameters.AddWithValue("service", serviceName);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> AcquireLayerPublishAdvisoryLockAsync(
        NpgsqlTransaction transaction,
        string schema,
        string table)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT pg_backend_pid(),
                   pg_advisory_xact_lock(hashtextextended('"honua".layers:' || lower(@schema) || '.' || lower(@table), 0));
            """;
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return reader.GetInt32(0);
    }

    private static async Task<int> LockConnectionForUpdateAsync(NpgsqlTransaction transaction, Guid connectionId)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT pg_backend_pid()
            FROM honua.data_connections
            WHERE connection_id = @id
            FOR UPDATE;
            """;
        command.Parameters.AddWithValue("id", connectionId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task DeleteConnectionRowAsync(NpgsqlTransaction transaction, Guid connectionId)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM honua.data_connections WHERE connection_id = @id";
        command.Parameters.AddWithValue("id", connectionId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> WaitForBlockedBackendAsync(int blockingPid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await using var probe = await _fixture.Postgres.GetConnectionAsync();
            await using var cmd = probe.CreateCommand();
            cmd.CommandText = """
                SELECT pid
                FROM pg_stat_activity
                WHERE @blocking_pid = ANY(pg_blocking_pids(pid))
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("blocking_pid", blockingPid);
            if (await cmd.ExecuteScalarAsync() is int blockedPid)
            {
                return blockedPid;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Timed out waiting for a backend blocked by PID {blockingPid}.");
    }

    private async Task WaitForDeleteBlockedOnDataConnectionsAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await using var probe = await _fixture.Postgres.GetConnectionAsync();
            await using var cmd = probe.CreateCommand();
            cmd.CommandText = """
                SELECT 1
                FROM pg_stat_activity
                WHERE query LIKE '%FROM honua.data_connections%FOR UPDATE%'
                  AND cardinality(pg_blocking_pids(pid)) > 0
                LIMIT 1;
                """;
            if (await cmd.ExecuteScalarAsync() is not null)
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("Timed out waiting for DELETE FOR UPDATE to block behind publish's FOR KEY SHARE.");
    }

    private async Task<int?> GetPublishedLayerIdByTableAsync(string schema, string table)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT layer_id
            FROM honua.layers
            WHERE lower(table_schema) = lower(@schema)
              AND lower(table_name) = lower(@table)
            ORDER BY layer_id DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        return await command.ExecuteScalarAsync() as int?;
    }
}
