// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const double StoredElevation = 42;

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task PublishLayer_TypedZColumnWithoutDimensionFlags_AdvertisesZAndServesIt()
    {
        await ConvertSeedTableToElevatedPointsAsync("geometry(PointZ,4326)");

        await AssertPublishedLayerAdvertisesZAsync();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task PublishLayer_UntypedZColumnWithoutDimensionFlags_AdvertisesZAndServesIt()
    {
        await ConvertSeedTableToElevatedPointsAsync("geometry");
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ADD CONSTRAINT enforce_srid_geom CHECK (ST_SRID(geom) = 4326)");

        await AssertPublishedLayerAdvertisesZAsync();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_GeoServicesClientOnZLayer_KeepsStoredZAndRefusesTwoDimensionalUpdate()
    {
        await ConvertSeedTableToElevatedPointsAsync("geometry(PointZ,4326)");
        TrackPublishedLayer(await PublishLayerAsync(ElevatedLayerRequest(ElevatedLayerStorage.EditableCopy)));

        // A GeoServices client asks for z only when the layer says it has z.
        var layer = await ReadLayerDocumentAsync();
        var clientAsksForZ = layer.TryGetProperty("hasZ", out var hasZ) && hasZ.GetBoolean();
        layer.TryGetProperty("enableZDefaults", out _).Should().BeFalse(
            "the server refuses z-less geometry instead of inventing an elevation");
        var feature = clientAsksForZ ? await QueryFirstFeatureWithZAsync() : await QueryFirstFeatureAsync();
        var objectId = feature.GetProperty("attributes").GetProperty("id").GetInt64();
        var geometry = feature.GetProperty("geometry");

        var echoed = await ApplyGeometryUpdateAsync(objectId, geometry.GetRawText());
        echoed.GetProperty("success").GetBoolean().Should().BeTrue(echoed.GetRawText());
        (await ReadManagedElevationAsync(objectId)).Should().Be(StoredElevation);

        var flat = await ApplyGeometryUpdateAsync(objectId, """{"x":2,"y":2}""");
        flat.GetProperty("success").GetBoolean().Should().BeFalse(flat.GetRawText());
        flat.GetProperty("error").GetProperty("description").GetString().Should().Contain("z");
        (await ReadManagedElevationAsync(objectId)).Should().Be(StoredElevation);
    }

    private async Task AssertPublishedLayerAdvertisesZAsync()
    {
        TrackPublishedLayer(await PublishLayerAsync(ElevatedLayerRequest()));

        var layer = await ReadLayerDocumentAsync();
        layer.GetProperty("hasZ").GetBoolean().Should().BeTrue();
        (await QueryFirstFeatureWithZAsync()).GetProperty("geometry").GetProperty("z").GetDouble().Should().Be(StoredElevation);
        _fixture.GetCurrentV2GraphSnapshot().Graph.Resources
            .Single(resource => resource.Metadata.Name == $"Elevated {_serviceName}")
            .Display!.HasZ.Should().BeTrue();
    }

    private PublishLayerRequest ElevatedLayerRequest(ElevatedLayerStorage storage = ElevatedLayerStorage.SourceTable) => new()
    {
        Schema = _schema,
        Table = _tableName,
        LayerName = $"Elevated {_serviceName}",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        Srid = 4326,
        PrimaryKey = "id",
        Fields = _idNamePopulationFields,
        CreateEditableCopy = storage == ElevatedLayerStorage.EditableCopy
    };

    private async Task ConvertSeedTableToElevatedPointsAsync(string columnType)
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ALTER COLUMN geom TYPE {columnType} "
            + $"USING ST_SetSRID(ST_MakePoint(ST_X(geom), ST_Y(geom), {StoredElevation}), 4326)");
    }

    private async Task<JsonElement> ReadLayerDocumentAsync()
    {
        var payload = await _client.GetStringAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }

    private Task<JsonElement> QueryFirstFeatureAsync() => QueryFirstFeatureAsync(string.Empty);

    private Task<JsonElement> QueryFirstFeatureWithZAsync() => QueryFirstFeatureAsync("&returnZ=true");

    private async Task<JsonElement> QueryFirstFeatureAsync(string extraParameters)
    {
        var payload = await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&where=1%3D1&outFields=*"
            + $"&returnGeometry=true{extraParameters}");
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("features")[0].Clone();
    }

    private async Task<JsonElement> ApplyGeometryUpdateAsync(long objectId, string geometry)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["updates"] = $$"""[{"attributes":{"id":{{objectId}}},"geometry":{{geometry}}}]""",
            ["rollbackOnFailure"] = "true"
        });
        using var response = await _client.PostAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/applyEdits", form);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("updateResults")[0].Clone();
    }

    private async Task<double?> ReadManagedElevationAsync(long objectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ST_Z(geometry) FROM "{_fixture.CurrentSchema}".features
            WHERE layer_id = @layerId AND (attributes ->> 'id')::bigint = @objectId
            """;
        command.Parameters.AddWithValue("layerId", _layerId!.Value);
        command.Parameters.AddWithValue("objectId", objectId);
        return await command.ExecuteScalarAsync() is double z ? z : null;
    }

    private enum ElevatedLayerStorage
    {
        SourceTable,
        EditableCopy,
    }
}
