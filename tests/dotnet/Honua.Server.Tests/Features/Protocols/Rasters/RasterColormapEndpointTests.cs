// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Rendering;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Protocols.Rasters;

[Collection("Database")]
[Protocol(TestProtocols.Cog)]
[Operation(Operations.Metadata)]
public sealed class RasterColormapEndpointTests : IAsyncLifetime
{
    // Signed-in development requests are switched off, so every request here is anonymous.
    private readonly WebAppFixture _fixture = new WebAppFixture().ConfigureWebHost(static builder =>
    {
        builder.UseEnvironment("Test");
        builder.UseSetting("HONUA_DEV_AUTH", "false");
    });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // protects=clients can discover every colormap and its colours without signing in; fails_when=a listed id cannot be read
    // or has too few colours; no_claim=the colours themselves, which the catalogue tests cover.
    [IntegrationTest]
    [Endpoint("GET /api/v1/raster/colormaps")]
    [Endpoint("GET /api/v1/raster/colormaps/{colormapId}")]
    public async Task ListAndGet_EveryListedColormap_Has256Colours()
    {
        var list = await _fixture.Client.GetFromJsonAsync<JsonElement>("/api/v1/raster/colormaps");
        var ids = list.GetProperty("colormaps").EnumerateArray().Select(static id => id.GetString()!).ToArray();

        ids.Should().Equal(RasterColormapCatalog.Ids);
        ids.Should().HaveCountGreaterThanOrEqualTo(160);
        foreach (var id in ids)
        {
            var colors = await _fixture.Client.GetFromJsonAsync<Dictionary<string, int[]>>(
                $"/api/v1/raster/colormaps/{Uri.EscapeDataString(id)}");
            colors.Should().HaveCount(256, id);
            colors.Should().ContainKeys("0", "255");
            colors!.Values.Should().OnlyContain(static color => color.Length == 4);
        }
    }

    // protects=a wrong id is reported; fails_when=it returns another colormap or a server error; no_claim=the message.
    [IntegrationTest]
    [Endpoint("GET /api/v1/raster/colormaps/{colormapId}")]
    public async Task Get_UnknownColormap_Returns404()
    {
        var response = await _fixture.Client.GetAsync("/api/v1/raster/colormaps/virids");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }
}
