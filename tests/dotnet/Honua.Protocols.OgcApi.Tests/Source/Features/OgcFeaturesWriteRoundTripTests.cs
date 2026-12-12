// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcFeaturesWriteRoundTripTests(EditableLayerRoundTrip roundTrip)
    : IClassFixture<EditableLayerRoundTrip>, IDisposable
{
    private readonly HttpClient _client = roundTrip.Host.CreateAdminClient();
    private readonly PublishedEditableLayer _layer = roundTrip.Layer;

    public void Dispose() => _client.Dispose();

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update, Operations.Delete)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task CreateReplaceDelete_ReadsBackAndRecordsTheCatalogLayerId()
    {
        var items = $"/ogc/features/collections/{_layer.CatalogLayerId}/items";

        using var addedFeature = GeoJson(Feature("added"));
        using var created = await _client.PostAsync(items, addedFeature);
        var createdPayload = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.Created, createdPayload);
        using var createdFeature = JsonDocument.Parse(createdPayload);
        var featureId = createdFeature.RootElement.GetProperty("id").ToString();
        (await ReadNameAsync($"{items}/{featureId}")).Should().Be("added");

        using var updatedFeature = GeoJson(Feature("updated"));
        using var replaced = await _client.PutAsync($"{items}/{featureId}", updatedFeature);
        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        (await ReadNameAsync($"{items}/{featureId}")).Should().Be("updated");

        using var deleted = await _client.DeleteAsync($"{items}/{featureId}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        using var missing = await _client.GetAsync($"{items}/{featureId}");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var outbox = await roundTrip.ReadOutboxAsync(long.Parse(featureId, System.Globalization.CultureInfo.InvariantCulture));
        outbox.Select(row => row.Operation).Should().Equal("create", "update", "delete");
        outbox.Should().OnlyContain(row => row.LayerId == _layer.CatalogLayerId && row.JoinedChangeLogLayerId == _layer.CatalogLayerId);
    }

    private static string Feature(string name)
        => $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[-157.81,21.31]},"properties":{"name":"{{{name}}}"}}""";

    private static StringContent GeoJson(string feature) => new(feature, Encoding.UTF8, "application/geo+json");

    private async Task<string?> ReadNameAsync(string itemUrl)
    {
        using var item = JsonDocument.Parse(await _client.GetStringAsync(itemUrl));
        return item.RootElement.GetProperty("properties").GetProperty("name").GetString();
    }
}
