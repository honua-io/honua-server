// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class ReplicaConflictReceiptEndpointTests : IAsyncLifetime
{
    private static readonly string[] OperatorOnlyFields =
    [
        "resolvedBy",
        "resolutionAction",
        "baseState",
        "clientState",
        "serverState",
        "fieldChanges",
        "geometryChanged",
        "deviceId",
        "userId",
        "syncOperationId",
    ];

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });

    private HttpClient _alice = null!;
    private HttpClient _bob = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(
            WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete", "Sync"]);
        _fixture.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Update", "Delete", "Sync"]);

        _alice = await CreateScopedWriteClientAsync("receipt-owner-alice");
        _bob = await CreateScopedWriteClientAsync("receipt-owner-bob");
        _admin = _fixture.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        _alice?.Dispose();
        _bob?.Dispose();
        _admin?.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.ReplicaConflictReceipt)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/replicas/{replicaId}/conflicts/{conflictId}")]
    public async Task GetConflictReceipt_OwnerLifecycle_ReflectsPendingThenResolvedWithoutOperatorDetails()
    {
        var objectId = await AddFeatureAsync("initial-site");
        var aliceReplica = await CreateReplicaAsync(_alice, "AliceReceiptLifecycle");
        await UpdateFeatureAsync(objectId, "concurrent-server-edit");

        var conflictId = await UploadConflictingUpdateAsync(_alice, aliceReplica, new(objectId, "alice-held-edit"));

        var pendingResponse = await _alice.GetAsync(ReceiptPath(aliceReplica, conflictId));
        pendingResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        pendingResponse.Headers.CacheControl?.NoStore.Should().BeTrue();
        using (var pendingDoc = JsonDocument.Parse(await pendingResponse.Content.ReadAsStringAsync()))
        {
            AssertReceiptIdentity(pendingDoc.RootElement, new(conflictId, aliceReplica, objectId));
            AssertUnresolvedReceipt(pendingDoc.RootElement, "pending");
        }

        using var resolveContent = JsonBody(new { action = "acceptClient" });
        var resolveResponse = await _admin.PostAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/replicas/{aliceReplica}/conflicts/{conflictId}/resolve",
            resolveContent);
        resolveResponse.StatusCode.Should().Be(HttpStatusCode.OK, await resolveResponse.Content.ReadAsStringAsync());

        var resolvedResponse = await _alice.GetAsync(ReceiptPath(aliceReplica, conflictId));
        resolvedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        resolvedResponse.Headers.CacheControl?.NoStore.Should().BeTrue();
        using (var resolvedDoc = JsonDocument.Parse(await resolvedResponse.Content.ReadAsStringAsync()))
        {
            AssertReceiptIdentity(resolvedDoc.RootElement, new(conflictId, aliceReplica, objectId));
            AssertResolvedReceipt(resolvedDoc.RootElement);
        }
    }

    [IntegrationTest]
    [Operation(Operations.ReplicaConflictReceipt)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/replicas/{replicaId}/conflicts/{conflictId}")]
    public async Task GetConflictReceipt_EnforcesStrictOwnerIsolationAndFailClosedAuth()
    {
        var objectId = await AddFeatureAsync("isolated-site");
        var aliceReplica = await CreateReplicaAsync(_alice, "AliceIsolated");
        var bobReplica = await CreateReplicaAsync(_bob, "BobIsolated");
        await UpdateFeatureAsync(objectId, "server-edit-isolation");

        var aliceConflictId = await UploadConflictingUpdateAsync(_alice, aliceReplica, new(objectId, "alice-edit"));

        using var anonymous = _fixture.CreateClient();
        var unauthenticated = await anonymous.GetAsync(ReceiptPath(aliceReplica, aliceConflictId));
        await unauthenticated.AssertGeoServicesErrorAsync(401, 499);

        var otherWorker = await _bob.GetAsync(ReceiptPath(aliceReplica, aliceConflictId));
        await AssertConflictReceiptMaskedAsync(otherWorker);

        var nonOwnerAdmin = await _admin.GetAsync(ReceiptPath(aliceReplica, aliceConflictId));
        await AssertConflictReceiptMaskedAsync(nonOwnerAdmin);

        var crossReplica = await _bob.GetAsync(ReceiptPath(bobReplica, aliceConflictId));
        await AssertConflictReceiptMaskedAsync(crossReplica);

        var unknownConflict = await _alice.GetAsync(ReceiptPath(aliceReplica, "missing-conflict-id"));
        await AssertConflictReceiptMaskedAsync(unknownConflict);

        var invalidFormat = await _alice.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/replicas/{aliceReplica}/conflicts/{aliceConflictId}?f=xml");
        await invalidFormat.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.ReplicaConflictReceipt)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/replicas/{replicaId}/conflicts/{conflictId}")]
    public async Task GetConflictReceipt_DeferredAndFinalizationPending_AreNotReportedAsResolved()
    {
        var objectId = await AddFeatureAsync("state-check-site");
        var aliceReplica = await CreateReplicaAsync(_alice, "AliceStates");

        var deferredId = await SeedConflictRecordAsync(new ConflictSeed
        {
            ReplicaId = aliceReplica,
            ObjectId = objectId,
            Status = ReplicaConflictStatus.Deferred,
            Action = ReplicaConflictResolutionAction.Defer,
            FinalizationPending = false,
        });
        var deferredResponse = await _alice.GetAsync(ReceiptPath(aliceReplica, deferredId));
        deferredResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var deferredDoc = JsonDocument.Parse(await deferredResponse.Content.ReadAsStringAsync()))
        {
            AssertUnresolvedReceipt(deferredDoc.RootElement, "deferred");
        }

        var inFlightId = await SeedConflictRecordAsync(new ConflictSeed
        {
            ReplicaId = aliceReplica,
            ObjectId = objectId,
            Status = ReplicaConflictStatus.Resolved,
            Action = ReplicaConflictResolutionAction.AcceptClient,
            ResolvedGeneration = 99,
            FinalizationPending = true,
        });
        var inFlightResponse = await _alice.GetAsync(ReceiptPath(aliceReplica, inFlightId));
        inFlightResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var inFlightDoc = JsonDocument.Parse(await inFlightResponse.Content.ReadAsStringAsync()))
        {
            AssertUnresolvedReceipt(inFlightDoc.RootElement, "pending");
        }
    }

    private sealed class ConflictSeed
    {
        public required string ReplicaId { get; init; }
        public required long ObjectId { get; init; }
        public required ReplicaConflictStatus Status { get; init; }
        public required ReplicaConflictResolutionAction Action { get; init; }
        public long? ResolvedGeneration { get; init; }
        public bool FinalizationPending { get; init; }
    }

    private readonly record struct ConflictingEdit(long ObjectId, string Name);

    private readonly record struct ExpectedReceiptIdentity(string ConflictId, string ReplicaId, long ObjectId);

    private static void AssertReceiptIdentity(JsonElement root, ExpectedReceiptIdentity expected)
    {
        root.GetProperty("conflictId").GetString().Should().Be(expected.ConflictId);
        root.GetProperty("replicaID").GetString().Should().Be(expected.ReplicaId);
        root.GetProperty("layerId").GetInt32().Should().Be(0);
        root.GetProperty("objectId").GetInt64().Should().Be(expected.ObjectId);
        root.GetProperty("detectedAt").GetInt64().Should().BeGreaterThan(0);
    }

    private static void AssertResolvedReceipt(JsonElement root)
    {
        root.GetProperty("status").GetString().Should().Be("resolved");
        root.GetProperty("resolved").GetBoolean().Should().BeTrue();
        root.GetProperty("resolvedAt").GetInt64().Should().BeGreaterThan(0);
        root.GetProperty("resolvedServerGeneration").GetInt64().Should().BeGreaterThan(0);
        AssertNoOperatorOnlyFields(root);
    }

    private static void AssertUnresolvedReceipt(JsonElement root, string expectedStatus)
    {
        root.GetProperty("status").GetString().Should().Be(expectedStatus);
        root.GetProperty("resolved").GetBoolean().Should().BeFalse();
        root.TryGetProperty("resolvedAt", out _).Should().BeFalse();
        root.TryGetProperty("resolvedServerGeneration", out _).Should().BeFalse();
        AssertNoOperatorOnlyFields(root);
    }

    private async Task<string> SeedConflictRecordAsync(ConflictSeed seed)
    {
        var conflictId = Guid.NewGuid().ToString("N");
        var conflictRepo = _fixture.Services.GetRequiredService<IReplicaConflictRepository>();
        await conflictRepo.UpsertAsync(new ReplicaConflictRecord
        {
            ConflictId = conflictId,
            ReplicaId = seed.ReplicaId,
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = 0,
            ObjectId = seed.ObjectId,
            ConflictType = ReplicaConflictType.Attribute,
            Status = seed.Status,
            ServerGeneration = 1,
            DetectedAt = DateTimeOffset.UtcNow,
            ResolutionAction = seed.Action,
            ResolvedBy = "operator-secret",
            ResolvedAt = DateTimeOffset.UtcNow,
            ResolvedServerGeneration = seed.ResolvedGeneration,
            FinalizationPending = seed.FinalizationPending,
        });
        return conflictId;
    }

    private static string ReceiptPath(string replicaId, string conflictId)
        => $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/replicas/{replicaId}/conflicts/{conflictId}?f=json";

    private static void AssertNoOperatorOnlyFields(JsonElement root)
    {
        foreach (var field in OperatorOnlyFields)
        {
            root.TryGetProperty(field, out _).Should().BeFalse(
                "worker conflict receipt must not expose operator-only field '{0}'", field);
        }
    }

    private static async Task AssertConflictReceiptMaskedAsync(HttpResponseMessage response)
    {
        await response.AssertGeoServicesErrorAsync(404);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("not found");
    }

    private static StringContent JsonBody(object payload)
        => new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private async Task<HttpClient> CreateScopedWriteClientAsync(string keyName)
    {
        var apiKeyStore = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var key = await apiKeyStore.CreateAsync(
            keyName,
            [$"read:{WebAppFixture.TestServiceId}", $"write:{WebAppFixture.TestServiceId}"],
            null,
            null,
            CancellationToken.None);

        return _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key.Key));
    }

    private async Task<long> AddFeatureAsync(string name)
    {
        var features = JsonSerializer.Serialize(new[]
        {
            new { attributes = new Dictionary<string, object?> { ["name"] = name } }
        });
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["features"] = features,
            ["f"] = "json",
        });
        var response = await _admin.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0/addFeatures", form);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("addResults")[0].GetProperty("objectId").GetInt64();
    }

    private async Task UpdateFeatureAsync(long objectId, string name)
    {
        var features = JsonSerializer.Serialize(new[]
        {
            new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = name } }
        });
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["features"] = features,
            ["f"] = "json",
        });
        var response = await _admin.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0/updateFeatures", form);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<string> CreateReplicaAsync(HttpClient client, string replicaName)
    {
        using var content = JsonBody(new { replicaName, layers = "0", syncModel = "perReplica", f = "json" });
        var response = await client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("replicaID").GetString()!;
    }

    private static async Task<string> UploadConflictingUpdateAsync(
        HttpClient client, string replicaId, ConflictingEdit edit)
    {
        var edits = JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = edit.ObjectId, ["name"] = edit.Name } }
                }
            }
        });
        using var content = JsonBody(new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            conflictHandling = "manualReview",
            editsUploadID = Guid.NewGuid().ToString("D"),
            edits,
            f = "json",
        });
        var response = await client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/synchronizeReplica",
            content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        var conflicts = doc.RootElement.GetProperty("conflicts");
        conflicts.GetArrayLength().Should().Be(1, body);
        return conflicts[0].GetProperty("conflictId").GetString()!;
    }
}
