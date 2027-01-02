// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.Configuration;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class ReplicationDurabilityTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete", "Sync"]);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Update", "Delete", "Sync"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.CreateReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task CreateReplica_PersistsToPostgres_SurvivesCacheEviction()
    {
        // Create a replica via HTTP
        var createPayload = JsonSerializer.Serialize(new
        {
            replicaName = "DurabilityTest",
            layers = "0",
            syncModel = "perReplica",
            f = "json"
        });

        using var createContentBody = new StringContent(createPayload, Encoding.UTF8, "application/json");
        var createResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            createContentBody);
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var createContent = await createResponse.Content.ReadAsStringAsync();
        using var createDoc = JsonDocument.Parse(createContent);
        var replicaId = createDoc.RootElement.GetProperty("replicaID").GetString()!;

        // Verify replica is accessible via the repository (Postgres)
        var repo = _fixture.GetService<IReplicaRepository>();
        var record = await repo.GetAsync(replicaId);
        record.Should().NotBeNull();
        var recordValue = record!.Value;
        recordValue.ReplicaName.Should().Be("DurabilityTest");
        recordValue.ServiceId.Should().Be(WebAppFixture.TestServiceId);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_NewReplica_ReturnsServerGenFields()
    {
        var replicaId = await CreateReplicaAsync("GenFieldsTest");

        var extractPayload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            f = "json"
        });

        using var requestContent = new StringContent(extractPayload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/extractChanges",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        root.GetProperty("success").GetBoolean().Should().BeTrue();
        root.TryGetProperty("serverGen", out var serverGen).Should().BeTrue();
        serverGen.GetInt64().Should().BeGreaterThanOrEqualTo(0);
        root.TryGetProperty("minServerGen", out _).Should().BeTrue();
        root.TryGetProperty("maxServerGen", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_AdvancesSyncGeneration()
    {
        var replicaId = await CreateReplicaAsync("SyncGenTest");
        var repo = _fixture.GetService<IReplicaRepository>();
        var beforeRecord = await repo.GetAsync(replicaId);
        beforeRecord.Should().NotBeNull();
        var beforeGen = beforeRecord!.Value.LastSyncGeneration;

        using var editContent = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("features", """[{"attributes":{"objectid":1,"name":"advance-gen-edit"}}]"""),
            new KeyValuePair<string, string>("f", "json")
        ]);
        var editResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/updateFeatures",
            editContent);
        editResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var editJson = await editResponse.ReadGeoServicesSuccessAsync();
        editJson.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeTrue();

        var syncPayload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "download",
            f = "json"
        });

        using var requestContent = new StringContent(syncPayload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        root.GetProperty("success").GetBoolean().Should().BeTrue();
        var serverGen = root.GetProperty("serverGen").GetInt64();
        serverGen.Should().BeGreaterThan(beforeGen);

        var record = await repo.GetAsync(replicaId);
        record.Should().NotBeNull();
        record!.Value.LastSyncGeneration.Should().Be(serverGen);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_Upload_AppliesEditsAndAdvancesGen()
    {
        var replicaId = await CreateReplicaAsync("UploadGenTest");
        var repo = _fixture.GetService<IReplicaRepository>();
        var changeTracker = _fixture.GetService<IChangeTracker>();

        var syncPayload1 = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "download",
            f = "json"
        });

        using var requestContent1 = new StringContent(syncPayload1, Encoding.UTF8, "application/json");
        var response1 = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            requestContent1);
        response1.StatusCode.Should().Be(HttpStatusCode.OK);

        var content1 = await response1.Content.ReadAsStringAsync();
        using var doc1 = JsonDocument.Parse(content1);
        var gen1 = doc1.RootElement.GetProperty("serverGen").GetInt64();
        var beforeUpload = (await repo.GetAsync(replicaId))!.Value;

        const string updatedName = "updated-via-sync";
        var editsJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new { attributes = new { objectid = 1, name = updatedName } }
                }
            }
        });
        var syncPayload2 = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            edits = editsJson,
            f = "json"
        });

        using var requestContent2 = new StringContent(syncPayload2, Encoding.UTF8, "application/json");
        var response2 = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            requestContent2);
        response2.StatusCode.Should().Be(HttpStatusCode.OK);

        var content2 = await response2.Content.ReadAsStringAsync();
        using var doc2 = JsonDocument.Parse(content2);
        var root2 = doc2.RootElement;
        root2.GetProperty("success").GetBoolean().Should().BeTrue();
        root2.GetProperty("appliedUpdates").GetInt32().Should().Be(1);

        var currentGenAfter = await changeTracker.GetCurrentGenerationAsync();
        currentGenAfter.Should().BeGreaterThan(gen1);

        var afterUpload = (await repo.GetAsync(replicaId))!.Value;
        afterUpload.UploadBaseGeneration.Should().BeGreaterThan(beforeUpload.UploadBaseGeneration);

        var queryResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=objectid%3D1&outFields=name&f=json");
        var queryRoot = await queryResponse.ReadGeoServicesSuccessAsync();
        queryRoot.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject
            .GetProperty("attributes").GetProperty("name").GetString().Should().Be(updatedName);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_UploadFailure_DoesNotAdvanceGeneration()
    {
        var replicaId = await CreateReplicaAsync("UploadFailureGenTest");

        var baselinePayload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "download",
            f = "json"
        });

        using var baselineContent = new StringContent(baselinePayload, Encoding.UTF8, "application/json");
        var baselineResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            baselineContent);
        baselineResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var repo = _fixture.GetService<IReplicaRepository>();
        var beforeFailure = await repo.GetAsync(replicaId);
        beforeFailure.Should().NotBeNull();
        var baselineGeneration = beforeFailure!.Value.LastSyncGeneration;

        // Inject an edit whose apply deterministically fails, proving a failed upload does NOT
        // advance the replica generation. Use the per-layer edits form with a polygon-shaped ADD
        // against layer 0, whose schema is esriGeometryPoint: the shared applyEdits pipeline fails
        // it per-edit with code 3004 before WKB conversion, so the sync apply reports failure and
        // the handler returns the GeoServices 400 error envelope.
        //
        // Use the per-layer edits form here so the failure path specifically proves update errors do
        // not advance the replica generation; flat-form feature-array upload coverage lives with the
        // synchronizeReplica parser regressions.
        var invalidEditsJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = 0,
                adds = new[]
                {
                    new
                    {
                        attributes = new { name = "polygon-on-point-layer-upload" },
                        geometry = new
                        {
                            rings = new[]
                            {
                                new[]
                                {
                                    new[] { -157.85, 21.30 },
                                    new[] { -157.84, 21.30 },
                                    new[] { -157.84, 21.31 },
                                    new[] { -157.85, 21.31 },
                                    new[] { -157.85, 21.30 }
                                }
                            },
                            spatialReference = new { wkid = 4326 }
                        }
                    }
                }
            }
        });

        var failedUploadPayload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            edits = invalidEditsJson,
            f = "json"
        });

        using var failedUploadContent = new StringContent(failedUploadPayload, Encoding.UTF8, "application/json");
        var failedUploadResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            failedUploadContent);

        await failedUploadResponse.AssertGeoServicesErrorAsync(400);

        var afterFailure = await repo.GetAsync(replicaId);
        afterFailure.Should().NotBeNull();
        afterFailure!.Value.LastSyncGeneration.Should().Be(baselineGeneration);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task TryUpdateSyncState_StaleExpectedCursors_DoesNotClobberConcurrentSync()
    {
        var replicaId = await CreateReplicaAsync("SyncStateCasTest");
        var repo = _fixture.GetService<IReplicaRepository>();
        var original = (await repo.GetAsync(replicaId))!.Value;

        // First (winning) sync advances the cursors via compare-and-set on the original read.
        var winner = original with
        {
            LastSyncTime = DateTimeOffset.UtcNow,
            LastSyncGeneration = original.LastSyncGeneration + 5,
            UploadBaseGeneration = original.UploadBaseGeneration + 5
        };
        var winnerApplied = await repo.TryUpdateSyncStateAsync(
            winner, original.LastSyncGeneration, original.UploadBaseGeneration);
        winnerApplied.Should().BeTrue();

        // A concurrent sync that also read the original cursors must lose the compare-and-set
        // instead of regressing the winner's cursor (the last-write-wins hazard).
        var loser = original with
        {
            LastSyncTime = DateTimeOffset.UtcNow,
            LastSyncGeneration = original.LastSyncGeneration + 1
        };
        var loserApplied = await repo.TryUpdateSyncStateAsync(
            loser, original.LastSyncGeneration, original.UploadBaseGeneration);
        loserApplied.Should().BeFalse();

        var persisted = (await repo.GetAsync(replicaId))!.Value;
        persisted.LastSyncGeneration.Should().Be(winner.LastSyncGeneration);
        persisted.UploadBaseGeneration.Should().Be(winner.UploadBaseGeneration);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_GenerationIncrementsMonotonically()
    {
        var changeTracker = _fixture.GetService<IChangeTracker>();
        var gen1 = await changeTracker.GetCurrentGenerationAsync();

        // Create a replica (which does not advance generation itself, but the test infra may have prior data).
        // Only the side effect matters here, not the replica id.
        await CreateReplicaAsync("MonotonicTest");

        var gen2 = await changeTracker.GetCurrentGenerationAsync();
        gen2.Should().BeGreaterThanOrEqualTo(gen1, "generation should be monotonically non-decreasing");
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_BaselineReplicaLargerThanQueryRecordLimit_DeliversEveryFeature()
    {
        // A generation-0 extract over more rows than Limits:Query:MaxRecordCount must not be a permanent
        // 400 ("exceeds the configured per-layer ... limit"). Feature payloads are read in pages of that
        // cap, so the extract carries every row. The expected rows come back from SQL.
        var limitedFixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureWebHost(builder =>
        {
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Limits:Query:MaxRecordCount"] = "100",
                    ["Limits:Query:DefaultRecordCount"] = "100"
                });
            });
        });

        await limitedFixture.InitializeAsync();
        limitedFixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Sync"]);
        try
        {
            await limitedFixture.EnsureLargeTestDatasetAsync();
            var inserted = await InsertAdditionalFeaturesAsync(limitedFixture, 250);
            var replicaId = await CreateReplicaAsync(limitedFixture, "LargeReplica");
            var replicaStore = limitedFixture.GetService<IReplicaStore>();
            var replica = await replicaStore.GetAsync(replicaId);
            replica.Should().NotBeNull();

            await replicaStore.SetAsync(replica! with { LastSyncGeneration = 0 });
            var rewrittenReplica = await replicaStore.GetAsync(replicaId);
            rewrittenReplica.Should().NotBeNull();
            rewrittenReplica!.LastSyncGeneration.Should().Be(0);

            var extractPayload = JsonSerializer.Serialize(new
            {
                replicaID = replicaId,
                f = "json"
            });

            using var requestContent = new StringContent(extractPayload, Encoding.UTF8, "application/json");
            var response = await limitedFixture.Client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/extractChanges",
                requestContent);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            root.TryGetProperty("error", out _).Should().BeFalse(content);
            root.TryGetProperty("exceededTransferLimit", out _).Should().BeFalse(
                "the default Limits:Replica:MaxChangesPerLayer is far above this layer's size");

            var adds = root.GetProperty("edits").EnumerateArray().Should().ContainSingle().Subject
                .GetProperty("features").GetProperty("adds");
            adds.GetArrayLength().Should().BeGreaterThan(100, "the layer holds more rows than the query record cap");
            // The baseline also carries the large dataset's own rows (a different attribute schema); the
            // value oracle is the rows this test inserted, read back from SQL.
            var delivered = adds.EnumerateArray()
                .Where(feature => inserted.ContainsKey(feature.GetProperty("attributes").GetProperty("objectid").GetInt64()))
                .ToDictionary(
                feature => feature.GetProperty("attributes").GetProperty("objectid").GetInt64(),
                feature => (
                    Name: feature.GetProperty("attributes").GetProperty("Name").GetString(),
                    X: feature.GetProperty("geometry").GetProperty("x").GetDouble(),
                    Y: feature.GetProperty("geometry").GetProperty("y").GetDouble()));
            foreach (var (objectId, row) in inserted)
            {
                delivered.Should().ContainKey(objectId);
                delivered[objectId].Name.Should().Be(row.Name);
                delivered[objectId].X.Should().BeApproximately(row.X, 1e-9);
                delivered[objectId].Y.Should().BeApproximately(row.Y, 1e-9);
            }
        }
        finally
        {
            await limitedFixture.DisposeAsync();
        }
    }

    private async Task<string> CreateReplicaAsync(string name)
        => await CreateReplicaAsync(_fixture, name);

    private static async Task<string> CreateReplicaAsync(WebAppFixture fixture, string name)
    {
        var payload = JsonSerializer.Serialize(new
        {
            replicaName = name,
            layers = "0",
            syncModel = "perReplica",
            f = "json"
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            requestContent);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        return doc.RootElement.GetProperty("replicaID").GetString()!;
    }

    private static async Task<Dictionary<long, (string? Name, double X, double Y)>> InsertAdditionalFeaturesAsync(WebAppFixture fixture, int count)
    {
        fixture.CurrentSchema.Should().NotBeNullOrWhiteSpace();

        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT 0,
                   ST_SetSRID(ST_MakePoint(-157.9 + (n * 0.0001), 21.3 + (n * 0.0001)), 4326),
                   jsonb_build_object(
                       'Name', format('Replication Limit Test %s', n),
                       'Category', 'ReplicationLimit')
            FROM generate_series(1, @count) AS n
            RETURNING objectid, attributes->>'Name', ST_X(geometry), ST_Y(geometry);
            """;
        command.Parameters.AddWithValue("count", count);
        var rows = new Dictionary<long, (string? Name, double X, double Y)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows[reader.GetInt64(0)] = (reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetDouble(2), reader.GetDouble(3));
        }

        return rows;
    }
}
