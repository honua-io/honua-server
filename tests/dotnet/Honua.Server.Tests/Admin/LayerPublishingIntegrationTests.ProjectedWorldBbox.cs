// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string WorldPolygon = "POLYGON((-180 -90,180 -90,180 90,-180 90,-180 -90))";
    private const string WebMercatorWorld = "-20037508,-20037508,20037508,20037508";
    private const string WakeCountySquare = "POLYGON((-78.8 35.7,-78.6 35.7,-78.6 35.85,-78.8 35.85,-78.8 35.7))";
    private const string OahuSquare = "POLYGON((-158.0 21.3,-157.8 21.3,-157.8 21.45,-158.0 21.45,-158.0 21.3))";

    // One county-sized square per storage CRS: Wake County in NC State Plane (US feet) and Oahu in
    // UTM zone 4N. Each lies far inside its CRS area of use, while the boxes clients send when zoomed
    // out reach the poles and the far side of the globe.
    public static TheoryData<int, string> ProjectedStorageSquares() => new()
    {
        { 2264, WakeCountySquare },
        { 26904, OahuSquare },
    };

    [IntegrationTheory]
    [MemberData(nameof(ProjectedStorageSquares))]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.OgcApiFeatures, TestProtocols.FeatureServer, TestProtocols.ODataV4, TestProtocols.Wfs20, TestProtocols.Stac)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /odata/Layers({layerId})/Features/$count")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /stac/search")]
    public async Task ProjectedStorage_WorldAndHemisphereBoxes_MatchTheFeatureOnEveryReader(int storageSrid, string squareWkt)
    {
        var layer = await PublishProjectedSquareAsync(storageSrid, squareWkt);
        var collection = layer.StorageLayerId;
        var index = layer.ServiceLayerIndex!.Value;

        foreach (var bbox in new[] { "-180,-90,180,90", "-179,-89,179,89", "-180,0,0,90" })
        {
            (await OgcNumberMatchedAsync($"bbox={bbox}")).Should().Be(1, $"OGC bbox {bbox}");
            (await FeatureServerCountAsync(index, $"geometry={bbox}&geometryType=esriGeometryEnvelope&inSR=4326"))
                .Should().Be(1, $"GeoServices envelope {bbox}");
        }

        (await OgcNumberMatchedAsync(
            $"bbox={WebMercatorWorld}&bbox-crs={Uri.EscapeDataString("http://www.opengis.net/def/crs/EPSG/0/3857")}"))
            .Should().Be(1, "a Web Mercator world box");
        (await FeatureServerCountAsync(index, $"geometry={WebMercatorWorld}&geometryType=esriGeometryEnvelope&inSR=3857"))
            .Should().Be(1, "a Web Mercator world envelope");

        var odataFilter = Uri.EscapeDataString($"geo.intersects(Geometry,geography'SRID=4326;{WorldPolygon}')");
        (await _client.GetStringAsync($"/odata/Layers({collection})/Features/$count?$filter={odataFilter}"))
            .Trim().Should().Be("1", "an OData world polygon");

        var typeName = Uri.EscapeDataString(await GetAdvertisedWfsTypeNameAsync(collection));
        var hits = await _client.GetStringAsync(
            $"/wfs?service=WFS&version=2.0.0&request=GetFeature&typeNames={typeName}&resultType=hits"
            + $"&bbox=-90,-180,90,180,{Uri.EscapeDataString("urn:ogc:def:crs:EPSG::4326")}");
        hits.Should().Contain("numberMatched=\"1\"", "a WFS world box");

        using (var stac = await GetJsonAsync($"/stac/search?collections={collection}&bbox=-180,-90,180,90"))
        {
            stac.RootElement.GetProperty("features").GetArrayLength().Should().Be(1, "a STAC world search");
        }

        async Task<int> OgcNumberMatchedAsync(string query)
        {
            using var items = await GetJsonAsync($"/ogc/features/collections/{collection}/items?f=json&limit=1&{query}");
            return items.RootElement.GetProperty("numberMatched").GetInt32();
        }
    }

    [IntegrationTheory]
    [MemberData(nameof(ProjectedStorageSquares))]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Grpc, TestProtocols.Mcp)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task ProjectedStorage_WorldBox_MatchesTheFeatureOverGrpcAndMcp(int storageSrid, string squareWkt)
    {
        var layer = await PublishProjectedSquareAsync(storageSrid, squareWkt);
        var index = layer.ServiceLayerIndex!.Value;

        using (var grpc = LayerGrpcClient.Create(_fixture))
        {
            (await grpc.CountIntersectingAsync(_serviceName, index, ProtoGeometry(WorldPolygon), 4326))
                .Should().Be(1, "a gRPC world polygon");
            (await grpc.CountIntersectingAsync(
                _serviceName, index, ProtoGeometry("POLYGON((-180 0,0 0,0 90,-180 90,-180 0))"), 4326))
                .Should().Be(1, "a gRPC hemisphere polygon");
        }

        var arguments = new JsonObject
        {
            ["serviceId"] = _serviceName,
            ["serviceLayerIndex"] = index,
            ["bbox"] = JsonNode.Parse("[-180,-90,180,90]"),
            ["returnCountOnly"] = true,
        };
        var body = "{\"jsonrpc\":\"2.0\",\"id\":\"world-box\",\"method\":\"tools/call\","
            + "\"params\":{\"name\":\"honua_query_features\",\"arguments\":" + arguments.ToJsonString() + "}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _client.SendAsync(request);
        var payload = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(payload);
        var result = document.RootElement.GetProperty("result");
        (result.TryGetProperty("isError", out var isError) && isError.GetBoolean()).Should().BeFalse(payload);
        result.GetProperty("structuredContent").GetProperty("count").GetInt64().Should().Be(1, payload);
    }

    [IntegrationTheory]
    [MemberData(nameof(ProjectedStorageSquares))]
    [Operation(Operations.GetTile)]
    [Protocol(TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task ProjectedStorage_ZoomedOutRenders_DrawTheFeature(int storageSrid, string squareWkt)
    {
        await PublishProjectedSquareAsync(storageSrid, squareWkt);

        foreach (var tile in new[] { "TILEMATRIX=0&TILEROW=0&TILECOL=0", "TILEMATRIX=1&TILEROW=0&TILECOL=0" })
        {
            var image = await GetImageAsync(
                $"/rest/services/{_serviceName}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0"
                + $"&LAYER={_serviceName}:Layer_{_tableName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad&{tile}");
            CountDrawnPixels(image).Should().BePositive($"WMTS {tile}");
        }

        var world = await GetImageAsync(
            $"/rest/services/{_serviceName}/MapServer/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326"
            + $"&size=512,256&format=png32&transparent=true&layers=show:{_layerIndex}&f=image");
        CountDrawnPixels(world).Should().BePositive("a MapServer world export");
    }

    private async Task<int> FeatureServerCountAsync(int layerIndex, string query)
    {
        using var count = await GetJsonAsync(FeatureServerQuery(layerIndex, $"where=1%3D1&returnCountOnly=true&{query}"));
        return count.RootElement.GetProperty("count").GetInt32();
    }

    private async Task<PublishedLayerSummary> PublishProjectedSquareAsync(int storageSrid, string squareWkt)
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(string.Create(CultureInfo.InvariantCulture, $"""
            DROP TABLE IF EXISTS public.{_tableName};
            CREATE TABLE public.{_tableName} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom geometry(MultiPolygon, {storageSrid}) NOT NULL);
            INSERT INTO public.{_tableName} VALUES
                (1, 'county', ST_Multi(ST_Transform(ST_GeomFromText('{squareWkt}', 4326), {storageSrid})));
            """));
        var layer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Layer {_tableName}",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "MultiPolygon",
            Srid = storageSrid,
            PrimaryKey = "id",
            Fields = _idNameFields,
            Enabled = true,
        });
        TrackPublishedLayer(layer);
        return layer;
    }
}
