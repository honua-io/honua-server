// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AdminLayerAuthoringEndpointsTests
{
    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(null)]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/relationships")]
    public async Task PutRelationships_IdUsedByAnotherLayerOfTheService_IsRefusedAndServiceStaysReadable(int? sharedId)
    {
        PrepareRelationshipBatchGraph();
        using var client = _fixture.CreateAdminClient();
        using (var first = await PutRelationshipAsync(client, 0, OriginRelationship(relatedLayer: 1, sharedId)))
        {
            first.Be200Ok();
        }

        var before = _fixture.GetCurrentV2GraphSnapshot();
        using (var second = await PutRelationshipAsync(client, 1, OriginRelationship(relatedLayer: 2, sharedId)))
        {
            second.Be400BadRequest();
            (await second.Content.ReadAsStringAsync()).Should().Contain("GeoServices relationship id").And.Contain("is free");
        }

        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before.Etag);
        await AssertServiceListsRelationshipsAsync(client, 1);

        using (var retried = await PutRelationshipAsync(client, 1, OriginRelationship(relatedLayer: 2, 1)))
        {
            retried.Be200Ok();
        }

        await AssertServiceListsRelationshipsAsync(client, 2);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    public async Task PutRelationships_ReciprocalSideWithTheSameId_IsAccepted()
    {
        PrepareRelationshipBatchGraph();
        using var client = _fixture.CreateAdminClient();
        using (var origin = await PutRelationshipAsync(client, 0, OriginRelationship(relatedLayer: 1, 0)))
        {
            origin.Be200Ok();
        }

        using (var destination = await PutRelationshipAsync(client, 1, new LayerRelationshipUpdateItem
        {
            Id = "reciprocal",
            Name = "To layer 0",
            RelatedStorageLayerId = 0,
            OriginField = "objectid",
            DestinationField = "objectid",
            Role = "destination",
            GeoServicesRelationshipId = 0,
        }))
        {
            destination.Be200Ok();
        }

        await AssertServiceListsRelationshipsAsync(client, 1);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/relationships/batch")]
    public async Task PutRelationshipBatch_TwoLayersWithTheSameId_IsRejectedWithoutMutation()
    {
        PrepareRelationshipBatchGraph();
        await AssertBatchRejectedWithoutMutationAsync(new LayerRelationshipBatchUpdateRequest
        {
            Layers =
            [
                new LayerRelationshipBatchUpdateItem { StorageLayerId = 0, Relationships = [OriginRelationship(relatedLayer: 1, 0)] },
                new LayerRelationshipBatchUpdateItem { StorageLayerId = 1, Relationships = [OriginRelationship(relatedLayer: 2, 0)] },
            ],
        });
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    public async Task PutRelationships_ServiceAlreadyHasASharedId_OpensAndAllowsUnrelatedEditsAndTheRepair()
    {
        using var client = _fixture.CreateAdminClient();
        await StoreSharedRelationshipIdAsync(client);

        using (var root = await client.GetAsync("/rest/services/test/FeatureServer?f=json"))
        using (var body = JsonDocument.Parse(await root.Content.ReadAsStringAsync()))
        {
            body.RootElement.TryGetProperty("error", out var error).Should().BeFalse($"the service must still open, not return {error}");
            body.RootElement.GetProperty("layers").GetArrayLength().Should().Be(3);
        }

        using (var unrelated = await PutRelationshipAsync(client, 2, OriginRelationship(relatedLayer: 0, 5)))
        {
            unrelated.Be200Ok();
        }

        using (var rename = await PutRelationshipAsync(client, 1, OriginRelationship(relatedLayer: 2, 0, "renamed")))
        {
            rename.Be200Ok();
        }

        using (var repair = await PutRelationshipAsync(client, 1, OriginRelationship(relatedLayer: 2, 1)))
        {
            repair.Be200Ok();
        }

        await AssertServiceListsRelationshipsAsync(client, 3);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    public async Task PutRelationships_ServiceAlreadyHasASharedId_RefusesFurtherClashes()
    {
        using var client = _fixture.CreateAdminClient();
        await StoreSharedRelationshipIdAsync(client);

        using (var anotherClash = await PutRelationshipAsync(client, 0, OriginRelationship(relatedLayer: 2, 0)))
        {
            anotherClash.Be400BadRequest();
        }

        using (var duplicate = await PutRelationshipAsync(client, 1,
            OriginRelationship(relatedLayer: 2, 0), OriginRelationship(relatedLayer: 2, 0, "duplicate")))
        {
            duplicate.Be400BadRequest();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    public async Task PutRelationships_ServiceWithoutFeatureServer_AllowsASharedId()
    {
        PrepareRelationshipBatchGraph();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        SetRelationshipBatchGraph(graph with
        {
            Services = [.. graph.Services.Select(service => service with { Protocols = [ServiceProtocols.Wfs20] })],
        });
        using var client = _fixture.CreateAdminClient();

        using var first = await PutRelationshipAsync(client, 0, OriginRelationship(relatedLayer: 1, 0));
        using var second = await PutRelationshipAsync(client, 1, OriginRelationship(relatedLayer: 2, 0));

        first.Be200Ok();
        second.Be200Ok();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task PutProtocols_EnablingFeatureServerOnServiceWithSharedId_IsRefusedWith400()
    {
        using var client = _fixture.CreateAdminClient();
        await StoreSharedRelationshipIdAsync(client);
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        SetRelationshipBatchGraph(graph with
        {
            Services = [.. graph.Services.Select(service => service with { Protocols = [ServiceProtocols.Wfs20] })],
        });

        using var content = new StringContent(
            """{"enabledProtocols":["Wfs20","FeatureServer"]}""",
            System.Text.Encoding.UTF8,
            "application/json");
        using var response = await client.PutAsync("/api/v1/admin/services/test/protocols", content);

        response.Be400BadRequest();
        (await response.Content.ReadAsStringAsync()).Should().Contain("GeoServices relationship id").And.Contain("is free");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task PutProtocols_AddingUnrelatedProtocolWhenFeatureServerAlreadyHasSharedId_IsAllowed()
    {
        using var client = _fixture.CreateAdminClient();
        await StoreSharedRelationshipIdAsync(client);
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        SetRelationshipBatchGraph(graph with
        {
            Services = [.. graph.Services.Select(service =>
                string.Equals(service.Metadata.Name, "test", StringComparison.OrdinalIgnoreCase)
                    ? service with { Protocols = [ServiceProtocols.FeatureServer] }
                    : service)],
        });

        using var content = new StringContent(
            """{"enabledProtocols":["FeatureServer","Wms"]}""",
            System.Text.Encoding.UTF8,
            "application/json");
        using var response = await client.PutAsync("/api/v1/admin/services/test/protocols", content);

        response.Be200Ok();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    public async Task PutLayerProtocols_EnablingFeatureServerOnLayerWithSharedId_IsRefusedWith400()
    {
        using var client = _fixture.CreateAdminClient();
        await StoreSharedRelationshipIdAsync(client);
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        SetRelationshipBatchGraph(graph with
        {
            Publications = [.. graph.Publications.Select(publication => publication.LayerIndex == 1
                ? publication with { DisabledProtocols = [ServiceProtocols.FeatureServer] }
                : publication)],
        });

        using var content = new StringContent(
            """{"disabledProtocols":[]}""",
            System.Text.Encoding.UTF8,
            "application/json");
        using var response = await client.PutAsync("/api/v1/admin/services/test/layers/1/protocols", content);

        response.Be400BadRequest();
        (await response.Content.ReadAsStringAsync()).Should().Contain("GeoServices relationship id").And.Contain("is free");
    }

    [IntegrationTheory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/relationships")]
    public async Task PutRelationships_EditingOneSideOfAReciprocalPair_UpdatesTheOtherSide(int editedLayer, int otherLayer)
    {
        PrepareRelationshipBatchGraph();
        using var client = _fixture.CreateAdminClient();
        foreach (var layer in new[] { 0, 1 })
        {
            using var stored = await PutRelationshipAsync(client, layer, new PairSide(layer).ToUpdate());
            stored.Be200Ok();
        }

        using (var edited = await PutRelationshipAsync(
            client, editedLayer, (new PairSide(editedLayer) with { OwnField = "category", Cardinality = "one-to-one" }).ToUpdate()))
        {
            edited.Be200Ok();
        }

        var other = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesById[$"res-layer-{otherLayer}"].Relationships
            .Should().ContainSingle().Subject;
        other.Id.Should().Be($"side-{otherLayer}-7");
        other.Name.Should().Be($"From layer {otherLayer}");
        other.GeoServicesRelationshipId.Should().Be(7);
        other.OriginField.Should().Be("objectid");
        other.DestinationField.Should().Be("category");
        other.Cardinality.Should().Be("one-to-one");
        await AssertServiceListsRelationshipsAsync(client, 1);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    public async Task PutRelationships_EditingOneOfTwoPairsOnTheSameKeys_LeavesTheOtherPairAlone()
    {
        PrepareRelationshipBatchGraph();
        using var client = _fixture.CreateAdminClient();
        foreach (var layer in new[] { 0, 1 })
        {
            using var stored = await PutRelationshipAsync(client, layer,
                new PairSide(layer).ToUpdate(), new PairSide(layer, 8).ToUpdate());
            stored.Be200Ok();
        }

        using var edited = await PutRelationshipAsync(client, 0,
            (new PairSide(0) with { OwnField = "category" }).ToUpdate(), new PairSide(0, 8).ToUpdate());

        edited.Be200Ok();
        _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesById["res-layer-1"].Relationships
            .Select(relationship => (relationship.GeoServicesRelationshipId, relationship.DestinationField))
            .Should().Equal((7, "category"), (8, "objectid"));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    public async Task PutRelationships_SwappingTheIdsOfTwoPairs_SwapsThemOnTheOtherLayer()
    {
        PrepareRelationshipBatchGraph();
        using var client = _fixture.CreateAdminClient();
        foreach (var layer in new[] { 0, 1 })
        {
            using var stored = await PutRelationshipAsync(client, layer,
                new PairSide(layer).ToUpdate(), new PairSide(layer, 8).ToUpdate());
            stored.Be200Ok();
        }

        using var edited = await PutRelationshipAsync(client, 0,
            (new PairSide(0) with { GeoServicesId = 8 }).ToUpdate(),
            (new PairSide(0, 8) with { GeoServicesId = 7 }).ToUpdate());

        edited.Be200Ok();
        _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesById["res-layer-1"].Relationships
            .Select(relationship => (relationship.Id, relationship.GeoServicesRelationshipId))
            .Should().Equal(("side-1-7", 8), ("side-1-8", 7));
        await AssertServiceListsRelationshipsAsync(client, 2);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/relationships")]
    public async Task PutRelationships_OtherLayerUsesTheOldIdTwice_ChangesOnlyTheEditedLayer()
    {
        PrepareRelationshipBatchGraph();
        using var client = _fixture.CreateAdminClient();
        foreach (var layer in new[] { 0, 1 })
        {
            using var stored = await PutRelationshipAsync(client, layer,
                new PairSide(layer).ToUpdate(), new PairSide(layer, 8).ToUpdate());
            stored.Be200Ok();
        }

        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        SetRelationshipBatchGraph(graph with
        {
            Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == "res-layer-1"
                ? resource with
                {
                    Relationships = [.. resource.Relationships.Select(static relationship => relationship with { GeoServicesRelationshipId = 7 })]
                }
                : resource)]
        });

        using var edited = await PutRelationshipAsync(client, 0,
            (new PairSide(0) with { GeoServicesId = 5 }).ToUpdate(),
            new PairSide(0, 8).ToUpdate());

        edited.Be200Ok();
        _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesById["res-layer-1"].Relationships
            .Select(static relationship => relationship.GeoServicesRelationshipId).Should().Equal(7, 7);
    }

    private sealed record PairSide(int Layer, int PairNumber = 7)
    {
        public string OwnField { get; init; } = "objectid";

        public string Cardinality { get; init; } = "one-to-many";

        public int GeoServicesId { get; init; } = PairNumber;

        public LayerRelationshipUpdateItem ToUpdate() => new()
        {
            Id = $"side-{Layer}-{PairNumber}",
            Name = $"From layer {Layer}",
            RelatedStorageLayerId = 1 - Layer,
            OriginField = OwnField,
            DestinationField = "objectid",
            Role = Layer == 0 ? "origin" : "destination",
            Cardinality = Cardinality,
            GeoServicesRelationshipId = GeoServicesId,
        };
    }

    // Layers 0 and 1 both hold relationship id 0, as a graph saved before the ids were checked can.
    private async Task StoreSharedRelationshipIdAsync(HttpClient client)
    {
        PrepareRelationshipBatchGraph();
        using (var first = await PutRelationshipAsync(client, 0, OriginRelationship(relatedLayer: 1, 0)))
        {
            first.Be200Ok();
        }

        var saved = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var stored = saved.Resources.Single(resource => resource.Metadata.Id == "res-layer-0").Relationships[0];
        SetRelationshipBatchGraph(saved with
        {
            Resources = [.. saved.Resources.Select(resource => resource.Metadata.Id == "res-layer-1"
                ? resource with { Relationships = [stored with { RelatedResourceId = "res-layer-2" }] }
                : resource)],
        });
    }

    private static LayerRelationshipUpdateItem OriginRelationship(
        int relatedLayer, int? geoServicesId, string id = "relationship") => new()
        {
            Id = id,
            Name = $"To layer {relatedLayer}",
            RelatedStorageLayerId = relatedLayer,
            OriginField = "objectid",
            DestinationField = "objectid",
            Role = "origin",
            Cardinality = "one-to-many",
            GeoServicesRelationshipId = geoServicesId,
        };

    private static async Task<HttpResponseMessage> PutRelationshipAsync(HttpClient client, int layerId, params LayerRelationshipUpdateItem[] items)
    {
        using var content = JsonContent.Create(
            new LayerRelationshipUpdateRequest { Relationships = items },
            LayerAuthoringJsonContext.Default.LayerRelationshipUpdateRequest);
        return await client.PutAsync($"/api/v1/admin/metadata/layers/{layerId}/relationships", content);
    }

    private static async Task AssertServiceListsRelationshipsAsync(HttpClient client, int expected)
    {
        foreach (var suffix in new[] { "", "/relationships" })
        {
            using var response = await client.GetAsync($"/rest/services/test/FeatureServer{suffix}?f=json");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            body.RootElement.TryGetProperty("error", out var error).Should().BeFalse($"'{suffix}' returned {error}");
            body.RootElement.GetProperty("relationships").GetArrayLength().Should().Be(expected);
        }
    }
}
