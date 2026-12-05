// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures, TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task QuerySourceLayer_PublishedColumnDroppedAtTheSource_NamesTheLayerAndColumnInEachProtocol()
    {
        var layer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = "Drifted parcels",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            StorageMode = "source",
            Enabled = true
        });
        TrackPublishedLayer(layer);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{_tableName} DROP COLUMN population;");

        using var ogc = await _client.GetAsync($"/ogc/features/collections/{_layerId}/items?f=json&limit=10");
        using var geoServices = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&where=1%3D1&outFields=*");

        var ogcPayload = await ogc.Content.ReadAsStringAsync();
        ogc.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError, ogcPayload);
        ogc.StatusCode.Should().NotBe(HttpStatusCode.OK, ogcPayload);
        ogcPayload.Should().Contain("Drifted parcels").And.Contain("population");
        var geoServicesPayload = await geoServices.Content.ReadAsStringAsync();
        geoServicesPayload.Should().Contain("\"error\"").And.Contain("Drifted parcels").And.Contain("population");
    }
}
