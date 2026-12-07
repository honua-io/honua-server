// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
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

        using var deleteLayer = await _client.DeleteAsync(
            $"/api/v1/admin/connections/{_connectionId}/layers/{layer.StorageLayerId}");
        var payload = await deleteLayer.Content.ReadAsStringAsync();
        deleteLayer.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        var deleted = JsonSerializer.Deserialize<ApiResponse<LayerDeletionResult>>(payload, _jsonOptions)!.Data!;
        deleted.DeletedStorageLayerIds.Should().Equal(layer.StorageLayerId);
        deleted.ServiceNames.Should().Equal(_serviceName);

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
        conflict.Data!.References.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new LayerReference { Kind = "map", Id = itemId.ToString("D"), Name = packageKey });
        await AssertPublishedCollectionServesSeedRowOnlyAsync(layer.StorageLayerId);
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
}
