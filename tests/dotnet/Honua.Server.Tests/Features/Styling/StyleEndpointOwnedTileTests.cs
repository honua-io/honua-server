// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Helpers;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Category", "Unit")]
public sealed class StyleEndpointOwnedTileTests
{
    private const string BaseUrl = "https://public.example.test";
    private const string FilteredTemplate = "/ogc/tiles/collections/pub-layer-7-filtered/tiles/WebMercatorQuad/{z}/{y}/{x}?f=mvt";
    private static readonly TileLimits Limits = new() { MinTileZoom = 0, MaxTileZoom = 18 };

    [UnitTest]
    public void Resolve_OwnedLayerTileRewrite_RewritesOnlyThatLayersTileTemplateWithoutGeneration()
    {
        var sources = ResolveSources("""
            {"own":{"type":"vector","tiles":["/tiles/7/{z}/{x}/{y}.mvt"],"minzoom":0,"maxzoom":22},
             "other":{"type":"vector","tiles":["/tiles/8/{z}/{x}/{y}.mvt"],"minzoom":0,"maxzoom":22},
             "tilejson":{"type":"vector","url":"/tiles/7/tile.json"},
             "external":{"type":"vector","tiles":["https://other.example.test/tiles/7/{z}/{x}/{y}.mvt"],"maxzoom":22}}
            """);

        sources.GetProperty("own").GetProperty("tiles")[0].GetString().Should().Be($"{BaseUrl}{FilteredTemplate}");
        sources.GetProperty("own").GetProperty("maxzoom").GetDouble().Should().Be(18);
        sources.GetProperty("other").GetProperty("tiles")[0].GetString().Should().Be($"{BaseUrl}/tiles/8/{{z}}/{{x}}/{{y}}.mvt");
        sources.GetProperty("tilejson").GetProperty("url").GetString().Should().Be($"{BaseUrl}/tiles/7/tile.json");
        sources.GetProperty("external").GetProperty("tiles")[0].GetString().Should().Be("https://other.example.test/tiles/7/{z}/{x}/{y}.mvt");
        sources.GetProperty("external").GetProperty("maxzoom").GetDouble().Should().Be(22);
    }

    [UnitTest]
    public void Resolve_OwnedLayerTileRewrite_PreservesCallerTokenAndSourceToken()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString("?token=caller-token");

        var sources = ResolveSources("""
            {"own":{"type":"vector","tiles":["/tiles/7/{z}/{x}/{y}.mvt"]},
             "bound":{"type":"vector","tiles":["/tiles/7/{z}/{x}/{y}.mvt?token=source-token"]}}
            """, httpContext.Request);

        sources.GetProperty("own").GetProperty("tiles")[0].GetString().Should().Be($"{BaseUrl}{FilteredTemplate}&token=caller-token");
        sources.GetProperty("bound").GetProperty("tiles")[0].GetString().Should().Be($"{BaseUrl}{FilteredTemplate}&token=source-token");
    }

    private static JsonElement ResolveSources(string sourcesJson, HttpRequest? request = null)
    {
        using var input = JsonDocument.Parse($$"""{"version":8,"sources":{{sourcesJson}},"layers":[]}""");
        var context = new StyleUrlContext(BaseUrl, request, Limits)
        {
            OwnedLayerGeneration = new LayerTileGeneration(7, "4-21"),
            OwnedLayerTile = new OwnedLayerTileTemplate(7, FilteredTemplate),
        };
        return StyleEndpointUrlResolver.Resolve(input.RootElement, context).GetProperty("sources").Clone();
    }
}
