// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task FeatureServerQuery_KeyGainsRowWithoutValueAfterPublish_FailsNamingTheKey()
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ADD COLUMN parcel_no integer; UPDATE public.{_tableName} SET parcel_no = id;");
        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Layer {_tableName}",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "parcel_no",
            Fields = ["parcel_no", "name", "population"],
            ServiceName = _serviceName,
            Enabled = true
        }));
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"INSERT INTO public.{_tableName} (name, population, geom) VALUES ('Unkeyed feature', 1, ST_SetSRID(ST_Point(2, 2), 4326));");

        using var response = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?where=1%3D1&outFields=*&f=json");
        var body = await response.Content.ReadAsStringAsync();

        body.Should().Contain("\"code\":502").And.Contain("parcel_no").And.Contain("no value in the key column");
    }
}
