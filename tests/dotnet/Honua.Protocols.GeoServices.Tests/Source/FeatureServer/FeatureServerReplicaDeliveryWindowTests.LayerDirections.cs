// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerReplicaDeliveryWindowTests
{
    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_LayerDirectionUpload_AppliesTheEditsOfThatLayer()
    {
        AllowUploads();
        var (replicaId, layerGen) = await CreateDrainedPerLayerReplicaAsync();

        var synced = await PostJsonAsync("synchronizeReplica", new
        {
            replicaID = replicaId,
            syncLayers = FormatLayers((0, layerGen, "upload")),
            edits = "[{\"id\":0,\"adds\":[{\"attributes\":{\"name\":\"layer-upload\"},\"geometry\":{\"x\":-79.5,\"y\":-59.5}}]}]",
            f = "json"
        });

        synced.GetProperty("appliedAdds").GetInt32().Should().Be(1, synced.GetRawText());
        synced.GetProperty("syncDirection").GetString().Should().Be("upload");
        synced.TryGetProperty("edits", out _).Should().BeFalse("the layer asked for an upload only");
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_OneLayerDownloads_LeavesTheOtherLayerWhereTheClientHoldsIt()
    {
        var (replicaId, held) = await CreateTwoLayerReplicaAsync("one-of-two");
        await InsertFeaturesAsync(7_540_000_000, count: 2, longitude: -80.0, latitude: -60.0);

        var synced = await SyncLayersAsync(replicaId, (0, held, "download"), (1, held, "none"));

        synced.GetProperty("edits").EnumerateArray().Select(static layer => layer.GetProperty("id").GetInt32()).Should().Equal(0);
        LayerGeneration(synced, 0).Should().BeGreaterThan(held);
        LayerGeneration(synced, 1).Should().Be(held);
    }

    [IntegrationTheory]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [InlineData("download", null)]
    [InlineData("bidirectional", "[{\"id\":0,\"syncDirection\":\"download\"}]")]
    public async Task SynchronizeReplica_EditsForALayerThatDoesNotUpload_IsRefused(string syncDirection, string? syncLayers)
    {
        AllowUploads();
        var (replicaId, _) = await CreateDrainedPerLayerReplicaAsync();

        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            new FormUrlEncodedContent(new Dictionary<string, string?>
            {
                ["replicaID"] = replicaId,
                ["syncDirection"] = syncDirection,
                ["syncLayers"] = syncLayers,
                ["edits"] = "[{\"id\":0,\"deletes\":[1]}]",
                ["f"] = "json"
            }));

        (await response.Content.ReadAsStringAsync()).Should().Contain("syncDirection does not upload");
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_FullResyncOneLayerAtATime_RestartsBothLayersAndKeepsOwnUploads()
    {
        const long firstObjectId = 7_560_000_000;
        AllowUploads();
        var (replicaId, held) = await CreateTwoLayerReplicaAsync("layered-resync");
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -90.0, latitude: -60.0);
        await UploadOwnFeatureAsync(replicaId, held);
        await SetCompactedThroughAsync(await ReadObjectGenerationAsync(firstObjectId));
        try
        {
            var started = await SyncLayersAsync(replicaId, (0, held, "download"), (1, held, "none"));
            IsFlagged(started, "fullResyncRequired").Should().BeTrue();
            LayerGeneration(started, 1).Should().Be(0, "the client discards every layer when a full resync starts");
            var firstLayerGen = LayerGeneration(started, 0);

            var other = await SyncLayersAsync(replicaId, (0, firstLayerGen, "none"), (1, 0, "download"));
            var names = AddedNames(started).ToList();
            JsonElement window;
            do
            {
                window = await SyncLayersAsync(replicaId, (0, firstLayerGen, "download"), (1, LayerGeneration(other, 1), "none"));
                IsFlagged(window, "fullResyncRequired").Should().BeFalse();
                names.AddRange(AddedNames(window));
                firstLayerGen = LayerGeneration(window, 0);
            }
            while (IsFlagged(window, "exceededTransferLimit"));

            names.Should().Contain("own-upload", "the other layer reaching the target does not end this layer's resync");
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_UploadAfterLayerDownloadedThePeerEdit_IsNotAConflict()
    {
        const long objectId = 7_570_000_000;
        AllowUpdates();
        var (replicaId, held) = await CreateTwoLayerReplicaAsync("layered-upload-base");
        await InsertFeaturesAsync(objectId, count: 1, longitude: -80.0, latitude: -60.0);
        var downloaded = await SyncLayersAsync(replicaId, (0, held, "download"), (1, held, "none"));

        var uploaded = await UploadNameAsync(replicaId, (objectId, "after-peer"), (0, LayerGeneration(downloaded, 0), "upload"), (1, held, "none"));
        var again = await UploadNameAsync(replicaId, (objectId, "after-peer-again"), (0, LayerGeneration(uploaded, 0), "upload"), (1, held, "none"));

        uploaded.GetProperty("appliedUpdates").GetInt32().Should().Be(1, uploaded.GetRawText());
        LayerGeneration(uploaded, 0).Should().Be(LayerGeneration(downloaded, 0));
        again.GetProperty("appliedUpdates").GetInt32().Should().Be(1, again.GetRawText());
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_UploadAfterLostDownload_ConflictsWithThePeerEdit()
    {
        const long objectId = 7_580_000_000;
        AllowUpdates();
        var (replicaId, held) = await CreateTwoLayerReplicaAsync("lost-download");
        await InsertFeaturesAsync(objectId, count: 1, longitude: -80.0, latitude: -60.0);
        await SyncLayersAsync(replicaId, (0, held, "download"), (1, held, "download"));

        var uploaded = await UploadNameAsync(replicaId, (objectId, "without-the-peer-edit"), (0, held, "upload"), (1, held, "none"));

        uploaded.GetProperty("appliedUpdates").GetInt32().Should().Be(0, uploaded.GetRawText());
        uploaded.GetProperty("conflicts").GetArrayLength().Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_UploadStatingGenerationZero_ComparesWithTheReplicaCursor()
    {
        const long objectId = 7_600_000_000;
        AllowUpdates();
        await InsertFeaturesAsync(objectId, count: 1, longitude: -80.0, latitude: -60.0);
        var (replicaId, held) = await CreateTwoLayerReplicaAsync("zero-generation");

        var uploaded = await UploadNameAsync(replicaId, (objectId, "stated-zero"), (0, 0, "upload"), (1, held, "none"));

        uploaded.GetProperty("appliedUpdates").GetInt32().Should().Be(1, uploaded.GetRawText());
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_LostResyncStartFollowedByAnotherLayer_StartsAgain()
    {
        const long firstObjectId = 7_610_000_000;
        var (replicaId, held) = await CreateTwoLayerReplicaAsync("lost-layer-start");
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -80.0, latitude: -60.0);
        var otherHeld = await ReadObjectGenerationAsync(firstObjectId + 100);
        await SetCompactedThroughAsync(otherHeld);
        try
        {
            var lost = await SyncLayersAsync(replicaId, (0, held, "download"), (1, otherHeld, "none"));
            var otherLayer = await SyncLayersAsync(replicaId, (0, held, "none"), (1, otherHeld, "download"));
            var retried = await SyncLayersAsync(replicaId, (0, held, "download"), (1, otherHeld, "none"));

            IsFlagged(lost, "fullResyncRequired").Should().BeTrue();
            IsFlagged(otherLayer, "fullResyncRequired").Should().BeTrue("the client still states the generation from before the resync");
            IsFlagged(retried, "fullResyncRequired").Should().BeTrue();
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_LostResyncStartRepeatedWithoutTheOtherLayer_StartsAgain()
    {
        const long firstObjectId = 7_620_000_000;
        var (replicaId, created) = await CreateTwoLayerReplicaAsync("lost-start-one-layer");
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -70.0, latitude: -60.0);
        await DownloadBothLayersToTheEndAsync(replicaId, created);
        var held = await ReadObjectGenerationAsync(firstObjectId + 400);
        await SetCompactedThroughAsync(await ReadObjectGenerationAsync(firstObjectId + 500));
        try
        {
            var request = new { replicaID = replicaId, syncDirection = "download", syncLayers = $"[{{\"id\":0,\"serverGen\":{held}}}]", f = "json" };
            var lost = await PostJsonAsync("synchronizeReplica", request);
            var repeated = await PostJsonAsync("synchronizeReplica", request);
            var repeatedAgain = await PostJsonAsync("synchronizeReplica", request);

            IsFlagged(lost, "fullResyncRequired").Should().BeTrue();
            LayerGeneration(lost, 0).Should().BeLessThan(held);
            IsFlagged(repeatedAgain, "fullResyncRequired").Should().BeTrue("a start can be lost more than once");
            IsFlagged(repeated, "fullResyncRequired").Should().BeTrue("the client never saw the first response");
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    private async Task DownloadBothLayersToTheEndAsync(string replicaId, long held)
    {
        var (first, second) = (held, held);
        JsonElement window;
        do
        {
            window = await SyncLayersAsync(replicaId, (0, first, "download"), (1, second, "download"));
            (first, second) = (LayerGeneration(window, 0), LayerGeneration(window, 1));
        }
        while (IsFlagged(window, "exceededTransferLimit"));
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_PerReplicaDownloadsSomeLayers_IsRefused()
    {
        var created = await PostJsonAsync("createReplica", new { replicaName = "partial-per-replica", layers = "0,1", syncModel = "perReplica", f = "json" });

        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            new FormUrlEncodedContent(new Dictionary<string, string?>
            {
                ["replicaID"] = created.GetProperty("replicaID").GetString(),
                ["syncLayers"] = "[{\"id\":0,\"syncDirection\":\"download\"}]",
                ["f"] = "json"
            }));

        (await response.Content.ReadAsStringAsync()).Should().Contain("syncModel perLayer");
    }

    private void AllowUpdates()
    {
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Update", "Sync"]);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Update", "Sync"]);
    }

    private Task<JsonElement> UploadNameAsync(
        string replicaId,
        (long ObjectId, string Name) row,
        params (int Id, long ServerGen, string Direction)[] layers)
        => PostJsonAsync("synchronizeReplica", new
        {
            replicaID = replicaId,
            syncLayers = FormatLayers(layers),
            conflictHandling = "manualReview",
            edits = $"[{{\"id\":0,\"updates\":[{{\"attributes\":{{\"objectid\":{row.ObjectId},\"name\":\"{row.Name}\"}}}}]}}]",
            f = "json"
        });

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_LayerWithoutDirectionOrGeneration_IsNotReported()
    {
        var (replicaId, held) = await CreateTwoLayerReplicaAsync("unlisted-layer");

        var synced = await SyncLayersAsync(replicaId, (0, held, "download"));

        synced.GetProperty("layerServerGens").EnumerateArray().Select(static layer => layer.GetProperty("id").GetInt32()).Should().Equal(0);
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_ReadsAndValidatesLayerServerGens()
    {
        var (replicaId, held) = await CreateTwoLayerReplicaAsync("layer-server-gens");
        var synced = await PostJsonAsync("synchronizeReplica", new
        {
            replicaID = replicaId,
            syncDirection = "download",
            layerServerGens = JsonSerializer.Serialize(new[] { new { id = 0, serverGen = held }, new { id = 1, serverGen = held } }),
            f = "json"
        });
        synced.GetProperty("success").GetBoolean().Should().BeTrue(synced.ToString());
        synced.GetProperty("layerServerGens").EnumerateArray()
            .Select(static layer => layer.GetProperty("id").GetInt32())
            .Should().Equal(0, 1);

        (await PostSyncFormAsync(replicaId, ("syncDirection", "download"), ("layerServerGens", "[{\"id\":99,\"serverGen\":0}]")))
            .Should().Contain("layer 99");
        (await PostSyncFormAsync(replicaId,
            ("syncLayers", $"[{{\"id\":0,\"serverGen\":{held},\"syncDirection\":\"download\"}}]"),
            ("layerServerGens", $"[{{\"id\":0,\"serverGen\":{held + 1}}}]")))
            .Should().Contain("disagrees with syncLayers");
    }

    private async Task<string> PostSyncFormAsync(string replicaId, params (string Key, string Value)[] entries)
    {
        var form = new Dictionary<string, string?> { ["replicaID"] = replicaId, ["f"] = "json" };
        foreach (var (key, value) in entries)
        {
            form[key] = value;
        }

        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            new FormUrlEncodedContent(form));
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<(string ReplicaId, long Held)> CreateTwoLayerReplicaAsync(string replicaName)
    {
        var created = await PostJsonAsync("createReplica", new { replicaName, layers = "0,1", syncModel = "perLayer", f = "json" });
        IsFlagged(created, "exceededTransferLimit").Should().BeFalse();
        return (created.GetProperty("replicaID").GetString()!, LayerGeneration(created, 0));
    }

    private Task<JsonElement> SyncLayersAsync(string replicaId, params (int Id, long ServerGen, string Direction)[] layers)
        => PostJsonAsync("synchronizeReplica", new { replicaID = replicaId, syncLayers = FormatLayers(layers), f = "json" });

    private static string FormatLayers(params (int Id, long ServerGen, string Direction)[] layers)
        => JsonSerializer.Serialize(layers.Select(static layer => new { id = layer.Id, serverGen = layer.ServerGen, syncDirection = layer.Direction }));

    private static long LayerGeneration(JsonElement response, int layerId)
        => response.GetProperty("layerServerGens").EnumerateArray()
            .Single(layer => layer.GetProperty("id").GetInt32() == layerId).GetProperty("serverGen").GetInt64();
}
