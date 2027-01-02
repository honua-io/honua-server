// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerReplicationTests
{
    [IntegrationTest]
    [Operation(Operations.UnRegisterReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/unRegisterReplica")]
    public async Task UnRegisterReplica_AfterLayerUnpublished_SucceedsAndRemovesReplica()
    {
        var replicaId = await CreateMultiLayerReplicaAsync("UnpublishLayerUnregisterTest", "0,1");
        var initial = _fixture.GetCurrentV2GraphSnapshot();
        var provider = _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>();
        try
        {
            UnpublishLayer(provider, initial, publicLayerId: 1);
            await AssertUnregisterRemovesReplicaAsync(replicaId);
        }
        finally
        {
            provider.SetGraph(
                initial.Graph with { Revision = _fixture.GetCurrentV2GraphSnapshot().Graph.Revision + 1 },
                schema: _fixture.MetadataGraphSchema);
        }
    }

    private async Task<string> CreateMultiLayerReplicaAsync(string replicaName, string layers)
    {
        var createPayload = JsonSerializer.Serialize(new { replicaName, layers, f = "json" });
        using var createContent = new StringContent(createPayload, Encoding.UTF8, "application/json");
        var createResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/createReplica",
            createContent);
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var createDoc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        return createDoc.RootElement.GetProperty("replicaID").GetString()!;
    }

    private void UnpublishLayer(
        TestMetadataV2GraphProvider provider,
        MetadataV2GraphSnapshot initial,
        int publicLayerId)
    {
        var service = initial.Index.ServicesByName[WebAppFixture.TestServiceId];
        var target = initial.PublicationsForService(service.Metadata.Id)
            .First(publication => (publication.LayerIndex ?? initial.ResolveStorageLayerId(publication, initial.ResolveResource(publication))) == publicLayerId);
        var unpublished = initial.Graph with
        {
            Revision = initial.Graph.Revision + 1,
            Layers = initial.Graph.Layers
                .Select(layer => layer.Metadata.Id == target.Metadata.Id ? layer with { IsRoutable = false } : layer)
                .ToImmutableArray()
        };
        provider.SetGraph(unpublished, schema: _fixture.MetadataGraphSchema);
    }

    private async Task AssertUnregisterRemovesReplicaAsync(string replicaId)
    {
        var payload = JsonSerializer.Serialize(new { replicaID = replicaId, f = "json" });
        using var payloadContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/unRegisterReplica",
            payloadContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        var store = _fixture.Services.GetRequiredService<IReplicaStore>();
        (await store.GetAsync(replicaId)).Should().BeNull();
    }
}
