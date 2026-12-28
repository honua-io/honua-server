// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Styling;

public sealed partial class OgcStylesEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetStylesheet_StoredTrue_ReturnsStandaloneStyleWithoutRewritingOrInjectingGlyphs()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = $"stored-view-{Guid.NewGuid():N}";
        var tileTemplate = $"/tiles/{WebAppFixture.TestLayerId}/{{z}}/{{x}}/{{y}}.mvt";
        await CreateStandaloneStyleWithPayloadAsync(client, styleId, BuildUnresolvedLabelStyle(tileTemplate));

        using var servedDoc = JsonDocument.Parse(await client.GetStringAsync($"/ogc/styles/{styleId}"));
        servedDoc.RootElement.TryGetProperty("glyphs", out _).Should().BeTrue();
        servedDoc.RootElement.GetProperty("sources").GetProperty("s").GetProperty("tiles")[0].GetString()
            .Should().StartWith("http");

        using var storedDoc = JsonDocument.Parse(await client.GetStringAsync($"/ogc/styles/{styleId}?stored=true"));
        storedDoc.RootElement.TryGetProperty("glyphs", out _).Should().BeFalse();
        var storedSource = storedDoc.RootElement.GetProperty("sources").GetProperty("s");
        storedSource.GetProperty("tiles")[0].GetString().Should().Be(tileTemplate);
        storedSource.GetProperty("minzoom").GetInt32().Should().Be(0);
        storedSource.GetProperty("maxzoom").GetInt32().Should().Be(22);

        (await client.GetAsync($"/ogc/styles/{styleId}?stored=maybe")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var sldRequest = new HttpRequestMessage(HttpMethod.Get, $"/ogc/styles/{styleId}?stored=true");
        sldRequest.Headers.Accept.Add(MediaTypeWithQualityHeaderValue.Parse(Sld10MediaType));
        (await client.SendAsync(sldRequest)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static async Task CreateStandaloneStyleWithPayloadAsync(HttpClient client, string styleId, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, GlStyleMediaType);
        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles") { Content = content };
        createRequest.Headers.TryAddWithoutValidation("X-Style-Id", styleId);
        (await client.SendAsync(createRequest)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static string BuildUnresolvedLabelStyle(string tileTemplate) => new JsonObject
    {
        ["version"] = 8,
        ["sources"] = new JsonObject
        {
            ["s"] = new JsonObject
            {
                ["type"] = "vector",
                ["tiles"] = new JsonArray(tileTemplate),
                ["minzoom"] = 0,
                ["maxzoom"] = 22
            }
        },
        ["layers"] = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "labels",
                ["type"] = "symbol",
                ["source"] = "s",
                ["source-layer"] = "default",
                ["layout"] = new JsonObject { ["text-field"] = "{name}" }
            }
        }
    }.ToJsonString();
}
