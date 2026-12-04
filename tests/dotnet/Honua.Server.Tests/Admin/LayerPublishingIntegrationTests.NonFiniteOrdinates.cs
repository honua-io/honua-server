// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData("ST_GeomFromText('MULTIPOLYGON(((-157.75 21.3,NaN 21.3,-157.72 21.4,-157.75 21.3)))', 4326)")]
    [InlineData("ST_Multi(ST_MakePolygon(ST_MakeLine(ARRAY[ST_MakePoint(-157.75, 21.3), ST_MakePoint('Infinity'::float8, 21.3), ST_MakePoint(-157.72, 21.4), ST_MakePoint(-157.75, 21.3)])))")]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Mvt)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task ReadLayerWithOneNonFiniteRow_EveryFormat_ServesThatFeatureWithoutGeometry(string brokenGeometry)
    {
        var table = $"non_finite_{Guid.NewGuid():N}";
        try
        {
            await CreateSquareTableAsync(table, 4326);
            TrackPublishedLayer(await PublishLayerAsync(SquareLayerRequest(table, 4326)));
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                INSERT INTO public.{table} VALUES
                    (2, 'broken', ST_SetSRID({brokenGeometry}, 4326)),
                    (3, 'second', ST_GeomFromText('MULTIPOLYGON(((-157.7 21.3,-157.6 21.3,-157.6 21.4,-157.7 21.3)))', 4326));
                """);
            await AssertFeatureServerServesBrokenRowWithoutGeometryAsync(_layerIndex!.Value);
            await AssertOgcAndTilesServeEveryRowAsync();
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private async Task AssertFeatureServerServesBrokenRowWithoutGeometryAsync(int layerIndex)
    {
        using (var query = await GetJsonAsync(FeatureServerQuery(layerIndex, "where=1%3D1&outFields=id&orderByFields=id")))
        {
            var features = query.RootElement.GetProperty("features");
            features.GetArrayLength().Should().Be(3);
            features[1].TryGetProperty("geometry", out var missing);
            missing.ValueKind.Should().BeOneOf([JsonValueKind.Null, JsonValueKind.Undefined], "the broken row is served without geometry");
            features[2].GetProperty("geometry").GetProperty("rings").GetArrayLength().Should().Be(1);
        }

        using (var extent = await GetJsonAsync(FeatureServerQuery(layerIndex, "where=1%3D1&returnExtentOnly=true")))
        {
            extent.RootElement.GetProperty("extent").GetProperty("xmax").GetDouble().Should().BeApproximately(-157.6, 0.000001);
        }

        using var geoJson = await GetJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{layerIndex}/query?f=geojson&where=1%3D1");
        geoJson.RootElement.GetProperty("features").GetArrayLength().Should().Be(3);
    }

    private async Task AssertOgcAndTilesServeEveryRowAsync()
    {
        var items = await GetStringOkAsync($"/ogc/features/collections/{_layerId}/items?f=json");
        items.Should().NotContain("NaN").And.NotContain("Infinity");
        JsonDocument.Parse(items).RootElement.GetProperty("features").GetArrayLength().Should().Be(3);

        await GetStringOkAsync($"/ogc/features/collections/{_layerId}/items?f=gml");
        await GetStringOkAsync($"/tiles/{_layerId}/0/0/0.mvt");
    }

    private async Task<string> GetStringOkAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {payload}");
        return payload;
    }
}
