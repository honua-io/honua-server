// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
[Collection("Database")]
public sealed class OgcFeaturesIdempotencyTests : IClassFixture<OgcFeaturesAuthorizationTestsFixture>
{
    private const string AdminApiKey = "test-ogc-admin-key";
    private readonly WebAppFixture _fixture;

    public OgcFeaturesIdempotencyTests(OgcFeaturesAuthorizationTestsFixture fixture)
    {
        _fixture = fixture.App;
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WithSameIdempotencyKey_ReplaysFirstResultAndCreatesOneRow()
    {
        using var client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminApiKey));
        var name = $"Idempotent-{Guid.NewGuid():N}";
        var key = $"ogc-idem-{Guid.NewGuid():N}";
        var path = $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items";

        using var first = await PostItemAsync(client, new ItemPostRequest { Path = path, Name = name, Key = key });
        using var replay = await PostItemAsync(client, new ItemPostRequest { Path = path, Name = name, Key = key });

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        replay.StatusCode.Should().Be(HttpStatusCode.Created);
        replay.Headers.Location.Should().Be(first.Headers.Location);
        replay.Headers.ETag.Should().Be(first.Headers.ETag);
        (await replay.Content.ReadAsStringAsync()).Should().Be(await first.Content.ReadAsStringAsync());
        (await CountItemsNamedAsync(client, path, name)).Should().Be(1);

        using var conflict = await PostItemAsync(client, new ItemPostRequest { Path = path, Name = name + "-other", Key = key });
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CountItemsNamedAsync(client, path, name + "-other")).Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateFeature_WithBlankIdempotencyKey_ReturnsBadRequest()
    {
        using var client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminApiKey));
        var path = $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items";

        using var response = await PostItemAsync(client, new ItemPostRequest { Path = path, Name = $"Blank-{Guid.NewGuid():N}", Key = "   " });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private sealed class ItemPostRequest
    {
        public required string Path { get; init; }
        public required string Name { get; init; }
        public required string Key { get; init; }
    }

    private static Task<HttpResponseMessage> PostItemAsync(HttpClient client, ItemPostRequest spec)
    {
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Geometry = new SimpleGeoJsonGeometry { Type = "Point", CoordinatesJson = "[-122.4194, 37.7749]" },
            Properties = new Dictionary<string, object?> { ["name"] = spec.Name }
        };
        var json = JsonSerializer.Serialize(feature, OgcJsonContext.Default.GeoJsonFeature);
        var request = new HttpRequestMessage(HttpMethod.Post, spec.Path)
        {
            Content = new StringContent(json, Encoding.UTF8, MediaTypes.GeoJson)
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", spec.Key);
        return client.SendAsync(request);
    }

    private static async Task<int> CountItemsNamedAsync(HttpClient client, string path, string name)
    {
        using var response = await client.GetAsync($"{path}?limit=1000");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("features").EnumerateArray()
            .Count(f => f.GetProperty("properties").TryGetProperty("name", out var value)
                && value.GetString() == name);
    }
}
