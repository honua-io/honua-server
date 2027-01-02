// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed partial class FeatureServerReplicaSyncTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete", "Sync"]);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Update", "Delete", "Sync"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_EsriFeatureEnvelopeAndDeleteIds_RoundTripAllOperations(bool nested)
    {
        var updateId = await AddFeatureWithGeometryAsync("shape-original", -100, 40);
        var deleteId = await AddFeatureAsync("shape-deleted");
        var replicaId = await CreateReplicaAsync("EsriShape", "0");
        await SynchronizeDownloadAsync(replicaId);
        var adds = new[] { new { attributes = new { name = "shape-added" }, geometry = new { x = -101.25, y = 41.5 } } };
        var updates = new[] { new { attributes = new { objectid = updateId, name = "shape-updated" } } };
        var deletes = new[] { deleteId };
        var edits = nested
            ? JsonSerializer.Serialize(new[] { new { id = 0, features = new { adds, updates, deleteIds = deletes }, attachments = new { adds = Array.Empty<object>(), updates = Array.Empty<object>(), deleteIds = Array.Empty<long>() } } })
            : JsonSerializer.Serialize(new[] { new { id = 0, adds, updates, deleteIds = deletes } });
        var result = await SynchronizeUploadAsync(replicaId, edits);
        result.GetProperty("success").GetBoolean().Should().BeTrue();
        result.GetProperty("appliedAdds").GetInt32().Should().Be(1);
        result.GetProperty("appliedUpdates").GetInt32().Should().Be(1);
        result.GetProperty("appliedDeletes").GetInt32().Should().Be(1);

        using var query = await _fixture.Client.GetAsync(
            "/rest/services/test/FeatureServer/0/query?f=json&where=name%20LIKE%20%27shape-%25%27&outFields=*&returnGeometry=true&outSR=4326");
        query.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await query.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Should().HaveCount(2, "the deleted row must be absent and exactly one row must be added");
        var added = features.Single(feature => feature.GetProperty("attributes").GetProperty("name").GetString() == "shape-added");
        var updated = features.Single(feature => feature.GetProperty("attributes").GetProperty("name").GetString() == "shape-updated");
        added.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(-101.25);
        added.GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(41.5);
        updated.GetProperty("attributes").GetProperty("objectid").GetInt64().Should().Be(updateId);
        updated.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(-100);
        updated.GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(40);
    }

    [IntegrationTheory]
    [InlineData("extractChanges", "layerChanges", false)]
    [InlineData("synchronizeReplica", "edits", false)]
    [InlineData("synchronizeReplica", "edits", true)]
    [Operation(Operations.SynchronizeReplica, Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task UploadOnly_PreservesForeignChangesAcrossRepeatedUploads(string endpoint, string deltaProperty, bool echoUploadCursor)
    {
        var replicaId = await CreateReplicaAsync("RetainForeignEdits", "0");
        await SynchronizeDownloadAsync(replicaId);
        var foreignId = await AddFeatureWithGeometryAsync("colleague-change", -100, 40);
        long uploadCursor = 0;
        for (var index = 0; index < 2; index++)
        {
            var edits = JsonSerializer.Serialize(new[]
            {
                new { id = 0, features = new { adds = new[] { new { attributes = new { name = "own-upload-" + index } } } } }
            });
            var upload = await SynchronizeUploadAsync(replicaId, edits);
            upload.GetProperty("appliedAdds").GetInt32().Should().Be(1);
            uploadCursor = upload.GetProperty("serverGen").GetInt64();
        }
        var parameters = new Dictionary<string, string>
        {
            ["replicaID"] = replicaId,
            ["syncDirection"] = "download",
            ["f"] = "json"
        };
        if (echoUploadCursor)
        {
            parameters["replicaServerGen"] = uploadCursor.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        using var content = new FormUrlEncodedContent(parameters);
        using var response = await _fixture.Client.PostAsync($"/rest/services/test/FeatureServer/{endpoint}", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var layer = document.RootElement.GetProperty(deltaProperty).EnumerateArray().Single(item => item.GetProperty("id").GetInt32() == 0);
        layer.GetProperty("adds").GetInt32().Should().Be(1, "the colleague's change must survive both uploads and own additions must be excluded");
        layer.GetProperty("updates").GetInt32().Should().Be(0);
        layer.GetProperty("deletes").GetInt32().Should().Be(0);
        var feature = layer.GetProperty("addFeatures").EnumerateArray().Single();
        feature.GetProperty("attributes").GetProperty("objectid").GetInt64().Should().Be(foreignId);
        feature.GetProperty("attributes").GetProperty("name").GetString().Should().Be("colleague-change");
        feature.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(-100);
        feature.GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(40);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_MultiLayerUpload_AppliesPerLayerEdits()
    {
        var replicaId = await CreateReplicaAsync("MultiLayerUpload", "0,1");

        // Per-layer edits payload: one add on layer 0, one add on layer 1.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new { id = 0, adds = new[] { new { attributes = new { name = "layer0-add" } } } },
            new { id = 1, adds = new[] { new { attributes = new { name = "layer1-add" } } } }
        });

        var root = await SynchronizeUploadAsync(replicaId, edits);

        root.GetProperty("success").GetBoolean().Should().BeTrue();
        root.GetProperty("appliedAdds").GetInt32().Should().Be(2);
        root.GetProperty("appliedUpdates").GetInt32().Should().Be(0);
        root.GetProperty("appliedDeletes").GetInt32().Should().Be(0);
        // No prior server edits to these new features: no conflicts (the property is omitted when null).
        HasNoConflicts(root).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_FlatFormUpload_AppliesEdits()
    {
        var replicaId = await CreateReplicaAsync("FlatFormUpload", "0");
        var featureName = $"flat_form_sync_add_{Guid.NewGuid():N}";

        var edits = JsonSerializer.Serialize(new object[]
        {
            new { attributes = new { name = featureName } }
        });

        var root = await SynchronizeUploadAsync(replicaId, edits);

        root.GetProperty("success").GetBoolean().Should().BeTrue();
        root.GetProperty("appliedAdds").GetInt32().Should().Be(1);
        root.GetProperty("appliedUpdates").GetInt32().Should().Be(0);
        root.GetProperty("appliedDeletes").GetInt32().Should().Be(0);

        var matches = await CountFeaturesByNameAsync(featureName);
        matches.Should().Be(1, "legacy flat-form feature arrays must apply through the shared edit pipeline");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_FlatFormFailingEdit_ReturnsErrorEnvelope()
    {
        var featureCountBefore = await CountAllFeaturesAsync();
        var replicaId = await CreateReplicaAsync("FlatFormInvalidGeometry", "0");

        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                attributes = new { name = $"flat_form_invalid_{Guid.NewGuid():N}" },
                geometry = new { x = -157.85 }
            }
        });
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            edits,
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);

        await response.AssertGeoServicesErrorAsync(400);

        var featureCountAfter = await CountAllFeaturesAsync();
        featureCountAfter.Should().Be(featureCountBefore, "a failing flat-form upload must not be silently treated as a no-op");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_MisspelledSyncDirection_ReturnsBadRequestWithoutApplyingEdits()
    {
        var featureCountBefore = await CountAllFeaturesAsync();
        var replicaId = await CreateReplicaAsync("MisspelledSyncDirection", "0");

        var edits = JsonSerializer.Serialize(new object[]
        {
            new { id = 0, adds = new[] { new { attributes = new { name = $"typo_direction_{Guid.NewGuid():N}" } } } },
        });
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "downlaod",
            edits,
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);

        await response.AssertGeoServicesErrorAsync(400);
        var featureCountAfter = await CountAllFeaturesAsync();
        featureCountAfter.Should().Be(featureCountBefore, "an unknown syncDirection must not be applied as an upload");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_DuplicateLayerEntries_ReturnsBadRequest()
    {
        // Each per-layer entry becomes its own upload batch whose edit slots restart at zero, and
        // conflicts are keyed by (layerId, slot) when the client-state envelope is attached. A repeated
        // layer id collides two entries' slots, so both conflicts would be attached to the later
        // payload and a resolution could write the wrong client state.
        var replicaId = await CreateReplicaAsync("DuplicateLayerEntries", "0");

        var edits = JsonSerializer.Serialize(new object[]
        {
            new { id = 0, adds = new[] { new { attributes = new { name = "dup-a" } } } },
            new { id = 0, adds = new[] { new { attributes = new { name = "dup-b" } } } },
        });
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            edits,
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_UploadThenExtract_ExcludesOwnEdits()
    {
        var replicaId = await CreateReplicaAsync("RoundTrip", "0");

        // Establish a download baseline so the replica's cursor is at the current generation.
        await SynchronizeDownloadAsync(replicaId);

        // Upload an add through the replica.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new { id = 0, adds = new[] { new { attributes = new { name = "roundtrip-add" } } } }
        });
        var uploadRoot = await SynchronizeUploadAsync(replicaId, edits);
        uploadRoot.GetProperty("appliedAdds").GetInt32().Should().Be(1);

        // A subsequent extractChanges (download delta) must not return the client's own just-applied
        // edit, because its durable upload origin identifies it as already known to this replica.
        var extractPayload = JsonSerializer.Serialize(new { replicaID = replicaId, f = "json" });
        using var extractContent = new StringContent(extractPayload, Encoding.UTF8, "application/json");
        var extractResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/extractChanges",
            extractContent);
        extractResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var extractDoc = JsonDocument.Parse(await extractResponse.Content.ReadAsStringAsync());
        var layerChanges = extractDoc.RootElement.GetProperty("layerChanges");

        // The loop below asserted nothing when layerChanges was empty, so a response that
        // reported no layers at all passed as "excluded its own edits". Require the replica's
        // layer to be present before asserting its counts.
        layerChanges.GetArrayLength().Should().BeGreaterThan(0,
            "extractChanges must report the replica's layers for the exclusion assertions to bite");
        layerChanges.EnumerateArray()
            .Select(layer => layer.GetProperty("id").GetInt32())
            .Should().Contain(WebAppFixture.TestLayerId);

        foreach (var layer in layerChanges.EnumerateArray())
        {
            layer.GetProperty("adds").GetInt32().Should().Be(0, "the replica must not receive its own just-applied edits back");
            layer.GetProperty("updates").GetInt32().Should().Be(0);
            layer.GetProperty("deletes").GetInt32().Should().Be(0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_ConcurrentServerEdit_RecordsConflictAndAppliesLastWriteWins()
    {
        // Seed a feature the client and server will both edit.
        var objectId = await AddFeatureAsync("conflict-base");

        // Create the replica AFTER the seed and establish a base cursor at the current generation.
        var replicaId = await CreateReplicaAsync("ConflictTest", "0");
        await SynchronizeDownloadAsync(replicaId);

        // Server-side concurrent edit to the same feature (advances the change log past the base).
        await UpdateFeatureAsync(objectId, "server-wins-attempt");

        // Client uploads a conflicting update to the same feature.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = "client-wins" } }
                }
            }
        });
        var root = await SynchronizeUploadAsync(replicaId, edits);

        root.GetProperty("success").GetBoolean().Should().BeTrue();

        // A conflict is reported and, under the default last-write-wins strategy, still applied.
        root.TryGetProperty("conflicts", out var conflicts).Should().BeTrue();
        conflicts.ValueKind.Should().Be(JsonValueKind.Array);
        conflicts.GetArrayLength().Should().Be(1);
        var conflict = conflicts[0];
        conflict.GetProperty("layerId").GetInt32().Should().Be(0);
        conflict.GetProperty("objectId").GetInt64().Should().Be(objectId);
        conflict.GetProperty("applied").GetBoolean().Should().BeTrue();

        // A durable conflict record was written (conflict review supported on Postgres).
        var conflictId = conflict.GetProperty("conflictId").GetString();
        conflictId.Should().NotBeNullOrWhiteSpace();
        var conflictRepo = _fixture.GetService<IReplicaConflictRepository>();
        var record = await conflictRepo.GetAsync(conflictId!);
        record.Should().NotBeNull();
        var recordValue = record!.Value;
        recordValue.ReplicaId.Should().Be(replicaId);
        recordValue.ObjectId.Should().Be(objectId);
        recordValue.Status.Should().Be(ReplicaConflictStatus.Pending);

        // The record now carries the client (uploaded) and pre-apply server state snapshots,
        // so the conflict-review detail API can compute the field-level comparison. The server snapshot
        // must be the pre-conflict value, not the just-applied client value (last-write-wins).
        recordValue.ClientStateJson.Should().NotBeNullOrWhiteSpace();
        recordValue.ServerStateJson.Should().NotBeNullOrWhiteSpace();
        using (var clientState = JsonDocument.Parse(recordValue.ClientStateJson!))
        using (var serverState = JsonDocument.Parse(recordValue.ServerStateJson!))
        {
            clientState.RootElement.GetProperty("attributes").GetProperty("name").GetString()
                .Should().Be("client-wins");
            serverState.RootElement.GetProperty("attributes").GetProperty("name").GetString()
                .Should().Be("server-wins-attempt");
        }

        // Last-write-wins: the client's value is the committed server state.
        var serverName = await ReadFeatureNameAsync(objectId);
        serverName.Should().Be("client-wins");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_ManualReviewConflictHandling_WithholdsConflictingEdit()
    {
        // conflictHandling=manualReview is the Honua extension that makes the manual-review branch
        // reachable: the conflicting client edit is NOT committed, and the durable
        // record is the only carrier of the client intent until an operator resolves it.
        var objectId = await AddFeatureAsync("manual-review-base");
        var replicaId = await CreateReplicaAsync("ManualReviewConflictTest", "0");
        await SynchronizeDownloadAsync(replicaId);

        await UpdateFeatureAsync(objectId, "server-value");

        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = "client-value" } }
                }
            }
        });

        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            conflictHandling = "manualReview",
            edits,
            f = "json"
        });
        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            requestContent);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();
        root.GetProperty("appliedUpdates").GetInt32().Should().Be(0, "the conflicting edit is withheld for review");

        var conflicts = root.GetProperty("conflicts");
        conflicts.GetArrayLength().Should().Be(1);
        var conflict = conflicts[0];
        conflict.GetProperty("applied").GetBoolean().Should().BeFalse();

        var conflictId = conflict.GetProperty("conflictId").GetString();
        var conflictRepo = _fixture.GetService<IReplicaConflictRepository>();
        var record = await conflictRepo.GetAsync(conflictId!);
        record.Should().NotBeNull();
        record!.Value.ClientEditApplied.Should().BeFalse(
            "the durable record must carry whether the client edit landed so resolution can be planned honestly");

        var serverName = await ReadFeatureNameAsync(objectId);
        serverName.Should().Be("server-value", "manual review must not overwrite the concurrent server edit");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_UnknownConflictHandling_ReturnsBadRequest()
    {
        var replicaId = await CreateReplicaAsync("BadConflictHandlingTest", "0");

        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            conflictHandling = "serverAlwaysWins",
            edits = "[]",
            f = "json"
        });
        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            requestContent);

        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_ConcurrentServerEdit_RecordsClientEditAsApplied()
    {
        var objectId = await AddFeatureAsync("lww-applied-base");
        var replicaId = await CreateReplicaAsync("LastWriteWinsAppliedTest", "0");
        await SynchronizeDownloadAsync(replicaId);

        await UpdateFeatureAsync(objectId, "server-value");

        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = "client-value" } }
                }
            }
        });
        var root = await SynchronizeUploadAsync(replicaId, edits);

        var conflictId = root.GetProperty("conflicts")[0].GetProperty("conflictId").GetString();
        var conflictRepo = _fixture.GetService<IReplicaConflictRepository>();
        var record = await conflictRepo.GetAsync(conflictId!);
        record!.Value.ClientEditApplied.Should().BeTrue(
            "under the default last-write-wins mode the conflicting client edit is committed, and the record must say so");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_GeometryOnlyConflict_ClassifiesAsGeometry()
    {
        // Seed a feature with geometry that both client and server will edit.
        var objectId = await AddFeatureWithGeometryAsync("geo-base", 1.0, 2.0);

        var replicaId = await CreateReplicaAsync("GeometryConflictTest", "0");
        await SynchronizeDownloadAsync(replicaId);

        // Server-side concurrent edit changes ONLY the geometry; the attribute is left unchanged.
        await UpdateFeatureGeometryAsync(objectId, "geo-base", 5.0, 6.0);

        // Client uploads the same attribute value but a different geometry → geometry-only divergence.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new
                    {
                        attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = "geo-base" },
                        geometry = new { x = 9.0, y = 9.0 }
                    }
                }
            }
        });
        var root = await SynchronizeUploadAsync(replicaId, edits);

        root.GetProperty("success").GetBoolean().Should().BeTrue();
        root.TryGetProperty("conflicts", out var conflicts).Should().BeTrue();
        conflicts.GetArrayLength().Should().Be(1);
        var conflict = conflicts[0];

        // The transient synchronize response reflects the refined geometry classification.
        conflict.GetProperty("conflictType").GetInt32().Should().Be((int)ReplicaConflictType.Geometry);

        // The durable conflict record is also refined to a geometry conflict.
        var conflictId = conflict.GetProperty("conflictId").GetString();
        conflictId.Should().NotBeNullOrWhiteSpace();
        var conflictRepo = _fixture.GetService<IReplicaConflictRepository>();
        var record = await conflictRepo.GetAsync(conflictId!);
        record.Should().NotBeNull();
        var recordValue = record!.Value;
        recordValue.ConflictType.Should().Be(ReplicaConflictType.Geometry);

        // Both captured states carry geometry so the review API can render the comparison.
        using var clientState = JsonDocument.Parse(recordValue.ClientStateJson!);
        using var serverState = JsonDocument.Parse(recordValue.ServerStateJson!);
        clientState.RootElement.TryGetProperty("geometry", out _).Should().BeTrue();
        serverState.RootElement.TryGetProperty("geometry", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_AttributeConflict_RemainsClassifiedAsAttribute()
    {
        // Regression guard: when the attribute changes (not only geometry) the conflict stays Attribute.
        var objectId = await AddFeatureWithGeometryAsync("attr-base", 1.0, 2.0);

        var replicaId = await CreateReplicaAsync("AttributeConflictTest", "0");
        await SynchronizeDownloadAsync(replicaId);

        await UpdateFeatureGeometryAsync(objectId, "server-name", 5.0, 6.0);

        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new
                    {
                        attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = "client-name" },
                        geometry = new { x = 9.0, y = 9.0 }
                    }
                }
            }
        });
        var root = await SynchronizeUploadAsync(replicaId, edits);

        var conflict = root.GetProperty("conflicts")[0];
        conflict.GetProperty("conflictType").GetInt32().Should().Be((int)ReplicaConflictType.Attribute);

        var conflictRepo = _fixture.GetService<IReplicaConflictRepository>();
        var record = await conflictRepo.GetAsync(conflict.GetProperty("conflictId").GetString()!);
        record!.Value.ConflictType.Should().Be(ReplicaConflictType.Attribute);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_NoConcurrentServerEdit_AppliesWithoutConflict()
    {
        var objectId = await AddFeatureAsync("no-conflict-base");
        var replicaId = await CreateReplicaAsync("NoConflictTest", "0");
        await SynchronizeDownloadAsync(replicaId);

        // No server-side edit between base and upload: the client's update is conflict-free.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = "client-only" } }
                }
            }
        });
        var root = await SynchronizeUploadAsync(replicaId, edits);

        root.GetProperty("success").GetBoolean().Should().BeTrue();
        root.GetProperty("appliedUpdates").GetInt32().Should().Be(1);
        HasNoConflicts(root).Should().BeTrue();

        var serverName = await ReadFeatureNameAsync(objectId);
        serverName.Should().Be("client-only");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_Download_DeliversPostReplicaChangesAndAdvancesServerGen()
    {
        // createReplica at generation N, add a feature server-side, then synchronizeReplica(download)
        // must deliver the added feature (in edits) and advance serverGen past N. A download that
        // returns success with no edits and echoes the client serverGen never delivers the post-replica
        // feature.
        var createRoot = await CreateReplicaWithResponseAsync("DownloadDelivery", "0");
        var replicaId = createRoot.GetProperty("replicaID").GetString()!;
        var baseServerGen = createRoot.GetProperty("serverGen").GetInt64();

        // Server-side edit committed AFTER the replica was created.
        var objectId = await AddFeatureAsync("post-replica-add");

        // Download sync echoing the replica's serverGen (replicaServerGen=N), exactly as a client that has
        // only the createReplica generation would send.
        var downloadRoot = await SynchronizeDownloadWithResponseAsync(replicaId, baseServerGen);

        downloadRoot.GetProperty("success").GetBoolean().Should().BeTrue();
        downloadRoot.GetProperty("syncDirection").GetString().Should().Be("download");

        // serverGen must advance past the client's generation so the cursor moves forward.
        var newServerGen = downloadRoot.GetProperty("serverGen").GetInt64();
        newServerGen.Should().BeGreaterThan(baseServerGen, "the download must advance the replica's serverGen past the post-replica edit");

        // The post-replica feature must be delivered in the edits payload as an add on layer 0.
        downloadRoot.TryGetProperty("edits", out var edits).Should().BeTrue("download syncs must carry an edits delta");
        edits.ValueKind.Should().Be(JsonValueKind.Array);
        var layer0 = edits.EnumerateArray().Single(layer => layer.GetProperty("id").GetInt32() == 0);
        layer0.GetProperty("adds").GetInt32().Should().Be(1);
        layer0.GetProperty("addFeatures")
            .EnumerateArray()
            .Should()
            .Contain(feature =>
                feature.GetProperty("attributes").GetProperty("objectid").GetInt64() == objectId);

        // A subsequent download from the advanced cursor must be empty (the feature is delivered exactly once).
        var secondDownload = await SynchronizeDownloadWithResponseAsync(replicaId, newServerGen);
        secondDownload.GetProperty("serverGen").GetInt64().Should().Be(newServerGen);
        if (secondDownload.TryGetProperty("edits", out var secondEdits) && secondEdits.ValueKind == JsonValueKind.Array)
        {
            foreach (var layer in secondEdits.EnumerateArray())
            {
                layer.GetProperty("adds").GetInt32().Should().Be(0, "an already-delivered change must not be sent again");
                layer.GetProperty("updates").GetInt32().Should().Be(0);
                layer.GetProperty("deletes").GetInt32().Should().Be(0);
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_Bidirectional_AppliesUploadAndDeliversServerDelta()
    {
        // Conformance: a bidirectional sync uploads the client's edits AND returns the
        // server-to-client delta in one call, excluding the client's own just-applied edits.
        var createRoot = await CreateReplicaWithResponseAsync("BidirectionalSync", "0");
        var replicaId = createRoot.GetProperty("replicaID").GetString()!;
        var baseServerGen = createRoot.GetProperty("serverGen").GetInt64();

        // A server-side feature committed after the replica was created — the download half must deliver it.
        var serverObjectId = await AddFeatureAsync("server-side-bidi");

        // Client uploads its own add in the same bidirectional call.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new { id = 0, adds = new[] { new { attributes = new { name = "client-side-bidi" } } } }
        });
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "bidirectional",
            replicaServerGen = baseServerGen,
            edits,
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        root.GetProperty("success").GetBoolean().Should().BeTrue();
        root.GetProperty("syncDirection").GetString().Should().Be("bidirectional");

        // Upload half applied the client's add.
        root.GetProperty("appliedAdds").GetInt32().Should().Be(1);

        // Download half delivered the server-side feature but not the client's own just-applied add.
        root.TryGetProperty("edits", out var deltaEdits).Should().BeTrue("a bidirectional sync must carry the download delta");
        var layer0 = deltaEdits.EnumerateArray().Single(layer => layer.GetProperty("id").GetInt32() == 0);
        var deliveredObjectIds = layer0.TryGetProperty("addFeatures", out var addFeatures) && addFeatures.ValueKind == JsonValueKind.Array
            ? addFeatures.EnumerateArray().Select(f => f.GetProperty("attributes").GetProperty("objectid").GetInt64()).ToList()
            : new List<long>();
        deliveredObjectIds.Should().Contain(serverObjectId, "the server-side change must be delivered to the replica");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_RollbackOnFailure_AbortsUploadLeavingStateUnchanged()
    {
        // Conformance: with rollbackOnFailure=true, a layer batch that contains a failing edit
        // is applied atomically — the whole batch rolls back, leaving the layer's server state unchanged.
        var replicaId = await CreateReplicaAsync("RollbackOnFailure", "0");
        await SynchronizeDownloadAsync(replicaId);

        // One valid add plus one update targeting an object id that does not exist (which fails). Under
        // rollbackOnFailure the valid add must NOT be persisted.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                adds = new[] { new { attributes = new { name = "rollback-should-not-persist" } } },
                updates = new[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = 999_999_999L, ["name"] = "missing" } }
                }
            }
        });
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            rollbackOnFailure = true,
            edits,
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);

        // The sync is rejected because an edit failed and the batch rolled back.
        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // State unchanged: the valid add was rolled back and never persisted.
        var matches = await CountFeaturesByNameAsync("rollback-should-not-persist");
        matches.Should().Be(0, "rollbackOnFailure must discard the entire layer batch when any edit fails");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task ServiceMetadata_SyncEnabled_AdvertisesSyncCapabilities()
    {
        // Conformance: a sync-enabled service advertises its sync capabilities (supported sync
        // directions, sync models, rollbackOnFailure, and supportedSyncDataOptions) so GSR clients can
        // discover the offline replica behavior before attempting createReplica / synchronizeReplica.
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        // syncCapabilities is present exactly when the service is sync-enabled, and stays consistent
        // with the capability flags the sync surface actually honors.
        if (root.GetProperty("syncEnabled").GetBoolean())
        {
            root.TryGetProperty("syncCapabilities", out var syncCapabilities).Should().BeTrue();
            syncCapabilities.GetProperty("supportsRollbackOnFailure").GetBoolean().Should().BeTrue();
            syncCapabilities.GetProperty("supportsSyncDirectionControl").GetBoolean().Should().BeTrue();
            syncCapabilities.GetProperty("supportsPerReplicaSync").GetBoolean().Should().BeTrue();
            syncCapabilities.GetProperty("supportedSyncDataOptions").GetInt32().Should().BeGreaterThan(0);
        }
        else
        {
            root.TryGetProperty("syncCapabilities", out _).Should().BeFalse(
                "syncCapabilities must be omitted when the service is not sync-enabled");
        }
    }

    [IntegrationTest]
    [Operation(Operations.ListReplicas)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/replicas")]
    public async Task Replicas_AfterCreateAndUnregister_ReflectsLiveRegistryImmediately()
    {
        // /replicas must reflect createReplica / unRegisterReplica immediately (served
        // from the live registry), not lag behind a cached snapshot.
        var replicaId = await CreateReplicaAsync("LiveRegistryReplica", "0");

        // Immediately after createReplica the new replica must be visible.
        var afterCreate = await ListReplicaIdsAsync();
        afterCreate.Should().Contain(replicaId, "a just-created replica must appear in /replicas without lag");

        // Immediately after unRegisterReplica the replica must be gone.
        await UnregisterReplicaAsync(replicaId);
        var afterUnregister = await ListReplicaIdsAsync();
        afterUnregister.Should().NotContain(replicaId, "an unregistered replica must disappear from /replicas without lag");
    }

    private static bool HasNoConflicts(JsonElement root)
        => !root.TryGetProperty("conflicts", out var conflicts)
           || conflicts.ValueKind == JsonValueKind.Null
           || conflicts.GetArrayLength() == 0;

    private async Task<JsonElement> CreateReplicaWithResponseAsync(string name, string layers)
    {
        var payload = JsonSerializer.Serialize(new
        {
            replicaName = name,
            layers,
            syncModel = "perReplica",
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return JsonElement.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> SynchronizeDownloadWithResponseAsync(string replicaId, long replicaServerGen)
    {
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "download",
            replicaServerGen,
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return JsonElement.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task UnregisterReplicaAsync(string replicaId)
    {
        var payload = JsonSerializer.Serialize(new { replicaID = replicaId, f = "json" });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/unRegisterReplica",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<List<string>> ListReplicaIdsAsync()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/replicas?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement
            .EnumerateArray()
            .Select(replica => replica.GetProperty("replicaID").GetString()!)
            .ToList();
    }

    private async Task<string> CreateReplicaAsync(string name, string layers, string syncModel = "perReplica")
    {
        var payload = JsonSerializer.Serialize(new
        {
            replicaName = name,
            layers,
            syncModel,
            f = "json"
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var doc = JsonDocument.Parse(body);
        doc.RootElement.TryGetProperty("replicaID", out var replicaId).Should().BeTrue(body);
        return replicaId.GetString()!;
    }

    private async Task SynchronizeDownloadAsync(string replicaId)
    {
        var payload = JsonSerializer.Serialize(new { replicaID = replicaId, syncDirection = "download", f = "json" });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<JsonElement> SynchronizeUploadAsync(string replicaId, string editsJson)
    {
        using var response = await PostUploadAsync(replicaId, editsJson);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse("upload must succeed: {0}", content);
        return document.RootElement.Clone();
    }

    private async Task<HttpResponseMessage> PostUploadAsync(string replicaId, string editsJson)
    {
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            edits = editsJson,
            f = "json"
        });
        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        return await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            requestContent);
    }

    private async Task<long> AddFeatureAsync(string name)
    {
        var payload = JsonSerializer.Serialize(new
        {
            adds = new[] { new { attributes = new { name } } },
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/applyEdits",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var addResults = doc.RootElement.GetProperty("addResults");
        addResults.GetArrayLength().Should().Be(1);
        addResults[0].GetProperty("success").GetBoolean().Should().BeTrue();
        return addResults[0].GetProperty("objectId").GetInt64();
    }

    private async Task<long> AddFeatureWithGeometryAsync(string name, double x, double y)
    {
        var payload = JsonSerializer.Serialize(new
        {
            adds = new[] { new { attributes = new { name }, geometry = new { x, y } } },
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/applyEdits",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var addResults = doc.RootElement.GetProperty("addResults");
        addResults.GetArrayLength().Should().Be(1);
        addResults[0].GetProperty("success").GetBoolean().Should().BeTrue();
        return addResults[0].GetProperty("objectId").GetInt64();
    }

    private async Task UpdateFeatureGeometryAsync(long objectId, string name, double x, double y)
    {
        var payload = JsonSerializer.Serialize(new
        {
            updates = new[]
            {
                new
                {
                    attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = name },
                    geometry = new { x, y }
                }
            },
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/applyEdits",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeTrue();
    }

    private async Task UpdateFeatureAsync(long objectId, string name)
    {
        var payload = JsonSerializer.Serialize(new
        {
            updates = new[]
            {
                new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = name } }
            },
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/applyEdits",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeTrue();
    }

    private async Task<int> CountFeaturesByNameAsync(string name)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?where=name='{name}'&returnGeometry=false&f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("features").GetArrayLength();
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_AllEmptyPerLayerPayload_DoesNotInsertPhantomFeatures()
    {
        // Per-layer empty adds, updates, and deletes arrays are a valid no-op
        // acknowledgment: return success without inserting features.
        var featureCountBefore = await CountAllFeaturesAsync();

        var replicaId = await CreateReplicaAsync("EmptyPerLayerNoop", "0");

        // All-empty per-layer payload — every array is empty, valid no-op sync.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new { id = 0, adds = Array.Empty<object>(), updates = Array.Empty<object>(), deletes = Array.Empty<long>() }
        });
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            edits,
            f = "json"
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();

        // No phantom inserts: feature count must be unchanged.
        var featureCountAfter = await CountAllFeaturesAsync();
        featureCountAfter.Should().Be(featureCountBefore, "a no-op per-layer sync must not insert any phantom features");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_Bidirectional_ConcurrentOtherClientEdit_IsDelivered()
    {
        // Bidirectional download must deliver the full window
        // (downloadSinceGen, uploadServerGen], including other clients’ edits.
        var createRoot = await CreateReplicaWithResponseAsync("BidirectionalConcurrent", "0");
        var replicaId = createRoot.GetProperty("replicaID").GetString()!;
        var baseServerGen = createRoot.GetProperty("serverGen").GetInt64();

        // Server-side feature committed BEFORE the client's upload window starts. Only the
        // side effect (a committed feature prior to the window) matters here, not its id.
        await AddFeatureAsync("prior-server-edit");

        // Establish a baseline download so the replica cursor is at the current generation.
        await SynchronizeDownloadWithResponseAsync(replicaId, baseServerGen);

        // Simulate another client’s in-window edit before the bidirectional upload.
        var concurrentObjectId = await AddFeatureAsync("concurrent-other-client");

        // Client uploads its own add in a bidirectional call.
        var edits = JsonSerializer.Serialize(new object[]
        {
            new { id = 0, adds = new[] { new { attributes = new { name = "client-bidi-concurrent" } } } }
        });
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "bidirectional",
            edits,
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();

        // The concurrent other-client edit must appear in the download delta.
        root.TryGetProperty("edits", out var deltaEdits).Should().BeTrue();
        var layer0 = deltaEdits.EnumerateArray().Single(l => l.GetProperty("id").GetInt32() == 0);
        var deliveredIds = layer0.TryGetProperty("addFeatures", out var addFeatures) && addFeatures.ValueKind == JsonValueKind.Array
            ? addFeatures.EnumerateArray().Select(f => f.GetProperty("attributes").GetProperty("objectid").GetInt64()).ToList()
            : new List<long>();

        deliveredIds.Should().Contain(concurrentObjectId,
            "the concurrent other-client edit committed during the upload window must be delivered in the bidirectional delta");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_BidirectionalReturnIdsForAdds_MapsServerIdsWithoutEchoingOwnAdds()
    {
        // A bidirectional sync must hand the client the server-assigned ids of its uploaded adds
        // (GSR returnIdsForAdds -> addResults) and must not echo those adds back in the download half,
        // otherwise the client cannot map its local rows and creates duplicates.
        var createRoot = await CreateReplicaWithResponseAsync("BidirectionalReturnIds", "0");
        var replicaId = createRoot.GetProperty("replicaID").GetString()!;
        await SynchronizeDownloadWithResponseAsync(replicaId, createRoot.GetProperty("serverGen").GetInt64());
        var foreignId = await AddFeatureWithGeometryAsync("ids-foreign", -99.5, 39.25);

        // Without the flag the upload response carries no add results.
        var plainUpload = await SynchronizeUploadAsync(replicaId, JsonSerializer.Serialize(new[]
        {
            new { id = 0, features = new { adds = new[] { new { attributes = new { name = "ids-plain" } } } } }
        }));
        plainUpload.TryGetProperty("editResults", out _).Should().BeFalse("returnIdsForAdds defaults to false");

        var clientAdds = new[]
        {
            (Name: "ids-mine-a", X: -101.125, Y: 41.5),
            (Name: "ids-mine-b", X: -102.75, Y: 42.25)
        };
        var edits = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = 0,
                features = new
                {
                    adds = clientAdds.Select(add => new { attributes = new { name = add.Name }, geometry = new { x = add.X, y = add.Y } }).ToArray()
                }
            }
        });
        var payload = JsonSerializer.Serialize(new
        {
            replicaID = replicaId,
            syncDirection = "bidirectional",
            returnIdsForAdds = true,
            edits,
            f = "json"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        root.GetProperty("appliedAdds").GetInt32().Should().Be(2, body);

        var layerResults = root.GetProperty("editResults").EnumerateArray().ToArray();
        layerResults.Should().ContainSingle(body);
        layerResults[0].GetProperty("id").GetInt32().Should().Be(0);
        var addResults = layerResults[0].GetProperty("addResults").EnumerateArray().ToArray();
        addResults.Should().HaveCount(clientAdds.Length, "addResults are index-aligned with the uploaded adds");

        var returnedIds = new List<long>();
        for (var index = 0; index < clientAdds.Length; index++)
        {
            addResults[index].GetProperty("success").GetBoolean().Should().BeTrue();
            var returnedId = addResults[index].GetProperty("objectId").GetInt64();
            returnedIds.Add(returnedId);

            // Independent oracle: the stored row found by its unique name must be the returned id,
            // carrying the uploaded attribute and ordinates.
            using var query = await _fixture.Client.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
                $"?f=json&where=name%3D%27{clientAdds[index].Name}%27&outFields=*&returnGeometry=true&outSR=4326");
            query.StatusCode.Should().Be(HttpStatusCode.OK);
            using var queryDoc = JsonDocument.Parse(await query.Content.ReadAsStringAsync());
            var stored = queryDoc.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
            stored.GetProperty("attributes").GetProperty("objectid").GetInt64().Should().Be(returnedId);
            stored.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(clientAdds[index].X);
            stored.GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(clientAdds[index].Y);
        }
        returnedIds.Should().OnlyHaveUniqueItems();

        var delta = root.GetProperty("edits").EnumerateArray().Single(layer => layer.GetProperty("id").GetInt32() == 0);
        var deliveredIds = delta.GetProperty("addFeatures").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").GetProperty("objectid").GetInt64())
            .ToList();
        deliveredIds.Should().Equal([foreignId], "only the other client's add is new to this replica; its own uploads must not be echoed");

        // The acknowledged cursor must not re-deliver the replica's own adds on the next download either.
        var followUp = await SynchronizeDownloadWithResponseAsync(replicaId, root.GetProperty("serverGen").GetInt64());
        var followUpLayer = followUp.GetProperty("edits").EnumerateArray().Single(layer => layer.GetProperty("id").GetInt32() == 0);
        followUpLayer.GetProperty("adds").GetInt32().Should().Be(0);
    }

    [IntegrationTheory]
    [InlineData("upload")]
    [InlineData("bidirectional")]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_RetriedIdenticalUpload_ReplaysWithoutReapplyingAdds(string syncDirection)
    {
        // A client whose first response was lost re-sends the identical upload, with no key.
        // The retry must return the original outcome and leave exactly one row, counted by a query.
        var createRoot = await CreateReplicaWithResponseAsync($"RetriedUpload-{syncDirection}", "0");
        var replicaId = createRoot.GetProperty("replicaID").GetString()!;
        var name = $"retry-dup-{syncDirection}";
        var payload = new
        {
            replicaID = replicaId,
            syncDirection,
            replicaServerGen = createRoot.GetProperty("serverGen").GetInt64(),
            returnIdsForAdds = true,
            edits = AddEdits(name),
            f = "json"
        };

        var first = await PostSynchronizeReplicaAsync(payload);
        // Another client edits between the lost response and the retry, so a bidirectional retry's
        // download half must be assembled fresh rather than replayed.
        var foreignId = await AddFeatureAsync($"retry-foreign-{syncDirection}");
        var retry = await PostSynchronizeReplicaAsync(payload);

        first.TryGetProperty("error", out _).Should().BeFalse(first.ToString());
        retry.TryGetProperty("error", out _).Should().BeFalse(retry.ToString());
        var createdId = SingleAddedObjectId(first);
        first.GetProperty("appliedAdds").GetInt32().Should().Be(1);
        retry.GetProperty("appliedAdds").GetInt32().Should().Be(1, "the retry reports the original outcome");
        SingleAddedObjectId(retry).Should().Be(createdId, "the retry must hand back the row the first attempt created");
        (await QueryObjectIdsByNameAsync(name)).Should().Equal([createdId], "the retried upload must not insert the add again");

        if (syncDirection == "bidirectional")
        {
            var delivered = retry.GetProperty("edits").EnumerateArray()
                .Single(layer => layer.GetProperty("id").GetInt32() == 0)
                .GetProperty("addFeatures").EnumerateArray()
                .Select(feature => feature.GetProperty("attributes").GetProperty("objectid").GetInt64());
            delivered.Should().Equal([foreignId],
                "the retry delivers the other client's add and never echoes the replica's own replayed add");

            // The replay acknowledged the generation of the delta it delivered, so the next download must
            // not hand the other client's add over a second time.
            var followUp = await SynchronizeDownloadWithResponseAsync(replicaId, retry.GetProperty("serverGen").GetInt64());
            followUp.GetProperty("edits").EnumerateArray()
                .Single(layer => layer.GetProperty("id").GetInt32() == 0)
                .GetProperty("adds").GetInt32().Should().Be(0, "a replay must not acknowledge a generation older than its delta");
        }
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_UploadKeyReusedForDifferentEdits_RejectsWithoutApplying(bool keyInHeader)
    {
        // A client key (Idempotency-Key header or GSR editsUploadID) replays its upload, and the
        // same key carrying different edits is refused instead of silently replaying or applying them.
        var replicaId = await CreateReplicaAsync($"UploadKey-{keyInHeader}", "0");
        const string key = "field-upload-0001";
        var keptName = $"keyed-kept-{keyInHeader}";
        var refusedName = $"keyed-refused-{keyInHeader}";
        object Payload(string name) => keyInHeader
            ? new { replicaID = replicaId, syncDirection = "upload", edits = AddEdits(name), f = "json" }
            : new { replicaID = replicaId, syncDirection = "upload", editsUploadID = key, edits = AddEdits(name), f = "json" };
        var header = keyInHeader ? key : null;

        var first = await PostSynchronizeReplicaAsync(Payload(keptName), header);
        var retry = await PostSynchronizeReplicaAsync(Payload(keptName), header);
        first.GetProperty("appliedAdds").GetInt32().Should().Be(1, first.ToString());
        retry.GetProperty("appliedAdds").GetInt32().Should().Be(1, retry.ToString());
        (await QueryObjectIdsByNameAsync(keptName)).Should().HaveCount(1, "a same-key retry replays");

        var reused = await PostSynchronizeReplicaAsync(Payload(refusedName), header);
        reused.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400, reused.ToString());
        (await QueryObjectIdsByNameAsync(refusedName)).Should().BeEmpty("edits sent under a spent key are refused, not applied");
        (await QueryObjectIdsByNameAsync(keptName)).Should().HaveCount(1);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_RetriedPartiallyFailedUpload_ReplaysFailureWithoutDuplicatingCommittedAdd()
    {
        // In best-effort mode the valid add commits while the update of a missing object fails, so the
        // upload reports failure after committing a row. Its retry must replay that failure, not re-insert the
        // add once a short-lived reservation lapses. Best-effort is opt-in since rollbackOnFailure defaults to
        // true, so the payload asks for it explicitly.
        var replicaId = await CreateReplicaAsync("PartialFailureRetry", "0");
        const string committedName = "partial-retry-committed";
        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                adds = new[] { new { attributes = new { name = committedName } } },
                updates = new[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = 999_999_999L, ["name"] = "missing" } }
                }
            }
        });
        var payload = new { replicaID = replicaId, syncDirection = "upload", rollbackOnFailure = false, edits, f = "json" };

        var first = await PostSynchronizeReplicaAsync(payload);
        first.GetProperty("success").GetBoolean().Should().BeTrue(first.ToString());
        var firstLayer = first.GetProperty("editResults").EnumerateArray().Should().ContainSingle().Subject;
        firstLayer.GetProperty("addResults")[0].GetProperty("success").GetBoolean().Should().BeTrue();
        firstLayer.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeFalse();
        (await QueryObjectIdsByNameAsync(committedName)).Should().HaveCount(1, "best-effort mode commits the valid add");

        var retry = await PostSynchronizeReplicaAsync(payload);
        retry.GetProperty("success").GetBoolean().Should().BeTrue(retry.ToString());
        var retryLayer = retry.GetProperty("editResults").EnumerateArray().Should().ContainSingle().Subject;
        retryLayer.GetProperty("addResults")[0].GetProperty("success").GetBoolean().Should().BeTrue();
        retryLayer.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeFalse();
        (await QueryObjectIdsByNameAsync(committedName)).Should().HaveCount(1, "the retry must not insert the committed add again");
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_PerLayerWithoutRollback_MixedUpdate_ReturnsPerRowResults()
    {
        var added = await SynchronizeUploadAsync(
            await CreateReplicaAsync("PerLayerPartialSeed", "0"),
            AddEdits("partial-existing-before"));
        var existingObjectId = added.GetProperty("appliedAdds").GetInt32() == 1
            ? (await QueryObjectIdsByNameAsync("partial-existing-before")).Single()
            : throw new InvalidOperationException("seed feature was not created");
        var replicaId = await CreateReplicaAsync("PerLayerPartialUpdate", "0", syncModel: "perLayer");

        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new object[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = existingObjectId, ["name"] = "partial-existing-after" } },
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = 999_999_999L, ["name"] = "missing" } }
                }
            }
        });
        var payload = new { replicaID = replicaId, syncDirection = "upload", rollbackOnFailure = false, edits, f = "json" };

        var result = await PostSynchronizeReplicaAsync(payload);

        result.GetProperty("success").GetBoolean().Should().BeTrue(result.ToString());
        result.GetProperty("appliedUpdates").GetInt32().Should().Be(1);
        var layer = result.GetProperty("editResults").EnumerateArray().Should().ContainSingle().Subject;
        var updateResults = layer.GetProperty("updateResults");
        updateResults.GetArrayLength().Should().Be(2);
        updateResults[0].GetProperty("success").GetBoolean().Should().BeTrue();
        updateResults[0].GetProperty("objectId").GetInt64().Should().Be(existingObjectId);
        updateResults[1].GetProperty("success").GetBoolean().Should().BeFalse();
        updateResults[1].GetProperty("error").GetProperty("description").GetString().Should().Contain("not found");
        (await QueryObjectIdsByNameAsync("partial-existing-after")).Should().ContainSingle().Which.Should().Be(existingObjectId);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_RetryThroughDifferentServicePathCasing_StillReplays()
    {
        // The service resolves case-insensitively, so the replay key must not depend on path casing.
        var replicaId = await CreateReplicaAsync("RetryPathCasing", "0");
        var payload = new { replicaID = replicaId, syncDirection = "upload", edits = AddEdits("retry-path-casing"), f = "json" };

        var first = await PostSynchronizeReplicaAsync(payload);
        var retry = await PostSynchronizeReplicaAsync(payload, serviceId: WebAppFixture.TestServiceId.ToUpperInvariant());

        first.GetProperty("appliedAdds").GetInt32().Should().Be(1, first.ToString());
        retry.GetProperty("appliedAdds").GetInt32().Should().Be(1, retry.ToString());
        (await QueryObjectIdsByNameAsync("retry-path-casing")).Should().HaveCount(1);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SynchronizeReplica_IdenticalUploadAfterAnotherUpload_AppliesAgain()
    {
        // Without a key an identical upload replays only while the replica has acknowledged no
        // later upload. Sent again after a different upload it is new data and must apply.
        var replicaId = await CreateReplicaAsync("RepeatAfterOtherUpload", "0");
        var repeated = AddEdits("repeat-after-other");

        (await SynchronizeUploadAsync(replicaId, repeated)).GetProperty("appliedAdds").GetInt32().Should().Be(1);
        (await SynchronizeUploadAsync(replicaId, AddEdits("repeat-between"))).GetProperty("appliedAdds").GetInt32().Should().Be(1);
        (await SynchronizeUploadAsync(replicaId, repeated)).GetProperty("appliedAdds").GetInt32().Should().Be(1);

        (await QueryObjectIdsByNameAsync("repeat-after-other")).Should().HaveCount(2);
        (await QueryObjectIdsByNameAsync("repeat-between")).Should().HaveCount(1);
    }

    private static string AddEdits(string name)
        => JsonSerializer.Serialize(new[] { new { id = 0, adds = new[] { new { attributes = new { name } } } } });

    private static long SingleAddedObjectId(JsonElement syncRoot)
    {
        var layerResult = syncRoot.GetProperty("editResults").EnumerateArray().Should().ContainSingle().Subject;
        var addResult = layerResult.GetProperty("addResults").EnumerateArray().Should().ContainSingle().Subject;
        addResult.GetProperty("success").GetBoolean().Should().BeTrue();
        return addResult.GetProperty("objectId").GetInt64();
    }

    private async Task<JsonElement> PostSynchronizeReplicaAsync(object payload, string? idempotencyKey = null, string? serviceId = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/rest/services/{serviceId ?? WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        using var response = await _fixture.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private async Task<List<long>> QueryObjectIdsByNameAsync(string name)
    {
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?where=name%3D%27{Uri.EscapeDataString(name)}%27&outFields=objectid&returnGeometry=false&f=json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("attributes").GetProperty("objectid").GetInt64())
            .ToList();
    }

    private async Task<int> CountAllFeaturesAsync()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?where=1=1&returnGeometry=false&returnCountOnly=true&f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("count").GetInt32();
    }

    private async Task<string?> ReadFeatureNameAsync(long objectId)
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?where=objectid={objectId}&outFields=*&returnGeometry=false&f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = doc.RootElement.GetProperty("features");
        features.GetArrayLength().Should().Be(1);
        return features[0].GetProperty("attributes").GetProperty("name").GetString();
    }
}
