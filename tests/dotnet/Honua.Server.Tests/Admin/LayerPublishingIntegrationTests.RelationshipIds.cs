// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData("layers/{layerId}/enabled")]
    [InlineData("layers/enabled")]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/connections/{id}/layers/{storageLayerId}/enabled")]
    [Endpoint("PUT /api/v1/admin/connections/{id}/layers/enabled")]
    public async Task EnableLayer_RelationshipIdUsedTwiceInTheService_IsRefusedUntilTheIdsDiffer(string path)
    {
        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = "Relationship ids",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            Enabled = false
        }));
        var route = $"/api/v1/admin/connections/{_connectionId}/{path.Replace("{layerId}", $"{_layerId}", StringComparison.Ordinal)}?serviceName={_serviceName}";

        await StoreSelfRelationshipsWithIdZeroAsync();
        using (var refused = await EnableAsync(route))
        {
            var body = await refused.Content.ReadAsStringAsync();
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("GeoServices relationship id 0").And.Contain("1 is free");
        }

        using (var repaired = await _client.PutAsync(
            $"/api/v1/admin/metadata/layers/{_layerId}/relationships",
            JsonContent.Create(
                new LayerRelationshipUpdateRequest { Relationships = [SelfRelationshipUpdate("name", 0), SelfRelationshipUpdate("population", 1)] },
                options: _jsonOptions)))
        {
            repaired.StatusCode.Should().Be(HttpStatusCode.OK, await repaired.Content.ReadAsStringAsync());
        }

        using var enabled = await EnableAsync(route);
        enabled.StatusCode.Should().Be(HttpStatusCode.OK, await enabled.Content.ReadAsStringAsync());
    }

    private Task<HttpResponseMessage> EnableAsync(string route)
        => _client.PutAsync(route, JsonContent.Create(new LayerEnabledRequest { Enabled = true }, options: _jsonOptions));

    private Task StoreSelfRelationshipsWithIdZeroAsync()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var resourceId = graph.StorageBindings.Single(binding => binding.StorageLayerId == _layerId).ResourceId;
        return SaveMetadataGraphAsync(graph with
        {
            Revision = graph.Revision + 1,
            Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == resourceId
                ? resource with
                {
                    Relationships = [SelfRelationship(resourceId, "name"), SelfRelationship(resourceId, "population")]
                }
                : resource)]
        });
    }

    private static MetadataV2Relationship SelfRelationship(string resourceId, string field) => new()
    {
        Id = $"same-{field}",
        Name = $"Same {field}",
        RelatedResourceId = resourceId,
        Role = "origin",
        OriginField = field,
        DestinationField = field,
        GeoServicesRelationshipId = 0
    };

    private LayerRelationshipUpdateItem SelfRelationshipUpdate(string field, int geoServicesId) => new()
    {
        Id = $"same-{field}",
        Name = $"Same {field}",
        RelatedStorageLayerId = _layerId!.Value,
        Role = "origin",
        Cardinality = "one-to-many",
        OriginField = field,
        DestinationField = field,
        GeoServicesRelationshipId = geoServicesId
    };
}
