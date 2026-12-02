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
    // Layer publish holds FOR KEY SHARE on honua.data_connections for the duration of the publish
    // transaction (#9541). Editing non-key fields (such as description) takes FOR NO KEY UPDATE and
    // must complete promptly without waiting behind an in-flight publish (#9576).
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/connections/{id}")]
    public async Task UpdateConnection_DescriptionChange_CompletesPromptlyWhilePublishKeyShareLockIsHeld()
    {
        const string updatedDescription = "Updated while publish holds FOR KEY SHARE";

        await using var lockHolder = await _fixture.Postgres.GetConnectionAsync();
        await using var transaction = await lockHolder.BeginTransactionAsync();
        await AcquirePublishKeyShareLockAsync(lockHolder, transaction, _connectionId);
        await AssertKeyShareLockBlocksExclusiveUpdateAsync(_connectionId);

        using var promptTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await _client.PutAsJsonAsync(
            $"/api/v1/admin/connections/{_connectionId}",
            new UpdateSecureConnectionRequest { Description = updatedDescription },
            _jsonOptions,
            promptTimeout.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        using var scope = _fixture.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        var updated = await registry.GetConnectionAsync(_connectionId, promptTimeout.Token);
        updated.Should().NotBeNull();
        updated!.Description.Should().Be(updatedDescription);

        await transaction.RollbackAsync();
    }

    private static async Task AcquirePublishKeyShareLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid connectionId)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM honua.data_connections WHERE connection_id = @id FOR KEY SHARE";
        command.Parameters.AddWithValue("id", connectionId);
        (await command.ExecuteScalarAsync()).Should().Be(1);
    }

    private async Task AssertKeyShareLockBlocksExclusiveUpdateAsync(Guid connectionId)
    {
        await using var probe = await _fixture.Postgres.GetConnectionAsync();
        await using var probeTx = await probe.BeginTransactionAsync();
        await using var command = probe.CreateCommand();
        command.Transaction = probeTx;
        command.CommandText = "SELECT 1 FROM honua.data_connections WHERE connection_id = @id FOR UPDATE NOWAIT";
        command.Parameters.AddWithValue("id", connectionId);

        Func<Task> act = async () => await command.ExecuteScalarAsync();
        var ex = await act.Should().ThrowAsync<PostgresException>();
        ex.Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
        await probeTx.RollbackAsync();
    }
}
