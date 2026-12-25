// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed partial class FeatureServerReplicaDeliveryWindowTests : IAsyncLifetime
{
    private const int MaxChangesPerLayer = 250;

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureWebHost(builder =>
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Limits:Query:MaxRecordCount"] = "100",
                ["Limits:Query:DefaultRecordCount"] = "100",
                ["Limits:Replica:MaxChangesPerLayer"] = MaxChangesPerLayer.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
        });
    });

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Sync"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task CreateReplica_ScopeLargerThanQueryAndChangeLimits_DeliversEveryFeatureInBoundedWindows()
    {
        // 600 rows in an otherwise empty area: more than the 100-record query cap and the 250-change limit.
        // Explicit high object ids keep the rows distinct from every other fixture's change history.
        await InsertFeaturesAsync(firstObjectId: 7_410_000_000, count: 600, longitude: 170.0, latitude: -44.0);
        var expected = await ReadRowsAsync(7_410_000_000, 7_410_000_599);
        expected.Should().HaveCount(600);

        var created = await PostJsonAsync("createReplica", new
        {
            replicaName = "windowed-first-sync",
            layers = "0",
            syncModel = "perReplica",
            geometry = "{\"xmin\":169.9,\"ymin\":-44.1,\"xmax\":170.9,\"ymax\":-43.1}",
            geometryType = "esriGeometryEnvelope",
            inSR = "4326",
            f = "json"
        });
        var replicaId = created.GetProperty("replicaID").GetString()!;
        created.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue(
            "600 in-scope rows cannot fit one 250-change window");

        var client = new Dictionary<long, (string? Name, double X, double Y)>();
        var windows = 1;
        ApplyAdds(client, created.GetProperty("layers")[0].GetProperty("features"));
        var cursor = created.GetProperty("serverGen").GetInt64();

        var exceeded = true;
        while (exceeded)
        {
            windows.Should().BeLessThan(40, "every window must advance the replica cursor");
            var synced = await DownloadAsync(replicaId, cursor);
            var layer = synced.GetProperty("edits").EnumerateArray().Should().ContainSingle().Subject;
            (layer.GetProperty("adds").GetInt32() + layer.GetProperty("updates").GetInt32() + layer.GetProperty("deletes").GetInt32())
                .Should().BeLessThanOrEqualTo(MaxChangesPerLayer);
            if (layer.TryGetProperty("addFeatures", out var addFeatures))
            {
                ApplyAdds(client, addFeatures);
            }

            var next = synced.GetProperty("serverGen").GetInt64();
            next.Should().BeGreaterThanOrEqualTo(cursor);
            exceeded = synced.TryGetProperty("exceededTransferLimit", out var flag) && flag.GetBoolean();
            if (exceeded)
            {
                next.Should().BeGreaterThan(cursor, "a windowed download must move the cursor");
            }

            cursor = next;
            windows++;
        }

        windows.Should().BeGreaterThanOrEqualTo(3, "600 rows at no more than 250 per window need at least three windows");
        client.Should().BeEquivalentTo(expected, "the windows together must deliver every scoped row exactly as stored");
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task CreateReplica_SmallScopeOnLayerWithLargeUnrelatedHistory_ReturnsTheWholeSnapshot()
    {
        // The window limit counts only changes deliverable to the replica.
        // Out-of-scope changes must not narrow a syncModel=none snapshot window,
        // which cannot be continued.
        await InsertFeaturesAsync(firstObjectId: 7_430_000_000, count: 300, longitude: 160.0, latitude: -40.0);
        await InsertFeaturesAsync(firstObjectId: 7_431_000_000, count: 2, longitude: -60.0, latitude: -60.0);
        var expected = await ReadRowsAsync(7_431_000_000, 7_431_000_001);
        expected.Should().HaveCount(2);

        var created = await PostJsonAsync("createReplica", new
        {
            replicaName = "tiny-snapshot",
            layers = "0",
            syncModel = "none",
            geometry = "{\"xmin\":-60.5,\"ymin\":-60.5,\"xmax\":-59.5,\"ymax\":-59.5}",
            geometryType = "esriGeometryEnvelope",
            inSR = "4326",
            f = "json"
        });

        created.TryGetProperty("error", out _).Should().BeFalse(created.GetRawText());
        (created.TryGetProperty("exceededTransferLimit", out var flag) && flag.GetBoolean()).Should().BeFalse();
        var client = new Dictionary<long, (string? Name, double X, double Y)>();
        ApplyAdds(client, created.GetProperty("layers")[0].GetProperty("features"));
        client.Should().BeEquivalentTo(expected, "the snapshot must carry exactly the scoped rows as stored");
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_BacklogLargerThanChangeLimit_AdvancesInWindowsAndConverges()
    {
        const long firstObjectId = 7_420_000_000;
        var created = await PostJsonAsync("createReplica", new
        {
            replicaName = "windowed-backlog",
            layers = "0",
            syncModel = "perReplica",
            geometry = "{\"xmin\":-60.1,\"ymin\":-50.1,\"xmax\":-59.1,\"ymax\":-49.1}",
            geometryType = "esriGeometryEnvelope",
            inSR = "4326",
            f = "json"
        });
        var replicaId = created.GetProperty("replicaID").GetString()!;
        var cursor = created.GetProperty("serverGen").GetInt64();
        var client = new Dictionary<long, (string? Name, double X, double Y)>();

        // Drain whatever history the creation window did not reach before the backlog is written.
        var exceeded = created.TryGetProperty("exceededTransferLimit", out var createdFlag) && createdFlag.GetBoolean();
        while (exceeded)
        {
            var drained = await DownloadAsync(replicaId, cursor);
            cursor = drained.GetProperty("serverGen").GetInt64();
            exceeded = drained.TryGetProperty("exceededTransferLimit", out var flag) && flag.GetBoolean();
        }

        // The replica goes offline over a busy period: 600 inserts, 50 later renames, 20 later deletes.
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -60.0, latitude: -50.0);
        await ExecuteSqlAsync(
            "UPDATE features SET attributes = jsonb_set(attributes, '{name}', to_jsonb('renamed-' || (objectid - @first)::text)) WHERE layer_id = 0 AND objectid BETWEEN @first AND @first + 49",
            firstObjectId);
        await ExecuteSqlAsync(
            "DELETE FROM features WHERE layer_id = 0 AND objectid BETWEEN @first + 100 AND @first + 119",
            firstObjectId);
        var expected = await ReadRowsAsync(firstObjectId, firstObjectId + 599);
        expected.Should().HaveCount(580);

        var windows = 0;
        exceeded = true;
        while (exceeded)
        {
            windows.Should().BeLessThan(40, "every window must advance the replica cursor");
            var synced = await DownloadAsync(replicaId, cursor);
            var layer = synced.GetProperty("edits").EnumerateArray().Should().ContainSingle().Subject;
            (layer.GetProperty("adds").GetInt32() + layer.GetProperty("updates").GetInt32() + layer.GetProperty("deletes").GetInt32())
                .Should().BeLessThanOrEqualTo(MaxChangesPerLayer);

            if (layer.TryGetProperty("addFeatures", out var addFeatures))
            {
                ApplyAdds(client, addFeatures);
            }

            if (layer.TryGetProperty("updateFeatures", out var updateFeatures))
            {
                foreach (var row in updateFeatures.EnumerateArray().Select(ReadFeature))
                {
                    client.Should().ContainKey(row.Id, "an update must never arrive for a row the client has not received");
                    client[row.Id] = (row.Name, row.X, row.Y);
                }
            }

            if (layer.TryGetProperty("deleteIds", out var deleteIds))
            {
                foreach (var deleteId in deleteIds.EnumerateArray().Select(id => id.GetInt64()))
                {
                    client.Remove(deleteId);
                }
            }

            var next = synced.GetProperty("serverGen").GetInt64();
            exceeded = synced.TryGetProperty("exceededTransferLimit", out var flag) && flag.GetBoolean();
            if (exceeded)
            {
                next.Should().BeGreaterThan(cursor, "a windowed download must move the cursor");
            }

            cursor = next;
            windows++;
        }

        windows.Should().BeGreaterThanOrEqualTo(3, "a 670-change backlog at no more than 250 changes per window needs at least three windows");
        client.Should().BeEquivalentTo(expected, "applying every window must converge on the stored rows");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_RetryFromAnOlderGenerationWithALargeBacklog_ReportsOnlyTheGenerationItDelivered()
    {
        const long firstObjectId = 7_440_000_000;
        var created = await CreateReplicaAsync("windowed-retry", "{\"xmin\":-70.1,\"ymin\":-55.1,\"xmax\":-69.1,\"ymax\":-54.1}");
        var replicaId = created.GetProperty("replicaID").GetString()!;
        var held = (await DrainAsync(replicaId, created.GetProperty("serverGen").GetInt64())).Cursor;

        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -70.0, latitude: -55.0);
        var expected = await ReadRowsAsync(firstObjectId, firstObjectId + 599);
        await DrainAsync(replicaId, held);

        // The client lost every one of those responses, so it asks again from the generation it still holds.
        var retried = await DrainAsync(replicaId, held);

        retried.Rows.Should().BeEquivalentTo(expected, "a retry must deliver every change after the acknowledged generation");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_UploadBetweenRetriedWindows_DoesNotReportAnUndeliveredGeneration()
    {
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Sync"]);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Sync"]);
        var created = await CreateReplicaAsync("windowed-upload", "{\"xmin\":-60.1,\"ymin\":-55.1,\"xmax\":-59.1,\"ymax\":-54.1}");
        var replicaId = created.GetProperty("replicaID").GetString()!;
        var held = (await DrainAsync(replicaId, created.GetProperty("serverGen").GetInt64())).Cursor;
        await InsertFeaturesAsync(7_470_000_000, count: 600, longitude: -60.0, latitude: -55.0);
        await DrainAsync(replicaId, held);
        var retriedWindow = (await DownloadAsync(replicaId, held)).GetProperty("serverGen").GetInt64();

        var uploaded = await PostJsonAsync("synchronizeReplica", new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            replicaServerGen = retriedWindow,
            edits = "[{\"id\":0,\"adds\":[{\"attributes\":{\"name\":\"windowed-upload\"},\"geometry\":{\"x\":-59.5,\"y\":-54.5}}]}]",
            f = "json"
        });

        uploaded.GetProperty("serverGen").GetInt64().Should().Be(retriedWindow);
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_PerLayerSyncLayersServerGenRetry_ReturnsTheSameChangesBothTimes()
    {
        const long firstObjectId = 7_450_000_000;
        var (replicaId, layerGen) = await CreateDrainedPerLayerReplicaAsync();
        await SeedMixedLayerChangesAsync(firstObjectId);

        var syncLayers = FormatSyncLayers(layerGen);
        var first = await DownloadPerLayerAsync(replicaId, syncLayers);
        var second = await DownloadPerLayerAsync(replicaId, syncLayers);

        var firstEdit = first.GetProperty("edits")[0];
        var secondEdit = second.GetProperty("edits")[0];
        firstEdit.GetProperty("adds").GetInt32().Should().Be(2);
        secondEdit.GetProperty("adds").GetInt32().Should().Be(firstEdit.GetProperty("adds").GetInt32());
        secondEdit.GetProperty("updates").GetInt32().Should().Be(firstEdit.GetProperty("updates").GetInt32());
        secondEdit.GetProperty("deletes").GetInt32().Should().Be(firstEdit.GetProperty("deletes").GetInt32());
    }

    private async Task<(string ReplicaId, long LayerGen)> CreateDrainedPerLayerReplicaAsync()
    {
        var created = await PostJsonAsync("createReplica", new
        {
            replicaName = "per-layer-retry",
            layers = "0",
            syncModel = "perLayer",
            geometry = "{\"xmin\":-80.1,\"ymin\":-60.1,\"xmax\":-79.1,\"ymax\":-59.1}",
            geometryType = "esriGeometryEnvelope",
            inSR = "4326",
            f = "json"
        });
        var replicaId = created.GetProperty("replicaID").GetString()!;
        var layerGen = created.GetProperty("layerServerGens")[0].GetProperty("serverGen").GetInt64();
        var exceeded = created.TryGetProperty("exceededTransferLimit", out var createdFlag) && createdFlag.GetBoolean();
        while (exceeded)
        {
            var drained = await DownloadPerLayerAsync(replicaId, FormatSyncLayers(layerGen));
            layerGen = drained.GetProperty("layerServerGens")[0].GetProperty("serverGen").GetInt64();
            exceeded = drained.TryGetProperty("exceededTransferLimit", out var flag) && flag.GetBoolean();
        }

        return (replicaId, layerGen);
    }

    private async Task SeedMixedLayerChangesAsync(long firstObjectId)
    {
        await InsertFeaturesAsync(firstObjectId, count: 2, longitude: -80.0, latitude: -60.0);
        await InsertFeaturesAsync(firstObjectId + 10, count: 1, longitude: -80.0, latitude: -60.0);
        await ExecuteSqlAsync(
            "UPDATE features SET attributes = jsonb_set(attributes, '{name}', '\"updated-per-layer\"') WHERE layer_id = 0 AND objectid = @first",
            firstObjectId);
        await ExecuteSqlAsync(
            "DELETE FROM features WHERE layer_id = 0 AND objectid = @first + 10",
            firstObjectId);
    }

    private static string FormatSyncLayers(long layerGen)
        => JsonSerializer.Serialize(new[] { new { id = 0, serverGen = layerGen, syncDirection = "download" } });

    private Task<JsonElement> DownloadPerLayerAsync(string replicaId, string syncLayers)
        => PostJsonAsync("synchronizeReplica", new { replicaID = replicaId, syncDirection = "download", syncLayers, f = "json" });

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_FullResyncAfterCompactionLargerThanOneWindow_CompletesAndIncludesOwnEdits()
    {
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Sync"]);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Sync"]);
        const long firstObjectId = 7_480_000_000;
        var (replicaId, held) = await CreateDrainedReplicaAsync("compacted-resync", "{\"xmin\":-90.1,\"ymin\":-60.1,\"xmax\":-89.1,\"ymax\":-59.1}");
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -90.0, latitude: -60.0);
        var midGen = await ReadObjectGenerationAsync(firstObjectId + 350);
        await UploadOwnFeatureAsync(replicaId, held);
        var expected = await ReadRowsAsync(firstObjectId, firstObjectId + 599);

        await SetCompactedThroughAsync(midGen);
        try
        {
            var received = await DrainFullResyncAsync(replicaId, held, midGen);
            received.Values.Select(static row => row.Name).Should().Contain("own-upload");
            foreach (var pair in expected)
            {
                received.Should().ContainKey(pair.Key);
            }
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    private async Task<(string ReplicaId, long Held)> CreateDrainedReplicaAsync(string name, string geometry)
    {
        var created = await CreateReplicaAsync(name, geometry);
        var replicaId = created.GetProperty("replicaID").GetString()!;
        var held = (await DrainAsync(replicaId, created.GetProperty("serverGen").GetInt64())).Cursor;
        return (replicaId, held);
    }

    private Task<JsonElement> UploadOwnFeatureAsync(string replicaId, long held)
        => PostJsonAsync("synchronizeReplica", new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            replicaServerGen = held,
            edits = "[{\"id\":0,\"adds\":[{\"attributes\":{\"name\":\"own-upload\"},\"geometry\":{\"x\":-89.5,\"y\":-59.5}}]}]",
            f = "json"
        });

    private async Task<Dictionary<long, (string? Name, double X, double Y)>> DrainFullResyncAsync(
        string replicaId,
        long held,
        long midGen)
    {
        var firstWindow = await DownloadAsync(replicaId, held);
        firstWindow.GetProperty("fullResyncRequired").GetBoolean().Should().BeTrue();
        firstWindow.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
        var cursor = firstWindow.GetProperty("serverGen").GetInt64();
        cursor.Should().BeLessThan(midGen);

        var received = new Dictionary<long, (string? Name, double X, double Y)>();
        if (firstWindow.GetProperty("edits")[0].TryGetProperty("addFeatures", out var firstAdds))
        {
            ApplyAdds(received, firstAdds);
        }

        var exceeded = true;
        for (var windows = 1; exceeded; windows++)
        {
            windows.Should().BeLessThan(40, "a full resync after compaction must not restart");
            var page = await DownloadAsync(replicaId, cursor);
            (page.TryGetProperty("fullResyncRequired", out var restartFlag) && restartFlag.GetBoolean())
                .Should().BeFalse("continuation windows must not restart the full resync");
            if (page.GetProperty("edits")[0].TryGetProperty("addFeatures", out var adds))
            {
                ApplyAdds(received, adds);
            }

            cursor = page.GetProperty("serverGen").GetInt64();
            exceeded = page.TryGetProperty("exceededTransferLimit", out var flag) && flag.GetBoolean();
        }

        return received;
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_WithReplicaIdAfterCompactionLargerThanOneWindow_CompletesWithoutRestarting()
    {
        const long firstObjectId = 7_490_000_000;
        var (replicaId, held) = await CreateDrainedReplicaAsync("compacted-extract", "{\"xmin\":-100.1,\"ymin\":-60.1,\"xmax\":-99.1,\"ymax\":-59.1}");
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -100.0, latitude: -60.0);
        var midGen = await ReadObjectGenerationAsync(firstObjectId + 350);

        await SetCompactedThroughAsync(midGen);
        try
        {
            var first = await ExtractIdsAsync(replicaId, held);
            first.GetProperty("fullResyncRequired").GetBoolean().Should().BeTrue();
            first.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
            var cursor = first.GetProperty("serverGen").GetInt64();
            cursor.Should().BeLessThan(midGen);

            var second = await ExtractIdsAsync(replicaId, cursor);
            (second.TryGetProperty("fullResyncRequired", out var restartFlag) && restartFlag.GetBoolean())
                .Should().BeFalse("extractChanges continuation must not restart the full resync");
            second.GetProperty("serverGen").GetInt64().Should().BeGreaterThan(cursor);
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    private Task<JsonElement> ExtractIdsAsync(string replicaId, long serverGen)
        => PostJsonAsync("extractChanges", new { replicaID = replicaId, layers = "0", serverGen, returnIdsOnly = true, f = "json" });

    private Task<long> ReadObjectGenerationAsync(long objectId)
        => ReadScalarInt64Async(
            "SELECT generation FROM honua.feature_changes WHERE layer_id = 0 AND objectid = @oid ORDER BY generation DESC LIMIT 1",
            objectId);

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task CreateReplica_AfterCompactionLargerThanOneWindow_CompletesWithoutRestarting()
    {
        const long firstObjectId = 7_500_000_000;
        await InsertFeaturesAsync(firstObjectId, count: 600, longitude: -110.0, latitude: -60.0);
        var midGen = await ReadScalarInt64Async(
            "SELECT generation FROM honua.feature_changes WHERE layer_id = 0 AND objectid = @oid ORDER BY generation DESC LIMIT 1",
            firstObjectId + 350);
        await SetCompactedThroughAsync(midGen);
        try
        {
            var created = await CreateReplicaAsync("post-compaction-create", "{\"xmin\":-110.1,\"ymin\":-60.1,\"xmax\":-109.1,\"ymax\":-59.1}");
            var replicaId = created.GetProperty("replicaID").GetString()!;
            created.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
            var cursor = created.GetProperty("serverGen").GetInt64();
            cursor.Should().BeLessThan(midGen);

            var next = await DownloadAsync(replicaId, cursor);
            (next.TryGetProperty("fullResyncRequired", out var restartFlag) && restartFlag.GetBoolean())
                .Should().BeFalse("a newly created replica must continue its initial download without restarting");
            next.GetProperty("serverGen").GetInt64().Should().BeGreaterThan(cursor);
        }
        finally
        {
            await SetCompactedThroughAsync(0);
        }
    }

    private async Task<long> ReadScalarInt64Async(string sql, long objectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("oid", objectId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task SetCompactedThroughAsync(long generation)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE honua.feature_change_prefix SET compacted_through = @gen WHERE singleton;";
        command.Parameters.AddWithValue("gen", generation);
        await command.ExecuteNonQueryAsync();
    }

    private Task<JsonElement> CreateReplicaAsync(string replicaName, string geometry)
        => PostJsonAsync("createReplica", new
        {
            replicaName,
            layers = "0",
            syncModel = "perReplica",
            geometry,
            geometryType = "esriGeometryEnvelope",
            inSR = "4326",
            f = "json"
        });

    private async Task<(long Cursor, Dictionary<long, (string? Name, double X, double Y)> Rows)> DrainAsync(string replicaId, long cursor)
    {
        var rows = new Dictionary<long, (string? Name, double X, double Y)>();
        for (var window = 0; window < 40; window++)
        {
            var synced = await DownloadAsync(replicaId, cursor);
            if (synced.GetProperty("edits")[0].TryGetProperty("addFeatures", out var addFeatures))
            {
                ApplyAdds(rows, addFeatures);
            }

            cursor = synced.GetProperty("serverGen").GetInt64();
            if (!synced.TryGetProperty("exceededTransferLimit", out var flag) || !flag.GetBoolean())
            {
                return (cursor, rows);
            }
        }

        throw new InvalidOperationException("The replica did not finish its download within 40 windows.");
    }

    private static void ApplyAdds(Dictionary<long, (string? Name, double X, double Y)> client, JsonElement features)
    {
        foreach (var row in features.EnumerateArray().Select(ReadFeature))
        {
            client.Should().NotContainKey(row.Id, "a row must be added exactly once across windows");
            client[row.Id] = (row.Name, row.X, row.Y);
        }
    }

    private static (long Id, string? Name, double X, double Y) ReadFeature(JsonElement feature)
        => (feature.GetProperty("attributes").GetProperty("objectid").GetInt64(),
            feature.GetProperty("attributes").GetProperty("name").GetString(),
            feature.GetProperty("geometry").GetProperty("x").GetDouble(),
            feature.GetProperty("geometry").GetProperty("y").GetDouble());

    private async Task<JsonElement> DownloadAsync(string replicaId, long replicaServerGen)
        => await PostJsonAsync("synchronizeReplica", new
        {
            replicaID = replicaId,
            syncDirection = "download",
            replicaServerGen,
            f = "json"
        });

    private async Task<JsonElement> PostJsonAsync(string operation, object payload)
    {
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{operation}", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        return document.RootElement.Clone();
    }

    private async Task InsertFeaturesAsync(long firstObjectId, int count, double longitude, double latitude)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (objectid, layer_id, geometry, attributes)
            SELECT @first + n,
                   0,
                   ST_SetSRID(ST_MakePoint(@longitude + n * 0.001, @latitude + n * 0.0005), 4326),
                   jsonb_build_object('name', format('window-%s', n))
            FROM generate_series(0, @count - 1) AS n;
            """;
        command.Parameters.AddWithValue("first", firstObjectId);
        command.Parameters.AddWithValue("count", count);
        command.Parameters.AddWithValue("longitude", longitude);
        command.Parameters.AddWithValue("latitude", latitude);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ExecuteSqlAsync(string sql, long firstObjectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("first", firstObjectId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Dictionary<long, (string? Name, double X, double Y)>> ReadRowsAsync(long fromObjectId, long toObjectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT objectid, attributes->>'name', ST_X(geometry), ST_Y(geometry)
            FROM features
            WHERE layer_id = 0 AND objectid BETWEEN @from AND @to
            """;
        command.Parameters.AddWithValue("from", fromObjectId);
        command.Parameters.AddWithValue("to", toObjectId);
        var rows = new Dictionary<long, (string? Name, double X, double Y)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows[reader.GetInt64(0)] = (reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetDouble(2), reader.GetDouble(3));
        }

        return rows;
    }
}
