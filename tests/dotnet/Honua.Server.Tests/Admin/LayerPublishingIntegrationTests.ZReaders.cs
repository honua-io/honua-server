// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const double SurveyedHeight = 100;

    public static TheoryData<string> ZStorageModes() => ["source", "managed"];

    [IntegrationTheory]
    [MemberData(nameof(ZStorageModes))]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.OgcApiFeatures, TestProtocols.FeatureServer, TestProtocols.ODataV4, TestProtocols.Wfs20, TestProtocols.Stac)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /odata/Layers({layerId})/Features({featureId})")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /stac/collections/{collectionId}/items/{itemId}")]
    public async Task PointZLayer_EveryReader_CarriesTheHeight(string storageMode)
    {
        var layer = await PublishPointZLayerAsync(storageMode);
        var collection = layer.StorageLayerId;
        var featureId = await FirstFeatureIdAsync(collection);

        await AssertGeoJsonHeightAsync($"/ogc/features/collections/{collection}/items/{featureId}?f=json", "geometry");
        await AssertGeoJsonHeightAsync($"/ogc/features/collections/{collection}/items?f=json&limit=1", "features", 0, "geometry");
        await AssertGeoJsonHeightAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?where=1%3D1&outFields=*&f=geojson", "features", 0, "geometry");
        await AssertGeoJsonHeightAsync($"/odata/Layers({collection})/Features({featureId})", "Geometry");
        await AssertGeoJsonHeightAsync($"/stac/collections/{collection}/items/{featureId}", "geometry");

        var typeName = Uri.EscapeDataString(await GetAdvertisedWfsTypeNameAsync(collection));
        var getFeature = $"/wfs?service=WFS&version=2.0.0&request=GetFeature&typeNames={typeName}";
        await AssertGeoJsonHeightAsync(getFeature + "&outputFormat=application/json", "features", 0, "geometry");
        var gml = await _client.GetStringAsync(getFeature);
        gml.Should().Contain("srsDimension=\"3\"").And.Contain(" 100</gml:pos>", gml);

        var csv = await _client.GetStringAsync($"/ogc/features/collections/{collection}/items?f=csv");
        csv.Should().Contain("21.3,100", "the CSV geometry carries the height: " + csv);
        var wfsCsv = await _client.GetStringAsync(getFeature + "&outputFormat=text/csv");
        wfsCsv.Should().Contain("21.3,100", "the WFS CSV geometry carries the height: " + wfsCsv);
    }

    private async Task AssertGeoJsonHeightAsync(string path, params object[] geometryPath)
    {
        using var document = await GetJsonAsync(path);
        var geometry = document.RootElement;
        foreach (var step in geometryPath)
        {
            geometry = step is int index ? geometry[index] : geometry.GetProperty((string)step);
        }

        var position = geometry.GetProperty("coordinates");
        position.GetArrayLength().Should().Be(3, $"{path} returned {geometry.GetRawText()}");
        position[2].GetDouble().Should().Be(SurveyedHeight, path);
    }

    private async Task<string> FirstFeatureIdAsync(int collection)
    {
        using var items = await GetJsonAsync($"/ogc/features/collections/{collection}/items?f=json&limit=1");
        var id = items.RootElement.GetProperty("features")[0].GetProperty("id");
        return id.ValueKind == JsonValueKind.Number ? id.GetInt64().ToString(CultureInfo.InvariantCulture) : id.GetString()!;
    }

    private async Task<PublishedLayerSummary> PublishPointZLayerAsync(string storageMode)
    {
        await UseServerFeatureStoreConnectionAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"DROP TABLE IF EXISTS public.{_tableName}; "
            + $"CREATE TABLE public.{_tableName} (id integer PRIMARY KEY, name text NOT NULL, geom geometry(PointZ, 4326) NOT NULL); "
            + $"INSERT INTO public.{_tableName} VALUES (4, 'well', ST_GeomFromText('POINT Z (-157.8 21.3 100)', 4326));");
        var layer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Layer {_tableName}",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            HasZ = true,
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNameFields,
            Enabled = true,
            StorageMode = storageMode,
        });
        TrackPublishedLayer(layer);
        return layer;
    }
}
