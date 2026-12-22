// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.ProviderSmoke.Tests;

internal static class ProviderSmokeProtocolChecks
{
    internal static async Task AssertFeatureServerWhereAsync(HttpClient client)
    {
        var response = await client.GetAsync(
            $"/rest/services/{ProviderSmokeGraph.ServiceName}/FeatureServer/{ProviderSmokeGraph.LayerId}/query" +
            $"?where={Uri.EscapeDataString("type='commercial'")}&outFields=*&f=json");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();

        features.Should().HaveCount(ProviderSmokeData.CommercialCount);
        foreach (var feature in features)
        {
            feature.GetProperty("attributes").GetProperty("type").GetString().Should().Be("commercial");
        }
    }

    internal static async Task AssertFeatureServerBboxAsync(HttpClient client)
    {
        var (west, south, east, north) = ProviderSmokeData.NarrowBbox;
        var response = await client.GetAsync(
            $"/rest/services/{ProviderSmokeGraph.ServiceName}/FeatureServer/{ProviderSmokeGraph.LayerId}/query" +
            $"?where=1%3D1&geometry={west},{south},{east},{north}&geometryType=esriGeometryEnvelope" +
            "&inSR=4326&spatialRel=esriSpatialRelIntersects&outFields=*&f=json");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();

        features.Should().HaveCount(ProviderSmokeData.NarrowBboxCount);
    }

    internal static async Task AssertOgcFeaturesItemsAsync(HttpClient client)
    {
        var response = await client.GetAsync($"/ogc/features/collections/{ProviderSmokeGraph.LayerId}/items");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(ProviderSmokeData.Parcels.Count);
    }

    internal static async Task AssertODataFeaturesAsync(HttpClient client)
    {
        var response = await client.GetAsync($"/odata/Features({ProviderSmokeGraph.LayerId})");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("value").GetArrayLength().Should().Be(ProviderSmokeData.Parcels.Count);
    }

    internal static async Task AssertOgcFeaturesCql2FilterAsync(HttpClient client)
    {
        var filter = "type = 'commercial'";
        var response = await client.GetAsync(
            $"/ogc/features/collections/{ProviderSmokeGraph.LayerId}/items?filter={Uri.EscapeDataString(filter)}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();

        features.Should().HaveCount(ProviderSmokeData.CommercialCount);
        foreach (var feature in features)
        {
            feature.GetProperty("properties").GetProperty("type").GetString().Should().Be("commercial");
        }
    }

    internal static async Task AssertODataFilterAsync(HttpClient client)
    {
        var filter = "type eq 'commercial'";
        var response = await client.GetAsync(
            $"/odata/Features({ProviderSmokeGraph.LayerId})?$filter={Uri.EscapeDataString(filter)}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        var features = document.RootElement.GetProperty("value").EnumerateArray().ToArray();

        features.Should().HaveCount(ProviderSmokeData.CommercialCount);
        foreach (var feature in features)
        {
            var attrs = Honua.TestKit.Helpers.ODataTestHelpers.ParseAttributes(feature);
            attrs.GetProperty("type").GetString().Should().Be("commercial");
        }
    }

    internal static async Task AssertTileJsonAsync(HttpClient client)
    {
        var response = await client.GetAsync($"/tiles/{ProviderSmokeGraph.LayerId}/tile.json");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("tilejson").GetString().Should().NotBeNullOrWhiteSpace();
        document.RootElement.GetProperty("tiles").ValueKind.Should().Be(JsonValueKind.Array);
        document.RootElement.GetProperty("tiles").GetArrayLength().Should().BeGreaterThan(0);
        document.RootElement.GetProperty("bounds").ValueKind.Should().Be(JsonValueKind.Array);
        document.RootElement.GetProperty("bounds").GetArrayLength().Should().Be(4);
    }

    internal static async Task AssertRasterTileAsync(HttpClient client)
    {
        var response = await client.GetAsync(
            $"/ogc/tiles/collections/{ProviderSmokeGraph.LayerId}/tiles/WorldCRS84Quad/0/0/0?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        bytes.Should().StartWith([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    }
}
