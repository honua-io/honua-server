// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/layers/{storageLayerId}")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/services/{serviceName}")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}")]
    public async Task DeleteLayerThenService_RemovesServingAndCatalog_KeepsSourceTable_AndFreesTheConnection()
    {
        var layer = await PublishLayerAsync(BuildDeleteGuardPublishRequest("Layer delete"));
        _layerId = layer.StorageLayerId;
        var mirroredStyleId = await SeedMirroredLayerStyleAsync(layer.StorageLayerId);

        using var deleteLayer = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/layers/{layer.StorageLayerId}");
        var payload = await deleteLayer.Content.ReadAsStringAsync();
        deleteLayer.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        var deleted = JsonSerializer.Deserialize<ApiResponse<LayerDeletionResult>>(payload, _jsonOptions)!.Data!;
        deleted.DeletedStorageLayerIds.Should().Equal(layer.StorageLayerId);
        deleted.ServiceNames.Should().Equal(_serviceName);
        (await CountStylesAsync(mirroredStyleId)).Should().Be(
            0, "the mirrored style-layer-{storageId} catalog style must be removed with the layer");

        using var items = await _client.GetAsync($"/ogc/features/collections/{layer.StorageLayerId}/items?f=json");
        items.StatusCode.Should().Be(HttpStatusCode.NotFound, await items.Content.ReadAsStringAsync());
        (await GetCanonicalSnapshotCountAsync(layer.StorageLayerId)).Should().Be(0);
        (await GetSourceRowCountAsync()).Should().Be(1, "the customer's source table is never changed");
        await AssertNoStorageBindingsForConnectionAsync(_connectionId);

        using var deleteService = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/services/{_serviceName}");
        deleteService.StatusCode.Should().Be(HttpStatusCode.OK, await deleteService.Content.ReadAsStringAsync());

        using var deleteConnection = await _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}");
        deleteConnection.StatusCode.Should().Be(HttpStatusCode.OK, await deleteConnection.Content.ReadAsStringAsync());
        _connectionCreated = false;
    }

    // GeoServices migration publishes with no connection on the storage binding, like older publishes; the
    // imported-data connection lists those layers, so it must delete them too.
    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/layers/{storageLayerId}")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/services/{serviceName}")]
    public async Task DeleteLayerThenService_PublishedWithoutAConnection_DeletesThroughTheImportedDataConnection()
    {
        using (var connections = await _client.GetAsync("/api/v1/admin/connections"))
        {
            connections.StatusCode.Should().Be(HttpStatusCode.OK, await connections.Content.ReadAsStringAsync());
        }

        await using var scope = _fixture.Services.CreateAsyncScope();
        var connectionString = await scope.ServiceProvider.GetRequiredService<ISecureConnectionResolver>()
            .ResolveConnectionStringAsync(ManagedDataConnection.Id);
        var layer = await scope.ServiceProvider.GetRequiredService<ILayerPublishingService>().PublishLayerAsync(
            connectionString,
            new LayerPublishRequest
            {
                Schema = _schema,
                Table = _tableName,
                LayerName = "Migrated layer",
                GeometryColumn = "geom",
                GeometryType = "Point",
                Srid = 4326,
                PrimaryKey = "id",
                Fields = _idNamePopulationFields,
                ServiceName = _serviceName,
            });
        _layerId = layer.StorageLayerId;

        using var deleteLayer = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{ManagedDataConnection.Id}/layers/{layer.StorageLayerId}");
        var payload = await deleteLayer.Content.ReadAsStringAsync();
        deleteLayer.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        JsonSerializer.Deserialize<ApiResponse<LayerDeletionResult>>(payload, _jsonOptions)!.Data!
            .DeletedStorageLayerIds.Should().Equal(layer.StorageLayerId);

        using var deleteService = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{ManagedDataConnection.Id}/services/{_serviceName}");
        deleteService.StatusCode.Should().Be(HttpStatusCode.OK, await deleteService.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/services/{serviceName}")]
    public async Task DeleteService_WithItsLayer_RemovesBothAndReleasesTheName()
    {
        var layer = await PublishLayerAsync(BuildDeleteGuardPublishRequest("Service delete"));
        _layerId = layer.StorageLayerId;

        using var response = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/services/{_serviceName}");
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        var deleted = JsonSerializer.Deserialize<ApiResponse<LayerDeletionResult>>(payload, _jsonOptions)!.Data!;
        deleted.DeletedServiceName.Should().Be(_serviceName);
        deleted.DeletedStorageLayerIds.Should().Equal(layer.StorageLayerId);
        await AssertNoStorageBindingsForConnectionAsync(_connectionId);
        (await PublishLayerAsync(BuildDeleteGuardPublishRequest("Republished"))).ServiceName.Should().Be(_serviceName);
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/layers/{storageLayerId}")]
    public async Task DeleteLayer_ReferencedByAMap_IsRefusedWith409NamingTheMap_AndKept()
    {
        var layer = await PublishLayerAsync(BuildDeleteGuardPublishRequest("Mapped layer"));
        _layerId = layer.StorageLayerId;
        var packageKey = $"map-{Guid.NewGuid():N}";
        var itemId = await CreateMapDraftUsingAsync(layer.StorageLayerId, packageKey);

        using var response = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/layers/{layer.StorageLayerId}");
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, payload);
        var conflict = JsonSerializer.Deserialize<ApiResponse<LayerDeletionConflict>>(payload, _jsonOptions)!;
        conflict.Message.Should().Contain(packageKey);
        conflict.Message.Should().Contain("Studio");
        conflict.Data!.References.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new LayerReference { Kind = "map", Id = itemId.ToString("D"), Name = packageKey });
        await AssertPublishedCollectionServesSeedRowOnlyAsync(layer.StorageLayerId);
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/studio/{kind}/{id}")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/services/{serviceName}")]
    public async Task DeleteStudioContentItem_SavedMapReferencingService_ClearsReferenceAndUnblocksServiceDelete()
    {
        var layer = await PublishLayerAsync(BuildDeleteGuardPublishRequest("Studio mapped layer"));
        _layerId = layer.StorageLayerId;
        var mapKey = $"map-{Guid.NewGuid():N}";
        var appKey = $"app-{Guid.NewGuid():N}";
        var mapItemId = await CreateSavedMapVersionUsingAsync(layer.StorageLayerId, mapKey);
        var appItemId = await CreateSavedAppDependingOnAsync(mapItemId, appKey);

        using var blockedService = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/services/{_serviceName}");
        blockedService.StatusCode.Should().Be(HttpStatusCode.Conflict, await blockedService.Content.ReadAsStringAsync());

        using var blockedMap = await _client.DeleteAsync($"/api/v1/studio/maps/{mapItemId:D}");
        var blockedMapPayload = await blockedMap.Content.ReadAsStringAsync();
        blockedMap.StatusCode.Should().Be(HttpStatusCode.Conflict, blockedMapPayload);
        blockedMapPayload.Should().Contain(appKey);

        using var deleteApp = await _client.DeleteAsync($"/api/v1/studio/apps/{appItemId:D}");
        deleteApp.StatusCode.Should().Be(HttpStatusCode.OK, await deleteApp.Content.ReadAsStringAsync());

        using var deleteMap = await _client.DeleteAsync($"/api/v1/studio/maps/{mapItemId:D}");
        deleteMap.StatusCode.Should().Be(HttpStatusCode.OK, await deleteMap.Content.ReadAsStringAsync());

        using var deleteMissing = await _client.DeleteAsync($"/api/v1/studio/maps/{mapItemId:D}");
        deleteMissing.StatusCode.Should().Be(HttpStatusCode.NotFound, await deleteMissing.Content.ReadAsStringAsync());

        using var deleteService = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/services/{_serviceName}");
        deleteService.StatusCode.Should().Be(HttpStatusCode.OK, await deleteService.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/layers/{storageLayerId}")]
    public async Task DeleteLayer_Unknown_Returns404()
    {
        using var response = await _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}/layers/987654321");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Delete)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/services/{serviceName}")]
    public async Task DeleteService_LargeManagedFeatureSet_ReturnsFastEnqueuesBackgroundCleanupAndIsIdempotentOnRetry()
    {
        var layer = await PublishLayerAsync(BuildDeleteGuardPublishRequest("Large service delete"));
        _layerId = layer.StorageLayerId;
        await SeedManagedFeatureRowsAsync(layer.StorageLayerId, 6000);

        using var firstDelete = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/services/{_serviceName}");
        var firstPayload = await firstDelete.Content.ReadAsStringAsync();
        firstDelete.StatusCode.Should().Be(HttpStatusCode.OK, firstPayload);
        var deleted = JsonSerializer.Deserialize<ApiResponse<LayerDeletionResult>>(firstPayload, _jsonOptions)!.Data!;
        deleted.PendingFeatureCleanupLayerIds.Should().Equal(layer.StorageLayerId);
        deleted.FeatureCleanupJobId.Should().NotBeNullOrWhiteSpace();
        deleted.FeatureCleanupStatusUrl.Should().Be($"/api/v1/admin/jobs/{deleted.FeatureCleanupJobId}");
        using var cleanupStatus = await _client.GetAsync(deleted.FeatureCleanupStatusUrl);
        cleanupStatus.StatusCode.Should().NotBe(HttpStatusCode.NotFound, "the status URL names the admin jobs route");

        using var items = await _client.GetAsync($"/ogc/features/collections/{layer.StorageLayerId}/items?f=json");
        items.StatusCode.Should().Be(HttpStatusCode.NotFound, await items.Content.ReadAsStringAsync());

        using var retryDelete = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/services/{_serviceName}");
        var retryPayload = await retryDelete.Content.ReadAsStringAsync();
        retryDelete.StatusCode.Should().Be(HttpStatusCode.OK, retryPayload);
        var retried = JsonSerializer.Deserialize<ApiResponse<LayerDeletionResult>>(retryPayload, _jsonOptions)!.Data!;
        retried.FeatureCleanupJobId.Should().Be(deleted.FeatureCleanupJobId);

        (await WaitForFeatureCleanupAsync(layer.StorageLayerId)).Should().Be(
            0, "the background cleanup job should delete all orphaned managed feature rows");
    }

    private async Task<string> SeedMirroredLayerStyleAsync(int storageLayerId)
    {
        var mirroredStyleId = FormattableString.Invariant($"style-layer-{storageLayerId}");
        await using var styleConn = new Npgsql.NpgsqlConnection(_fixture.Postgres.ConnectionString);
        await styleConn.OpenAsync();
        await using var seedStyle = new Npgsql.NpgsqlCommand("""
            INSERT INTO honua.styles (style_id, title, maplibre_style)
            VALUES (@styleId, 'Mirrored style', '{"version":8,"sources":{},"layers":[]}'::jsonb)
            ON CONFLICT (style_id) DO NOTHING;
            INSERT INTO honua.layer_style_refs (layer_id, style_id, ordinal)
            VALUES (@layerId, @styleId, 0)
            ON CONFLICT (layer_id, style_id) DO NOTHING;
            """, styleConn);
        seedStyle.Parameters.AddWithValue("@styleId", mirroredStyleId);
        seedStyle.Parameters.AddWithValue("@layerId", storageLayerId);
        await seedStyle.ExecuteNonQueryAsync();
        return mirroredStyleId;
    }

    private async Task<long> CountStylesAsync(string styleId)
    {
        await using var verifyConn = new Npgsql.NpgsqlConnection(_fixture.Postgres.ConnectionString);
        await verifyConn.OpenAsync();
        await using var checkStyle = new Npgsql.NpgsqlCommand(
            "SELECT COUNT(*) FROM honua.styles WHERE style_id = @styleId", verifyConn);
        checkStyle.Parameters.AddWithValue("@styleId", styleId);
        return Convert.ToInt64(await checkStyle.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task SeedManagedFeatureRowsAsync(int storageLayerId, int rowCount)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var seed = new Npgsql.NpgsqlCommand("""
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT @layerId, ST_SetSRID(ST_MakePoint(-122.4 + (g * 0.00001), 37.7 + (g * 0.00001)), 4326), '{}'::jsonb
            FROM generate_series(1, @rowCount) AS g;
            """, connection);
        seed.Parameters.AddWithValue("@layerId", storageLayerId);
        seed.Parameters.AddWithValue("@rowCount", rowCount);
        await seed.ExecuteNonQueryAsync();
    }

    private async Task<long> WaitForFeatureCleanupAsync(int storageLayerId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        long remaining = -1;
        while (DateTimeOffset.UtcNow < deadline)
        {
            remaining = await GetCanonicalSnapshotCountAsync(storageLayerId);
            if (remaining == 0)
            {
                break;
            }

            await Task.Delay(150);
        }

        return remaining;
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/layers/{storageLayerId}")]
    [Endpoint("DELETE /api/v1/admin/connections/{id}/services/{serviceName}")]
    public async Task DeleteLayerAndService_WhenAdminNotExemptFromApproval_FiresDestructiveCatalogApprovalGate()
    {
        var approvalOptions = _fixture.Services.GetRequiredService<IOptions<OperatorApprovalOptions>>().Value;
        var previousExempt = approvalOptions.AdminExemptFromApproval;
        var previousDestructive = approvalOptions.DestructiveActionsRequireApproval;
        approvalOptions.AdminExemptFromApproval = false;
        approvalOptions.DestructiveActionsRequireApproval = true;
        try
        {
            using var layerResponse = await _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}/layers/987654321");
            var layerBody = await layerResponse.Content.ReadAsStringAsync();
            layerResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden, layerBody);
            layerBody.Should().Contain("operator.destructive.catalog");
            layerBody.Should().Contain("destructive-action-requires-approval");

            using var serviceResponse = await _client.DeleteAsync($"/api/v1/admin/connections/{_connectionId}/services/{_serviceName}");
            var serviceBody = await serviceResponse.Content.ReadAsStringAsync();
            serviceResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden, serviceBody);
            serviceBody.Should().Contain("operator.destructive.catalog");
        }
        finally
        {
            approvalOptions.AdminExemptFromApproval = previousExempt;
            approvalOptions.DestructiveActionsRequireApproval = previousDestructive;
        }
    }

    private async Task<Guid> CreateMapDraftUsingAsync(int storageLayerId, string packageKey)
    {
        using var scope = _fixture.Services.CreateScope();
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var resourceIds = snapshot.Graph.StorageBindings
            .Where(candidate => candidate.StorageLayerId == storageLayerId)
            .Select(candidate => candidate.ResourceId)
            .ToHashSet(StringComparer.Ordinal);
        var publication = snapshot.Graph.Publications.First(candidate =>
            resourceIds.Contains(candidate.ResourceId) && candidate.ServiceId is not null && candidate.LayerIndex is not null);
        var sourceId = StudioCatalogSourceIdentity.Create(publication.ServiceId!, publication.LayerIndex!.Value);
        var itemId = Guid.NewGuid();
        await scope.ServiceProvider.GetRequiredService<IStudioPackageStore>().CreateDraftAsync(new StudioPackageDraft
        {
            DraftId = Guid.NewGuid(),
            ItemId = itemId,
            PackageKey = packageKey,
            Family = StudioPackageFamily.Map,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Envelope = new StudioPackageEnvelope
            {
                Family = StudioPackageFamily.Map,
                SchemaVersion = "1.0",
                Body = JsonSerializer.SerializeToElement(new { layers = new[] { new { sourceId } } })
            }
        });
        return itemId;
    }

    private async Task<Guid> CreateSavedMapVersionUsingAsync(int storageLayerId, string packageKey)
    {
        var itemId = await CreateMapDraftUsingAsync(storageLayerId, packageKey);
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IStudioPackageStore>();
        var drafts = await store.ListDraftsAsync(new StudioPackageDraftQuery { SearchTerm = packageKey });
        var draft = drafts.Items.Single(candidate => candidate.ItemId == itemId);
        _ = await store.CreateVersionAsync(draft, "Initial map version", "tester");
        _ = await store.DeleteDraftAsync(draft.DraftId);
        return itemId;
    }

    private async Task<Guid> CreateSavedAppDependingOnAsync(Guid mapItemId, string packageKey)
    {
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IStudioPackageStore>();
        var draft = await store.CreateDraftAsync(new StudioPackageDraft
        {
            DraftId = Guid.NewGuid(),
            ItemId = Guid.NewGuid(),
            PackageKey = packageKey,
            Family = StudioPackageFamily.App,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Envelope = new StudioPackageEnvelope
            {
                Family = StudioPackageFamily.App,
                SchemaVersion = "1.0",
                Dependencies =
                [
                    new StudioPackageDependency
                    {
                        Kind = "map",
                        Ref = mapItemId.ToString("D"),
                    }
                ],
                Body = JsonSerializer.SerializeToElement(new { mapId = mapItemId.ToString("D") })
            }
        });
        _ = await store.CreateVersionAsync(draft, "Initial app version", "tester");
        _ = await store.DeleteDraftAsync(draft.DraftId);
        return draft.ItemId;
    }
}
