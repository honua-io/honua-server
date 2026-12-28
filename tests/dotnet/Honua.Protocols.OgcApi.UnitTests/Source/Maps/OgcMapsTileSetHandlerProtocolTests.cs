// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Protocols.Ogc.Api.Maps.Handlers;
using Honua.Protocols.Ogc.Api.Maps.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps;

[Protocol(TestProtocols.OgcApiMaps)]
public sealed class OgcMapsTileSetHandlerProtocolTests
{
    private const string OgcApiMapsProtocol = ServiceProtocols.OgcApiMaps;
    private const string OgcApiTilesProtocol = ServiceProtocols.OgcApiTiles;

    [UnitTest]
    [Operation(Operations.GetTileMetadata)]
    public async Task GetMapTileSetsAsync_WhenOgcTilesDisabledOnLayer_OmitsTileItemAndSchemeLinks()
    {
        var handler = CreateHandler(BuildServiceWithLayerDisabledTiles());

        var result = await handler.GetMapTileSetsAsync(
            new RequestedMapCollection(1),
            context: CreateContext());

        var payload = result.Should().BeOfType<Ok<TileSetsList>>().Subject.Value!;
        payload.Tilesets.Should().NotBeEmpty();
        foreach (var tileSet in payload.Tilesets)
        {
            tileSet.Links.Should().Contain(link => link.Rel == "self");
            tileSet.Links.Should().NotContain(link => link.Rel == "item");
            tileSet.Links.Should().NotContain(link =>
                link.Href.Contains("/ogc/tiles/", StringComparison.OrdinalIgnoreCase));
        }
    }

    [UnitTest]
    [Operation(Operations.GetTileMetadata)]
    public async Task GetMapTileSetAsync_WhenOgcTilesDisabledOnLayer_OmitsTileItemAndSchemeLinks()
    {
        var handler = CreateHandler(BuildServiceWithLayerDisabledTiles());

        var result = await handler.GetMapTileSetAsync(
            new RequestedMapCollection(1),
            "WebMercatorQuad",
            context: CreateContext());

        var payload = result.Should().BeOfType<Ok<TileSet>>().Subject.Value!;
        payload.Links.Should().Contain(link => link.Rel == "self");
        payload.Links.Should().NotContain(link => link.Rel == "item");
        payload.Links.Should().NotContain(link =>
            link.Href.Contains("/ogc/tiles/", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    [Operation(Operations.GetTileMetadata)]
    public async Task GetMapTileSetAsync_WhenOgcTilesDisabledOnlyOnSiblingLayer_KeepsTileItemLinks()
    {
        var handler = CreateHandler(BuildServiceWithLayerDisabledTiles());

        var result = await handler.GetMapTileSetAsync(
            new RequestedMapCollection(2),
            "WebMercatorQuad",
            context: CreateContext());

        var payload = result.Should().BeOfType<Ok<TileSet>>().Subject.Value!;
        payload.Links.Should().Contain(link => link.Rel == "item" && link.Templated == true);
        payload.Links.Should().Contain(link =>
            link.Rel == "http://www.opengis.net/def/rel/ogc/1.0/tiling-scheme");
    }

    private static OgcMapsTileSetHandler CreateHandler(TestMetadataV2GraphProvider provider)
        => new(provider, NullLogger<OgcMapsTileSetHandler>.Instance);

    private static TestMetadataV2GraphProvider BuildServiceWithLayerDisabledTiles()
    {
        var publicPolicy = new AccessPolicy { AllowAnonymous = true };
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "layer-no-tiles", MetadataV2ObjectType.FeatureDataset, accessPolicy: publicPolicy)
            .AddResource("res-2", "layer-with-tiles", MetadataV2ObjectType.FeatureDataset, accessPolicy: publicPolicy)
            .AddStorageBinding("bind-1", "res-1", "table_one", storageLayerId: 1)
            .AddStorageBinding("bind-2", "res-2", "table_two", storageLayerId: 2)
            .AddService(
                "svc-maps-tiles",
                "svc-maps-tiles",
                protocols: [OgcApiMapsProtocol, OgcApiTilesProtocol],
                accessPolicy: publicPolicy)
            .AddPublication("pub-1", "svc-maps-tiles", "res-1", layerIndex: 0, storageBindingId: "bind-1")
            .AddPublication("pub-2", "svc-maps-tiles", "res-2", layerIndex: 1, storageBindingId: "bind-2")
            .Build();

        var updatedPublications = graph.Publications
            .Select(pub => pub.Metadata.Id == "pub-1"
                ? pub with { DisabledProtocols = [OgcApiTilesProtocol] }
                : pub)
            .ToArray();
        return new TestMetadataV2GraphProvider(graph with { Publications = updatedPublications });
    }

    private static DefaultHttpContext CreateContext()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Public:BaseUrl"] = "https://api.example.test",
            })
            .Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity("TestAuth")),
        };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("api.example.test");
        context.Request.Path = "/ogc/maps/collections/1/map/tiles";
        return context;
    }
}
