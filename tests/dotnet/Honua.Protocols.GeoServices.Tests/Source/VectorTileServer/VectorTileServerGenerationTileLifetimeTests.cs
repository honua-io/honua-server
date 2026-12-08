// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VectorTileServer;

// An anonymous tile request at the advertised generation is what a CDN stores for a day.
[Collection("Database")]
[Protocol(TestProtocols.VectorTileServer)]
public sealed class VectorTileServerGenerationTileLifetimeTests : IAsyncLifetime
{
    private const string Service = "/rest/services/" + WebAppFixture.TestServiceId + "/VectorTileServer";
    private const int OrdinaryTileSharedMaxAge = 300;
    private const int GenerationTileSharedMaxAge = 86_400;

    private readonly WebAppFixture _fixture = new WebAppFixture().ConfigureWebHost(builder =>
    {
        builder.UseSetting("HONUA_DEV_AUTH", "false");
        builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
    });

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        var policy = new AccessPolicy { AllowAnonymous = true };
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, accessPolicy: policy);
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, accessPolicy: policy);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    public async Task VectorTileServerTile_AtTheAdvertisedGeneration_IsKeptLongAtTheCdn()
    {
        using var client = _fixture.CreateClient();
        var template = await AdvertisedTemplateAsync(client);

        (await SharedMaxAgeAsync(client, $"{Service}/{ZoomZero(template)}")).Should().Be(GenerationTileSharedMaxAge);
        (await SharedMaxAgeAsync(client, $"{Service}/tile/0/0/0.pbf?g=0-0")).Should().Be(OrdinaryTileSharedMaxAge);
        (await SharedMaxAgeAsync(client, $"{Service}/tile/0/0/0.pbf")).Should().Be(OrdinaryTileSharedMaxAge);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task LayerTile_AtTheAdvertisedGeneration_IsKeptLongAtTheCdn()
    {
        using var client = _fixture.CreateClient();
        using var tileJson = await client.GetAsync($"/tiles/{WebAppFixture.TestLayerId}/tile.json");
        using var document = JsonDocument.Parse(await tileJson.Content.ReadAsStringAsync());
        var template = new Uri(document.RootElement.GetProperty("tiles")[0].GetString()!).PathAndQuery;

        (await SharedMaxAgeAsync(client, ZoomZero(Uri.UnescapeDataString(template)))).Should().Be(GenerationTileSharedMaxAge);
        (await SharedMaxAgeAsync(client, $"/tiles/{WebAppFixture.TestLayerId}/0/0/0.mvt?g=0-0")).Should().Be(OrdinaryTileSharedMaxAge);
    }

    private static async Task<string> AdvertisedTemplateAsync(HttpClient client)
    {
        using var response = await client.GetAsync($"{Service}?f=json");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("tiles")[0].GetString()!;
    }

    private static string ZoomZero(string template)
        => template.Replace("{z}", "0", StringComparison.Ordinal)
            .Replace("{x}", "0", StringComparison.Ordinal)
            .Replace("{y}", "0", StringComparison.Ordinal);

    private static async Task<int?> SharedMaxAgeAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.Public.Should().BeTrue();
        return (int?)response.Headers.CacheControl.SharedMaxAge?.TotalSeconds;
    }
}
