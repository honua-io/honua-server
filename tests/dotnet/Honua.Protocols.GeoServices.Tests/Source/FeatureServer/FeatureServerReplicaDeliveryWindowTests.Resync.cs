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
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_FullResyncStartRepeated_StartsAgain()
    {
        const long firstObjectId = 7_510_000_000;
        var (replicaId, held) = await CreateDrainedReplicaAsync("repeated-resync", "{\"xmin\":-120.1,\"ymin\":-60.1,\"xmax\":-119.1,\"ymax\":-59.1}");
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -120.0, latitude: -60.0);
        await SetCompactedThroughAsync(await ReadObjectGenerationAsync(firstObjectId + 350));
        try
        {
            var lost = await DownloadAsync(replicaId, held);
            var repeated = await DownloadAsync(replicaId, held);

            IsFlagged(lost, "fullResyncRequired").Should().BeTrue();
            IsFlagged(repeated, "fullResyncRequired").Should().BeTrue(
                "the client never saw the first response, so it still has to discard its rows");
            repeated.GetProperty("serverGen").GetInt64().Should().Be(lost.GetProperty("serverGen").GetInt64());
            var continued = await DownloadAsync(replicaId, repeated.GetProperty("serverGen").GetInt64());
            IsFlagged(continued, "fullResyncRequired").Should().BeFalse("the next window continues the resync");
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_FullResyncStartRepeated_StartsAgain()
    {
        const long firstObjectId = 7_520_000_000;
        var (replicaId, held) = await CreateDrainedReplicaAsync("repeated-extract", "{\"xmin\":-130.1,\"ymin\":-60.1,\"xmax\":-129.1,\"ymax\":-59.1}");
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -130.0, latitude: -60.0);
        await SetCompactedThroughAsync(await ReadObjectGenerationAsync(firstObjectId + 350));
        try
        {
            var lost = await ExtractIdsAsync(replicaId, held);
            var repeated = await ExtractIdsAsync(replicaId, held);

            IsFlagged(lost, "fullResyncRequired").Should().BeTrue();
            IsFlagged(repeated, "fullResyncRequired").Should().BeTrue();
            repeated.GetProperty("serverGen").GetInt64().Should().Be(lost.GetProperty("serverGen").GetInt64());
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
    public async Task SynchronizeReplica_UploadDuringInitialDownload_IsNotDeliveredBack()
    {
        const long firstObjectId = 7_530_000_000;
        AllowUploads();
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -90.0, latitude: -60.0);
        var expected = await ReadRowsAsync(firstObjectId, firstObjectId + 599);
        var created = await CreateReplicaAsync("upload-during-create", "{\"xmin\":-90.1,\"ymin\":-60.1,\"xmax\":-89.1,\"ymax\":-59.1}");
        IsFlagged(created, "exceededTransferLimit").Should().BeTrue();
        var replicaId = created.GetProperty("replicaID").GetString()!;
        var cursor = created.GetProperty("serverGen").GetInt64();
        var received = new Dictionary<long, (string? Name, double X, double Y)>();
        ApplyAdds(received, created.GetProperty("layers")[0].GetProperty("features"));

        await UploadOwnFeatureAsync(replicaId, cursor);
        var remaining = await DrainAsync(replicaId, cursor);

        remaining.Rows.Values.Should().NotContain(row => row.Name == "own-upload", "the client already holds what it uploaded");
        received.Concat(remaining.Rows).Should().BeEquivalentTo(expected);
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_LastResyncWindowRepeated_DeliversOwnUploadsAgain()
    {
        const long firstObjectId = 7_550_000_000;
        AllowUploads();
        var (replicaId, held) = await CreateDrainedReplicaAsync("repeated-last-window", "{\"xmin\":-90.1,\"ymin\":-60.1,\"xmax\":-89.1,\"ymax\":-59.1}");
        await InsertFeaturesAsync(firstObjectId, count: 300, longitude: -90.0, latitude: -60.0);
        await UploadOwnFeatureAsync(replicaId, held);
        await SetCompactedThroughAsync(await ReadObjectGenerationAsync(firstObjectId));
        try
        {
            var beforeLast = (await DownloadAsync(replicaId, held)).GetProperty("serverGen").GetInt64();
            var last = await DownloadAsync(replicaId, beforeLast);
            while (IsFlagged(last, "exceededTransferLimit"))
            {
                beforeLast = last.GetProperty("serverGen").GetInt64();
                last = await DownloadAsync(replicaId, beforeLast);
            }

            var repeated = await DownloadAsync(replicaId, beforeLast);

            AddedNames(last).Should().Contain("own-upload");
            AddedNames(repeated).Should().Equal(AddedNames(last));
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_FullResyncWhenTheReplicaCursorIsCurrent_DoesNotRestart()
    {
        const long firstObjectId = 7_590_000_000;
        var (replicaId, held) = await CreateDrainedReplicaAsync("current-cursor", "{\"xmin\":-140.1,\"ymin\":-60.1,\"xmax\":-139.1,\"ymax\":-59.1}");
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -140.0, latitude: -60.0);
        await DrainAsync(replicaId, held);
        await SetCompactedThroughAsync(await ReadObjectGenerationAsync(firstObjectId + 599));
        try
        {
            var started = await ExtractIdsAsync(replicaId, held);
            var continued = await ExtractIdsAsync(replicaId, started.GetProperty("serverGen").GetInt64());

            IsFlagged(started, "fullResyncRequired").Should().BeTrue();
            IsFlagged(continued, "fullResyncRequired").Should().BeFalse("the replica cursor being current does not end the resync");
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_WithoutReplicaIdFromZeroAfterLargeCompaction_ReportsLimitAndRecovery()
        => await AssertUncontinuableCompactedExtractChangesAsync(staleObjectOffset: null);

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_WithoutReplicaIdFromStaleGenerationAfterLargeCompaction_ReportsLimitAndRecovery()
        => await AssertUncontinuableCompactedExtractChangesAsync(staleObjectOffset: 10);

    private async Task AssertUncontinuableCompactedExtractChangesAsync(long? staleObjectOffset)
    {
        const long firstObjectId = 7_630_000_000;
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -150.0, latitude: -60.0);
        var midGen = await ReadObjectGenerationAsync(firstObjectId + 350);
        var serverGen = staleObjectOffset is { } offset
            ? await ReadObjectGenerationAsync(firstObjectId + offset)
            : 0;

        await SetCompactedThroughAsync(midGen);
        try
        {
            using var content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    layers = "0",
                    serverGen,
                    returnIdsOnly = true,
                    f = "json"
                }),
                System.Text.Encoding.UTF8,
                "application/json");
            using var response = await _fixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/extractChanges",
                content);
            var body = await response.Content.ReadAsStringAsync();

            using var document = JsonDocument.Parse(body);
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400, body);
            error.ToString().Should().Contain("replicaID");
            error.ToString().Should().Contain("MaxChangesPerLayer");
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    private static string?[] AddedNames(JsonElement response)
        => response.GetProperty("edits")[0].TryGetProperty("addFeatures", out var features)
            ? [.. features.EnumerateArray().Select(static row => row.GetProperty("attributes").GetProperty("name").GetString())]
            : [];

    private void AllowUploads()
    {
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Sync"]);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Sync"]);
    }

    private static bool IsFlagged(JsonElement response, string flag)
        => response.TryGetProperty(flag, out var value) && value.GetBoolean();
}
