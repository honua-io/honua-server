// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerReplicaMaskedFieldEditTests : IAsyncLifetime
{
    private const string MaskedField = "notes";
    private const string FeatureServerPath = $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer";

    private readonly SwitchableFieldMaskSource _maskSource = new();
    private readonly WebAppFixture _fixture;
    private long _storageObjectId;

    public FeatureServerReplicaMaskedFieldEditTests()
    {
        _fixture = new WebAppFixture()
            .UsePrivateDatabase()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFieldMaskSource>(_maskSource);
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        string[] capabilities = ["Query", "Create", "Update", "Delete", "Sync"];
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, capabilities);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: capabilities);
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = MaskedField,
            Type = MetadataV2FieldType.String,
            Nullable = true
        });
        _maskSource.SetMasked(MaskedField);

        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (0, NULL, '{"name":"before","notes":"secret"}')
            RETURNING objectid;
            """;
        _storageObjectId = Convert.ToInt64(
            await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_ManualReviewUpdateOfRowWithMaskedField_Applies()
    {
        var edit = NameEdit("client");
        var replicaId = await CreateReplicaAsync();

        await UploadAsync(replicaId, edit, "manualReview");

        (await ReadStoredRowAsync()).Should().Be(("client", "secret"));
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_LastWriteWinsConflictOnRowWithMaskedField_Applies()
    {
        var edit = NameEdit("client");
        var replicaId = await CreateReplicaAsync();
        await UpdateOnServerAsync(NameEdit("server"));

        var root = await UploadAsync(replicaId, edit, "lastWriteWins");

        root.GetProperty("conflicts").GetArrayLength().Should().Be(1, root.ToString());
        (await ReadStoredRowAsync()).Should().Be(("client", "secret"));
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.ResolveReplicaConflict)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("POST /api/v1/admin/services/{serviceId}/replicas/{replicaId}/conflicts/{conflictId}/resolve")]
    public async Task ResolveConflict_AcceptClientOnRowWithMaskedField_Applies()
    {
        await ResolveConflictWithAcceptClientAsync();

        (await ReadStoredRowAsync()).Should().Be(("client", "secret"));
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica, Operations.ResolveReplicaConflict)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    [Endpoint("POST /api/v1/admin/services/{serviceId}/replicas/{replicaId}/conflicts/{conflictId}/resolve")]
    public async Task ResolveConflict_AcceptClientOnARowOnlyASiblingLayerHides_Applies()
    {
        _fixture.HideRowsThroughASiblingLayer();

        await ResolveConflictWithAcceptClientAsync();

        (await ReadStoredRowAsync()).Should().Be(("client", "secret"));
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_ConflictOnARowOnlyASiblingLayerHides_RecordsTheServerVersion()
    {
        _fixture.HideRowsThroughASiblingLayer();
        var replicaId = await CreateReplicaAsync();
        await UpdateOnServerAsync(NameEdit("server"));

        var root = await UploadAsync(replicaId, NameEdit("client"), "lastWriteWins");

        var conflictId = root.GetProperty("conflicts")[0].GetProperty("conflictId").GetString();
        var recorded = await _fixture.GetService<IReplicaConflictRepository>().GetAsync(conflictId!);
        recorded!.Value.ServerStateJson.Should().Contain("\"server\"");
        (await ReadStoredRowAsync()).Should().Be(("client", "secret"));
    }

    private async Task ResolveConflictWithAcceptClientAsync()
    {
        var edit = NameEdit("client");
        var replicaId = await CreateReplicaAsync();
        await UpdateOnServerAsync(NameEdit("server"));
        var root = await UploadAsync(replicaId, edit, "manualReview");
        var conflictId = root.GetProperty("conflicts")[0].GetProperty("conflictId").GetString();

        using var admin = _fixture.CreateAdminClient();
        using var content = JsonBody(new { action = "acceptClient" });
        using var response = await admin.PostAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/replicas/{replicaId}/conflicts/{conflictId}/resolve",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private object NameEdit(string name)
        => new { attributes = new Dictionary<string, object?> { ["objectid"] = _storageObjectId, ["name"] = name } };

    private async Task<string> CreateReplicaAsync()
    {
        var root = await PostAsync("createReplica", new { replicaName = "masked-edit", layers = "0", syncModel = "perReplica", f = "json" });
        return root.GetProperty("replicaID").GetString()!;
    }

    private async Task UpdateOnServerAsync(object edit)
    {
        var root = await PostAsync("0/applyEdits", new { updates = new[] { edit }, f = "json" });
        root.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(root.ToString());
    }

    private Task<JsonElement> UploadAsync(string replicaId, object update, string conflictHandling)
        => PostAsync("synchronizeReplica", new
        {
            replicaID = replicaId,
            syncDirection = "upload",
            conflictHandling,
            edits = JsonSerializer.Serialize(new[] { new { id = 0, updates = new[] { update } } }),
            f = "json"
        });

    private async Task<JsonElement> PostAsync(string operation, object payload)
    {
        using var content = JsonBody(payload);
        using var response = await _fixture.Client.PostAsync($"{FeatureServerPath}/{operation}", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        return document.RootElement.Clone();
    }

    private static StringContent JsonBody(object payload)
        => new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private async Task<(string Name, string Notes)> ReadStoredRowAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT attributes->>'name', attributes->>'notes' FROM features WHERE layer_id = 0 AND objectid = $1";
        command.Parameters.AddWithValue(_storageObjectId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetString(0), reader.GetString(1));
    }
}
