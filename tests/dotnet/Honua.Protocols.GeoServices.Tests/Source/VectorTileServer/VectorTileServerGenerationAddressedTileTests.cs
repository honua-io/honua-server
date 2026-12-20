// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VectorTileServer;

// Advertised tile URLs carry the layer's generation; an edit moves them to a new address.
[Collection("Database")]
[Protocol(TestProtocols.VectorTileServer)]
public sealed class VectorTileServerGenerationAddressedTileTests : IAsyncLifetime
{
    private const string Service = "/rest/services/" + WebAppFixture.TestServiceId + "/VectorTileServer";

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer")]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}")]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [Endpoint("GET /api/styles/{layerId}.json")]
    public async Task AdvertisedTileUrls_AfterAnEdit_MoveToTheNewGeneration()
    {
        var before = await AdvertisedGenerationsAsync();
        before.Distinct().Should().ContainSingle("the service document, the styles and the layer TileJSON name one generation");

        await AddFeatureAsync();

        // The committed prefix the generation follows settles once writers still in flight finish.
        var after = await AdvertisedGenerationsAsync();
        for (var attempt = 0; attempt < 50 && (after.Distinct().Count() > 1 || after.Contains(before[0])); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            after = await AdvertisedGenerationsAsync();
        }

        after.Distinct().Should().ContainSingle();
        after[0].Should().NotBe(before[0]);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task AdvertisedTileUrls_Requested_AreServed()
    {
        using var metadata = await ReadJsonAsync($"{Service}?f=json");
        using var tileJson = await ReadJsonAsync($"/tiles/{WebAppFixture.TestLayerId}/tile.json");
        var vectorTileServerTemplate = $"{Service}/{metadata.RootElement.GetProperty("tiles")[0].GetString()}";
        var layerTemplate = new Uri(tileJson.RootElement.GetProperty("tiles")[0].GetString()!).GetComponents(
            UriComponents.PathAndQuery, UriFormat.Unescaped);

        foreach (var template in new[] { vectorTileServerTemplate, layerTemplate })
        {
            using var tile = await _fixture.Client.GetAsync(template.Replace("{z}", "0", StringComparison.Ordinal)
                .Replace("{x}", "0", StringComparison.Ordinal).Replace("{y}", "0", StringComparison.Ordinal));
            var bytes = await tile.Content.ReadAsByteArrayAsync();
            tile.StatusCode.Should().Be(HttpStatusCode.OK, template);
            tile.Content.Headers.ContentType?.MediaType.Should().Be("application/vnd.mapbox-vector-tile", template);
            bytes.Should().NotBeEmpty(template);
        }
    }

    private async Task<string[]> AdvertisedGenerationsAsync()
    {
        using var metadata = await ReadJsonAsync($"{Service}?f=json");
        using var style = await ReadJsonAsync($"{Service}/resources/styles/root.json");
        using var tileJson = await ReadJsonAsync($"/tiles/{WebAppFixture.TestLayerId}/tile.json");
        using var layerStyle = await ReadJsonAsync(new Uri(tileJson.RootElement.GetProperty("style").GetString()!).PathAndQuery);
        return
        [
            Generation(metadata.RootElement.GetProperty("tiles")[0].GetString()!),
            Generation(FirstSourceTile(style)),
            Generation(tileJson.RootElement.GetProperty("tiles")[0].GetString()!),
            Generation(FirstSourceTile(layerStyle)),
        ];
    }

    private static string FirstSourceTile(JsonDocument style)
        => style.RootElement.GetProperty("sources").EnumerateObject().First().Value.GetProperty("tiles")[0].GetString()!;

    private static string Generation(string tileUrl)
    {
        var query = tileUrl[(tileUrl.IndexOf('?', StringComparison.Ordinal) + 1)..];
        return query.Split('&').Single(pair => pair.StartsWith("g=", StringComparison.Ordinal))[2..];
    }

    private async Task<JsonDocument> ReadJsonAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return JsonDocument.Parse(content);
    }

    private async Task AddFeatureAsync()
    {
        var request = new ApplyEditsRequest
        {
            Adds =
            [
                new GeoServicesFeature
                {
                    Attributes = new Dictionary<string, object?> { ["name"] = "Generation probe" },
                    Geometry = new GeoServicesGeometry { X = -157.85, Y = 21.30 },
                },
            ],
        };
        using var content = new StringContent(
            JsonSerializer.Serialize(request, FeatureServerJsonContext.Default.ApplyEditsRequest), Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/applyEdits", content);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("addResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(body);
    }
}
