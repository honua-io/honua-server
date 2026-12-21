// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerReplicaSyncTests
{
    private const long MissingObjectId = 999_999_999L;

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_RejectedRowInSecondLayer_NamesItAndCorrectionAppliesFirstLayerOnce()
    {
        var replicaId = await CreateReplicaAsync("RejectedSecondLayer", "0,1");
        var committedName = $"receipt-layer0-{Guid.NewGuid():N}";
        var correctedName = $"receipt-layer1-{Guid.NewGuid():N}";
        object Payload(object secondLayer) => new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            edits = JsonSerializer.Serialize(new object[]
            {
                new { id = 0, adds = new[] { new { attributes = new { name = committedName } } } },
                secondLayer
            }),
            f = "json"
        };
        var rejected = Payload(new
        {
            id = 1,
            updates = new[] { new { attributes = new Dictionary<string, object?> { ["objectid"] = MissingObjectId, ["name"] = "missing" } } }
        });

        var first = await PostSynchronizeReplicaAsync(rejected);
        var retry = await PostSynchronizeReplicaAsync(rejected);
        var corrected = await PostSynchronizeReplicaAsync(Payload(new
        {
            id = 1,
            adds = new[] { new { attributes = new { name = correctedName } } }
        }));

        AssertNamesRejectedSecondLayer(first);
        AssertNamesRejectedSecondLayer(retry);
        corrected.TryGetProperty("error", out _).Should().BeFalse(corrected.ToString());
        corrected.GetProperty("appliedAdds").GetInt32().Should().Be(2, "the replayed first layer and the corrected second layer");
        (await QueryObjectIdsByNameAsync(committedName)).Should().HaveCount(1, "the committed first layer is never inserted again");
        (await QueryLayerObjectIdsByNameAsync(1, correctedName)).Should().HaveCount(1);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_ManualReviewUploadWithWithheldEdits_KeepsFailingUntilTheyAreSentSeparately()
    {
        var committedId = await AddFeatureAsync("withheld-committed-before");
        var repeatedId = await AddFeatureAsync("withheld-repeated-before");
        var replicaId = await CreateReplicaAsync("WithheldEdits", "0");
        await SynchronizeDownloadAsync(replicaId);
        object Payload(object layer) => new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            conflictHandling = "manualReview",
            edits = JsonSerializer.Serialize(new[] { layer }),
            f = "json"
        };
        object NameUpdate(long objectId, string name)
            => new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = name } };
        var partlyWithheld = Payload(new
        {
            id = 0,
            updates = new[] { NameUpdate(committedId, "withheld-committed-after"), NameUpdate(repeatedId, "withheld-repeated-after") },
            deletes = new[] { repeatedId }
        });

        var first = await PostSynchronizeReplicaAsync(partlyWithheld);
        var retry = await PostSynchronizeReplicaAsync(partlyWithheld);

        AssertNamesWithheldEdits(first);
        AssertNamesWithheldEdits(retry);
        (await ReadFeatureNameAsync(committedId)).Should().Be("withheld-committed-after");
        (await ReadFeatureNameAsync(repeatedId)).Should().Be("withheld-repeated-before");

        var separate = await PostSynchronizeReplicaAsync(Payload(new { id = 0, deletes = new[] { repeatedId } }));

        separate.TryGetProperty("error", out _).Should().BeFalse(separate.ToString());
        (await QueryObjectIdsByNameAsync("withheld-repeated-before")).Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_LayerIndexNowBoundToAnotherLayer_RefusesWithConflict()
    {
        var replicaId = await CreateReplicaAsync("ReassignedLayerIndex", "0");
        await using (var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!))
        await using (var command = new NpgsqlCommand(
            "UPDATE honua.replicas SET storage_layer_ids = ARRAY[storage_layer_ids[1] + 100000] WHERE replica_id = $1 AND storage_layer_ids IS NOT NULL",
            connection))
        {
            command.Parameters.AddWithValue(replicaId);
            (await command.ExecuteNonQueryAsync()).Should().Be(1, "createReplica records the storage layer behind each index");
        }

        var root = await PostSynchronizeReplicaAsync(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            edits = AddEdits($"reassigned-{Guid.NewGuid():N}"),
            f = "json"
        });

        root.GetProperty("error").GetProperty("code").GetInt32().Should().Be(409, root.ToString());
        root.GetProperty("error").ToString().Should().Contain("Layer 0 now refers to a different layer");
    }

    private static void AssertNamesWithheldEdits(JsonElement root)
    {
        root.TryGetProperty("error", out var error).Should().BeTrue(root.ToString());
        error.GetProperty("code").GetInt32().Should().Be(400, root.ToString());
        error.GetProperty("details").EnumerateArray().Select(detail => detail.GetString())
            .Should().ContainSingle(detail => detail!.Contains("several operations for the same feature", StringComparison.Ordinal), root.ToString());
    }

    private static void AssertNamesRejectedSecondLayer(JsonElement root)
    {
        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400, root.ToString());
        error.GetProperty("details").EnumerateArray().Select(detail => detail.GetString())
            .Should().Contain(detail => detail!.StartsWith("Layer 1: ", StringComparison.Ordinal), root.ToString());
    }

    private async Task<List<long>> QueryLayerObjectIdsByNameAsync(int layerId, string name)
    {
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{layerId}/query" +
            $"?where=name%3D%27{Uri.EscapeDataString(name)}%27&outFields=objectid&returnGeometry=false&f=json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").GetProperty("objectid").GetInt64())
            .ToList();
    }
}
