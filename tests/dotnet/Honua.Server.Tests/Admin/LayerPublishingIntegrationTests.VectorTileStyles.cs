// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string FirstLayerColor = "#c51b7d";
    private const string SecondLayerColor = "#4d9221";

    private const string CatalogStyleColor = "#878787";

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.VectorTileServer)]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}")]
    public async Task VectorTileRootStyle_PublishedLayersWithSavedStyles_ServesEverySavedStyle()
    {
        var firstName = $"first-{Guid.NewGuid():N}";
        var secondName = $"second-{Guid.NewGuid():N}";
        var first = await PublishStyledLayerAsync(PointLayer(firstName, _tableName, "id"), FirstLayerColor);
        TrackPublishedLayer(first);
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        snapshot.Index.ResourcesByStorageLayerId[first.StorageLayerId].Metadata.Id.Should().NotBe(firstName);

        (await ReadRootStyleColorsAsync()).Should().Equal(("layer", FirstLayerColor));

        await CreateNonCanonicalIdSourceAsync();
        await PublishStyledLayerAsync(PointLayer(secondName, _nonCanonicalIdTableName, "fid"), SecondLayerColor);

        (await ReadRootStyleColorsAsync()).Should().Equal((firstName, FirstLayerColor), (secondName, SecondLayerColor));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.VectorTileServer)]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}")]
    public async Task VectorTileRootStyle_CatalogStyleNamedLikeTheLayer_ServesTheStyleSavedForTheLayer()
    {
        var layerName = $"named-{Guid.NewGuid():N}";
        var layer = await PublishStyledLayerAsync(PointLayer(layerName, _tableName, "id"), FirstLayerColor);
        TrackPublishedLayer(layer);
        using var content = JsonContent.Create(
            await ReadSavedStyleAsync(layer, CatalogStyleColor), new MediaTypeHeaderValue("application/vnd.mapbox.style+json"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles") { Content = content };
        request.Headers.Add("X-Style-Id", layerName);
        using var response = await _client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());

        (await ReadRootStyleColorsAsync()).Should().Equal(("layer", FirstLayerColor));
    }

    private PublishLayerRequest PointLayer(string layerName, string table, string primaryKey) => new()
    {
        Schema = _schema,
        Table = table,
        LayerName = layerName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        PrimaryKey = primaryKey,
        Fields = [primaryKey, "name"],
        ServiceName = _serviceName,
        Enabled = true,
    };

    private async Task<PublishedLayerSummary> PublishStyledLayerAsync(PublishLayerRequest request, string color)
    {
        var layer = await PublishLayerAsync(request);
        using var content = JsonContent.Create(new { mapLibreStyle = await ReadSavedStyleAsync(layer, color) });
        using var response = await _client.PutAsync(StyleRoute(layer), content);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return layer;
    }

    private static string StyleRoute(PublishedLayerSummary layer)
        => $"/api/v1/admin/metadata/layers/{layer.StorageLayerId}/style";

    private async Task<JsonNode> ReadSavedStyleAsync(PublishedLayerSummary layer, string color)
    {
        var saved = JsonNode.Parse(await _client.GetStringAsync(StyleRoute(layer)))!["data"]!["mapLibreStyle"]!.DeepClone();
        saved["layers"]![0]!["paint"]!["circle-color"] = color;
        return saved;
    }

    private async Task<(string SourceLayer, string Color)[]> ReadRootStyleColorsAsync()
    {
        using var style = JsonDocument.Parse(await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/VectorTileServer/resources/styles/root.json"));
        return [.. style.RootElement.GetProperty("layers").EnumerateArray().Select(static layer => (
            layer.GetProperty("source-layer").GetString()!,
            layer.GetProperty("paint").GetProperty("circle-color").GetString()!))];
    }
}
