// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class ReplicaConflictReviewEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.ResolveReplicaConflict)]
    [Endpoint("POST /api/v1/admin/services/{serviceId}/replicas/{replicaId}/conflicts/{conflictId}/resolve")]
    public async Task ResolveConflict_WhenRowLeftPublishedLayerFilter_AllowsKeepServerAndRefusesAcceptClientWithoutLeakingValues()
    {
        const string hiddenValue = "moved-outside-secret";
        var (replicaId, objectId, conflictId) = await SeedFilteredLayerConflictAsync(hiddenValue);

        var acceptResponse = await _fixture.Client.PostAsync(
            ResolvePath(WebAppFixture.TestServiceId, replicaId, conflictId),
            JsonContent.Create(new ReplicaConflictResolutionRequest { Action = "acceptClient" }));
        var acceptBody = await acceptResponse.Content.ReadAsStringAsync();
        acceptResponse.StatusCode.Should().Be(HttpStatusCode.Conflict, acceptBody);
        acceptBody.Should().Contain("filter").And.NotContain(hiddenValue);

        var keepResponse = await _fixture.Client.PostAsync(
            ResolvePath(WebAppFixture.TestServiceId, replicaId, conflictId),
            JsonContent.Create(new ReplicaConflictResolutionRequest { Action = "keepServer" }));
        var keepBody = await keepResponse.Content.ReadAsStringAsync();
        keepResponse.StatusCode.Should().Be(HttpStatusCode.OK, keepBody);
        keepBody.Should().NotContain(hiddenValue);
        var keepData = ReadResolutionFromBody(keepBody);
        keepData.CommittedNewServerState.Should().BeFalse();
        keepData.Effect.Should().Be("none");
        keepData.Conflict.Status.Should().Be("resolved");
        (await ReadStoredFeatureNameAsync(objectId)).Should().Be(hiddenValue);
    }

    private async Task<(string ReplicaId, long ObjectId, string ConflictId)> SeedFilteredLayerConflictAsync(string hiddenValue)
    {
        var replicaId = await CreateReplicaAsync("FilteredLayerConflictReplica");
        var objectId = await AddFeatureAsync("server-visible");
        var baseGeneration = await _fixture.GetService<IChangeTracker>().GetCurrentGenerationAsync();
        var conflictId = Guid.NewGuid().ToString("N");
        await _fixture.GetService<IReplicaConflictRepository>().UpsertAsync(new ReplicaConflictRecord
        {
            ConflictId = conflictId,
            ReplicaId = replicaId,
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = 0,
            StorageLayerId = 0,
            ObjectId = objectId,
            ConflictType = ReplicaConflictType.Attribute,
            Status = ReplicaConflictStatus.Pending,
            SyncOperationId = "sync-op-filter",
            DeviceId = "device-42",
            UserId = "field-user",
            ServerGeneration = baseGeneration,
            ResolutionBaseGeneration = baseGeneration,
            ClientEditApplied = false,
            BaseStateJson = StateEnvelope(objectId, "base"),
            ClientStateJson = StateEnvelope(objectId, "client"),
            ServerStateJson = StateEnvelope(objectId, "server-visible"),
            DetectedAt = DateTimeOffset.UtcNow,
        });

        _fixture.MutateV2Graph(static graph => graph with
        {
            Publications = [.. graph.Publications.Select(static layer => layer.LayerIndex == 0
                ? layer with { PermanentFilter = new MetadataV2PermanentFilter { Expression = "name LIKE 'server%'" } }
                : layer)],
        });
        await MoveFeatureOutsideFilterAsync(objectId, hiddenValue);
        (await ReadFeatureNameAsync(objectId)).Should().BeNull("the row no longer matches the layer filter");
        return (replicaId, objectId, conflictId);
    }

    private async Task MoveFeatureOutsideFilterAsync(long objectId, string newName)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE features SET attributes = jsonb_set(attributes, '{name}', to_jsonb($2::text)) WHERE layer_id = 0 AND objectid = $1";
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(newName);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string?> ReadStoredFeatureNameAsync(long objectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT attributes->>'name' FROM features WHERE layer_id = 0 AND objectid = $1";
        command.Parameters.AddWithValue(objectId);
        return await command.ExecuteScalarAsync() as string;
    }

    private static ReplicaConflictResolutionResponse ReadResolutionFromBody(string json)
        => JsonSerializer.Deserialize(
            json,
            ReplicaManagementJsonContext.Default.ApiResponseReplicaConflictResolutionResponse)!.Data!;
}
