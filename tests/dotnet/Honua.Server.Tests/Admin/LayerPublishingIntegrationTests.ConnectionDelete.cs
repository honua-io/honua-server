// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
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
        var layer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = "Delete guard",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            StorageMode = "source",
            Enabled = true
        });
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
        using var scope = _fixture.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        (await registry.GetConnectionAsync(_connectionId)).Should().NotBeNull("the connection backs a published layer");
    }

    private static readonly TimeSpan LockWaitProbe = TimeSpan.FromSeconds(1);

    // A raw FOR KEY SHARE stands in for a publish lease taken but not yet released. The delete must wait
    // for it, then see the binding the publish committed meanwhile. The service exists without a
    // connection link, so the services foreign key cannot refuse the delete on its own.
    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task DeleteConnection_WaitingOnInFlightPublish_RefusesOnceTheBindingCommits()
    {
        await using var holder = await _fixture.Postgres.GetConnectionAsync();
        await ExecuteAsync(holder, "INSERT INTO honua.services (service_name) VALUES (@value)", _serviceName);
        await using var hold = await holder.BeginTransactionAsync();
        await LockConnectionRowAsync(hold, "FOR KEY SHARE");

        // The delete gives up on the lock after 5 s; the publish must commit and release well inside that.
        var deleteTask = _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}");
        (await Task.WhenAny(deleteTask, Task.Delay(TimeSpan.FromMilliseconds(250)))).Should()
            .NotBeSameAs(deleteTask, "the delete waits on the publish lease");
        _layerId = (await PublishLayerAsync(RacePublishRequest(_tableName))).StorageLayerId;
        await hold.RollbackAsync();

        using var response = await deleteTask;
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("in use by 1 published layer(s)", "the count under the lock sees the committed binding");
        using var scope = _fixture.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        (await registry.GetConnectionAsync(_connectionId)).Should().NotBeNull("the connection backs a published layer");
    }

    // A lease held past the delete's lock wait refuses the delete with a retryable conflict, not a timeout.
    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task DeleteConnection_WhileAPublishLeaseOutlastsTheLockWait_IsRefusedForRetry()
    {
        await using var holder = await _fixture.Postgres.GetConnectionAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await LockConnectionRowAsync(hold, "FOR KEY SHARE");

        using var response = await _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}");
        await hold.RollbackAsync();

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("being published through this connection");
        using var scope = _fixture.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        (await registry.GetConnectionAsync(_connectionId)).Should().NotBeNull("a refused delete keeps the connection");
    }

    // A raw FOR UPDATE then DELETE stands in for a connection delete that passed its guard first. A publish
    // into an existing service (no services foreign-key insert) must wait, then be refused, not bound to the gone row.
    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishLayer_IntoExistingServiceWhileDeleteWins_IsRefusedAndPublishesNothing()
    {
        await CreatePostGisTableAsync(_fixture.Postgres.ConnectionString, _nonCanonicalIdTableName);
        _layerId = (await PublishLayerAsync(RacePublishRequest(_nonCanonicalIdTableName))).StorageLayerId;
        await using var holder = await _fixture.Postgres.GetConnectionAsync();
        await ExecuteAsync(holder, "UPDATE honua.services SET connection_id = NULL WHERE service_name = @value", _serviceName);
        await using var hold = await holder.BeginTransactionAsync();
        await LockConnectionRowAsync(hold, "FOR UPDATE");

        var publishTask = PostPublishLayerAsync(RacePublishRequest(_tableName));
        (await Task.WhenAny(publishTask, Task.Delay(LockWaitProbe))).Should()
            .NotBeSameAs(publishTask, "the publish lease waits on the delete's row lock");
        await ExecuteAsync(holder, "DELETE FROM honua.data_connections WHERE connection_id = @value", _connectionId);
        await hold.CommitAsync();

        var (status, payload) = await publishTask;
        status.Should().Be(HttpStatusCode.Conflict, payload);
        (await GetPublishedLayerRowCountAsync()).Should().Be(0, "a refused publish leaves no layer behind");
    }

    // A publish lease keeps FOR KEY SHARE on the connection row for the whole publish; an edit that leaves
    // the key columns alone takes FOR NO KEY UPDATE and must not queue behind it.
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    public async Task UpdateConnection_WhileAPublishHoldsTheConnectionRow_IsNotBlocked()
    {
        await using var holder = await _fixture.Postgres.GetConnectionAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await LockConnectionRowAsync(hold, "FOR KEY SHARE");

        var updateTask = _client.PutAsync(
            $"/api/v1/admin/connections/{_connectionId}",
            JsonContent.Create(new UpdateSecureConnectionRequest { Description = "Edited during publish" }, options: _jsonOptions));
        (await Task.WhenAny(updateTask, Task.Delay(TimeSpan.FromSeconds(30)))).Should()
            .BeSameAs(updateTask, "a description edit does not conflict with the publish's key-share lock");

        using var response = await updateTask;
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await hold.RollbackAsync();
    }

    private PublishLayerRequest RacePublishRequest(string table) => new()
    {
        Schema = _schema,
        Table = table,
        LayerName = $"Layer {table}",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        PrimaryKey = "id",
        Fields = _idNamePopulationFields,
        StorageMode = "source",
        Enabled = true
    };

    // Npgsql runs a command inside its connection's open transaction, so the hold needs no explicit binding.
    private Task LockConnectionRowAsync(NpgsqlTransaction hold, string lockClause) => ExecuteAsync(
        hold.Connection!, $"SELECT 1 FROM honua.data_connections WHERE connection_id = @value {lockClause}", _connectionId);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, object value)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("value", value);
        await command.ExecuteNonQueryAsync();
    }
}
