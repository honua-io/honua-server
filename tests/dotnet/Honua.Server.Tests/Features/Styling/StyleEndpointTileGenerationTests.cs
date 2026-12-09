// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Helpers;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Category", "Unit")]
public sealed class StyleEndpointTileGenerationTests
{
    private const string BaseUrl = "https://public.example.test";

    [UnitTest]
    public void Resolve_StyleOfAManagedLayer_AddressesOnlyThatLayersTilesWithItsGeneration()
    {
        var sources = ResolveSources("""
            {"own":{"type":"vector","tiles":["/tiles/7/{z}/{x}/{y}.mvt"]},
             "other":{"type":"vector","tiles":["/tiles/8/{z}/{x}/{y}.mvt"]},
             "tilejson":{"type":"vector","url":"/tiles/7/tile.json"},
             "external":{"type":"vector","tiles":["https://other.example.test/tiles/7/{z}/{x}/{y}.mvt"]}}
            """);

        sources.GetProperty("own").GetProperty("tiles")[0].GetString().Should().Be($"{BaseUrl}/tiles/7/{{z}}/{{x}}/{{y}}.mvt?g=4-21");
        sources.GetProperty("other").GetProperty("tiles")[0].GetString().Should().Be($"{BaseUrl}/tiles/8/{{z}}/{{x}}/{{y}}.mvt");
        sources.GetProperty("tilejson").GetProperty("url").GetString().Should().Be($"{BaseUrl}/tiles/7/tile.json");
        sources.GetProperty("external").GetProperty("tiles")[0].GetString().Should().Be("https://other.example.test/tiles/7/{z}/{x}/{y}.mvt");
    }

    [UnitTest]
    public void Resolve_StoredSourceAlreadyNamingAGeneration_KeepsIt()
    {
        var sources = ResolveSources("""{"own":{"type":"vector","tiles":["/tiles/7/{z}/{x}/{y}.mvt?g=1-1"]}}""");

        sources.GetProperty("own").GetProperty("tiles")[0].GetString().Should().Be($"{BaseUrl}/tiles/7/{{z}}/{{x}}/{{y}}.mvt?g=1-1");
    }

    private static JsonElement ResolveSources(string sourcesJson)
    {
        using var input = JsonDocument.Parse($$"""{"version":8,"sources":{{sourcesJson}},"layers":[]}""");
        var context = new StyleUrlContext(BaseUrl, null, new TileLimits()) { OwnedLayerGeneration = new LayerTileGeneration(7, "4-21") };
        return StyleEndpointUrlResolver.Resolve(input.RootElement, context).GetProperty("sources").Clone();
    }
}
