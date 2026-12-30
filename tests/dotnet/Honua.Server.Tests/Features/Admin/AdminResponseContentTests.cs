// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Features.Admin.Jobs;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

// Which admin responses carry feature content and direct file links, and for whom.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.OperationsProgress)]
public sealed partial class AdminResponseContentTests : IAsyncLifetime
{
    private const string SignedLinkHost = "signed.example";
    private const string RowValue = "row-value";

    private readonly WebAppFixture _app = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Enterprise)
        .ReplaceService<ICloudFileStorage>(new TileCacheJobExecutorPublishTests.StubCloudStorage())
        .ReplaceService<IExecutionJobStore>(new ConsoleJobEndpointsTests.InMemoryJobStore())
        .ReplaceService<IExecutionLogStore>(new ConsoleJobEndpointsTests.InMemoryLogStore())
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        })
        .UsePrivateDatabase();
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        await _app.InitializeAsync();
        _admin = ApiKeyClient(WebAppFixture.SharedAdminPassword);
        string[] capabilities = ["Query", "Create", "Update", "Delete", "Sync"];
        _app.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, capabilities);
        _app.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: capabilities);
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _app.DisposeAsync();
    }

    [IntegrationTheory]
    [InlineData("admin:read")]
    [InlineData("admin:approve")]
    [Endpoint("GET /api/v1/admin/tile-operations/jobs")]
    [Endpoint("GET /api/v1/admin/tile-operations/jobs/{jobId}")]
    [Endpoint("GET /api/v1/admin/operations/{operationId}")]
    [Endpoint("GET /api/v1/admin/operations/type/{operationType}")]
    public async Task OperationStatus_CompletedArchive_LinksTheFilesForAFullAdministratorOnly(string adminGrant)
    {
        var jobId = await CompleteArchiveAsync();
        using var key = await CreateKeyClientAsync(adminGrant);

        foreach (var path in new[]
        {
            $"tile-operations/jobs/{jobId}",
            "tile-operations/jobs?activeOnly=false",
            $"operations/{jobId}",
            $"operations/type/{nameof(OperationType.PMTilesPublish)}",
        })
        {
            (await ReadAsync(_admin, path)).Should().Contain(jobId).And.Contain(SignedLinkHost, path);
            (await ReadAsync(key, path)).Should().Contain(jobId).And.NotContain(SignedLinkHost, path);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas/{replicaId}/conflicts")]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas/{replicaId}/conflicts/{conflictId}")]
    public async Task ReplicaConflict_FeatureStates_AreForAFullAdministratorOnly()
    {
        var (conflicts, conflictId) = await SeedConflictAsync();
        using var key = await CreateKeyClientAsync("admin:read");

        (await ReadAsync(key, conflicts)).Should().Contain(conflictId).And.NotContain(RowValue);
        (await ReadAsync(_admin, $"{conflicts}/{conflictId}")).Should().Contain(RowValue);
        using var refused = await key.GetAsync($"/api/v1/admin/{conflicts}/{conflictId}");

        (await refused.Content.ReadAsStringAsync()).Should().NotContain(RowValue);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTheory]
    [InlineData("admin:read")]
    [InlineData("admin:approve")]
    [Endpoint("POST /api/v1/admin/services/{serviceId}/replicas/{replicaId}/conflicts/{conflictId}/resolve")]
    public async Task ReplicaConflict_Resolve_IsForAFullAdministratorOnly(string adminGrant)
    {
        var (conflicts, conflictId) = await SeedConflictAsync();
        using var key = await CreateKeyClientAsync(adminGrant);

        using var refusedDefer = await key.PostAsJsonAsync(
            $"/api/v1/admin/{conflicts}/{conflictId}/resolve",
            new ReplicaConflictResolutionRequest { Action = "defer" });
        using var refusedAccept = await key.PostAsJsonAsync(
            $"/api/v1/admin/{conflicts}/{conflictId}/resolve",
            new ReplicaConflictResolutionRequest { Action = "acceptClient" });

        refusedDefer.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refusedAccept.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refusedDefer.Content.ReadAsStringAsync()).Should().NotContain(RowValue);
        (await refusedAccept.Content.ReadAsStringAsync()).Should().NotContain(RowValue);

        var stillPending = await _app.GetService<IReplicaConflictRepository>().GetAsync(conflictId);
        stillPending.Should().NotBeNull();
        stillPending!.Value.Status.Should().Be(ReplicaConflictStatus.Pending);

        using var allowed = await _admin.PostAsJsonAsync(
            $"/api/v1/admin/{conflicts}/{conflictId}/resolve",
            new ReplicaConflictResolutionRequest { Action = "defer" });
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/changes")]
    public async Task FieldCollectionChanges_AreForAFullAdministratorOnly()
    {
        const string changes = "/api/v1/fieldcollection/changes";
        using var pushed = await _admin.PostAsJsonAsync(changes, new
        {
            changeId = Guid.NewGuid().ToString("N"),
            featureId = $"feature-{Guid.NewGuid():N}",
            layerId = 100,
            operation = "insert",
            timestamp = DateTimeOffset.UtcNow,
            feature = new { type = "Feature", properties = new { name = RowValue } },
        });
        pushed.StatusCode.Should().Be(HttpStatusCode.OK, await pushed.Content.ReadAsStringAsync());
        using var key = await CreateKeyClientAsync("admin:read");

        (await _admin.GetStringAsync(changes)).Should().Contain(RowValue);
        using var refused = await key.GetAsync(changes);

        (await refused.Content.ReadAsStringAsync()).Should().NotContain(RowValue);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<string> CompleteArchiveAsync()
    {
        var jobId = $"archive-{Guid.NewGuid():N}";
        var completed = TileOperationProgress.CreateInitial(jobId, "publish", WebAppFixture.TestServiceId, 0, "WebMercatorQuad") with
        {
            Status = OperationStatus.Completed,
            ArchiveFileId = "archive-file",
            PublishedArtifact = PublishedArchive(PMTilesUrlStrategy.SignedUrl),
        };
        await _app.GetService<IUniversalProgressStore>().SetProgressAsync(jobId, completed);
        return jobId;
    }

    private static PMTilesArtifactDescriptor PublishedArchive(PMTilesUrlStrategy strategy) => new()
    {
        ArtifactId = "published-file",
        StorageProvider = CloudStorageProvider.AwsS3,
        Bucket = "tiles",
        ObjectKey = "published-file",
        ContentType = "application/vnd.pmtiles",
        SizeBytes = 1024,
        UrlStrategy = strategy,
        PublishedAt = DateTimeOffset.UtcNow,
        MinZoom = 0,
        MaxZoom = 2,
    };

    private async Task<(string Conflicts, string ConflictId)> SeedConflictAsync()
    {
        using var created = await _admin.PostAsJsonAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            new { replicaName = "conflict-access", layers = "0", syncModel = "perReplica", f = "json" });
        using var replica = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var replicaId = replica.RootElement.GetProperty("replicaID").GetString()!;
        var conflictId = Guid.NewGuid().ToString("N");
        var state = JsonSerializer.Serialize(new { attributes = new { objectid = 1, name = RowValue } });
        await _app.GetService<IReplicaConflictRepository>().UpsertAsync(new ReplicaConflictRecord
        {
            ConflictId = conflictId,
            ReplicaId = replicaId,
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = 0,
            ObjectId = 1,
            ConflictType = ReplicaConflictType.Attribute,
            Status = ReplicaConflictStatus.Pending,
            ServerGeneration = 5,
            BaseStateJson = state,
            ClientStateJson = state,
            ServerStateJson = state,
            DetectedAt = DateTimeOffset.UtcNow,
        });
        return ($"services/{WebAppFixture.TestServiceId}/replicas/{replicaId}/conflicts", conflictId);
    }

    private static async Task<string> ReadAsync(HttpClient client, string adminPath)
    {
        using var response = await client.GetAsync($"/api/v1/admin/{adminPath}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private async Task<HttpClient> CreateKeyClientAsync(string permission)
    {
        using var response = await _admin.PostAsJsonAsync(
            "/api/v1/admin/api-keys", new CreateAdminApiKeyRequest { Name = "status-reader", Permissions = [permission] });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        using var json = JsonDocument.Parse(body);
        return ApiKeyClient(json.RootElement.GetProperty("data").GetProperty("key").GetString()!);
    }

    private HttpClient ApiKeyClient(string key)
        => _app.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key));
}
