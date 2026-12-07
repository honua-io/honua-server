// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const double StoredElevation = 42;
    private const double StoredMeasure = 7;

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
        (await ReadManagedOrdinatesAsync(objectId)).Z.Should().Be(StoredElevation);

        var flat = await ApplyGeometryUpdateAsync(objectId, """{"x":2,"y":2}""");
        flat.GetProperty("success").GetBoolean().Should().BeFalse(flat.GetRawText());
        flat.GetProperty("error").GetProperty("description").GetString().Should().Contain("z");
        (await ReadManagedOrdinatesAsync(objectId)).Z.Should().Be(StoredElevation);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Query)]
    [Operation(Operations.Update)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_GeoServicesClientOnZmLayer_KeepsStoredZAndM()
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ALTER COLUMN geom TYPE geometry(PointZM,4326) "
            + $"USING ST_SetSRID(ST_MakePoint(ST_X(geom), ST_Y(geom), {StoredElevation}, {StoredMeasure}), 4326)");
        TrackPublishedLayer(await PublishLayerAsync(ElevatedLayerRequest(ElevatedLayerStorage.EditableCopy)));

        // A GeoServices client asks for each dimension the layer says it has.
        var layer = await ReadLayerDocumentAsync();
        var feature = await QueryFirstFeatureAsync(
            (HasDimension(layer, "hasZ") ? "&returnZ=true" : string.Empty) + (HasDimension(layer, "hasM") ? "&returnM=true" : string.Empty));
        var objectId = feature.GetProperty("attributes").GetProperty("id").GetInt64();

        var echoed = await ApplyGeometryUpdateAsync(objectId, feature.GetProperty("geometry").GetRawText());

        echoed.GetProperty("success").GetBoolean().Should().BeTrue(echoed.GetRawText());
        (await ReadManagedOrdinatesAsync(objectId)).Should().Be(((double?)StoredElevation, (double?)StoredMeasure));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task PublishLayer_TwoDimensionalSourceWithHasZAndHasM_ManagedKeepsFlagsAndSourceBackedRefuses()
    {
        var sourceBackedRequest = TwoDimensionalPointRequest($"Source2D {_serviceName}", "source");
        using var sourceResponse = await _client.PostAsJsonAsync(
            $"/api/v1/admin/connections/{_connectionId}/layers",
            sourceBackedRequest);
        sourceResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var managedRequest = TwoDimensionalPointRequest(
            $"ManagedZM {_serviceName}",
            "managed",
            ["Query", "Create", "Update", "Delete"]);
        TrackPublishedLayer(await PublishLayerAsync(managedRequest));

        var layer = await ReadLayerDocumentAsync();
        HasDimension(layer, "hasZ").Should().BeTrue();
        HasDimension(layer, "hasM").Should().BeTrue();
    }

    private PublishLayerRequest TwoDimensionalPointRequest(
        string layerName,
        string storageMode,
        string[]? capabilities = null)
    {
        return new()
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = layerName,
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            StorageMode = storageMode,
            Capabilities = capabilities,
            HasZ = true,
            HasM = true
        };
    }

    private static bool HasDimension(JsonElement layer, string flag)
        => layer.TryGetProperty(flag, out var value) && value.GetBoolean();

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

    // The editable copy's public id is the store's objectid; its attribute document holds no copy of it.
    private async Task<(double? Z, double? M)> ReadManagedOrdinatesAsync(long objectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ST_Z(geometry), ST_M(geometry) FROM "{_fixture.CurrentSchema}".features
            WHERE layer_id = @layerId AND objectid = @objectId
            """;
        command.Parameters.AddWithValue("layerId", _layerId!.Value);
        command.Parameters.AddWithValue("objectId", objectId);
        await using var reader = await command.ExecuteReaderAsync();
        reader.Read().Should().BeTrue("the edited feature is stored under its public id");
        return (reader.IsDBNull(0) ? null : reader.GetDouble(0), reader.IsDBNull(1) ? null : reader.GetDouble(1));
    }

    private enum ElevatedLayerStorage
    {
        SourceTable,
        EditableCopy,
    }
}
