// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Security;

[Collection("Database")]
[Operation(Operations.Query)]
public sealed class PublishedLayerStyleTileTests(PublishedLayerScopeMatrixFixture fixture)
    : IClassFixture<PublishedLayerScopeMatrixFixture>
{
    private const string PrimaryStylePath = "/api/styles/pub-layer-0.json";
    private const string FilteredStylePath = "/api/styles/pub-layer-0-filtered.json";
    private const string FilteredOgcTileSuffix =
        "/ogc/tiles/collections/pub-layer-0-filtered/tiles/WebMercatorQuad/{z}/{y}/{x}?f=mvt";

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiStyles, TestProtocols.OgcApiTiles)]
    [Endpoint("GET /api/styles/{layerId}.json")]
    public async Task Style_DatasetPublishedWithAndWithoutAFilter_TileSourceServesEachLayersRows()
    {
        using var client = fixture.App.CreateAdminClient();

        var primaryTileUrl = await ReadPrimaryTileTemplateAsync(client, PrimaryStylePath);
        var filteredTileUrl = await ReadPrimaryTileTemplateAsync(client, FilteredStylePath);

        primaryTileUrl.Should().Contain("/tiles/0/{z}/{x}/{y}.mvt");
        filteredTileUrl.Should().EndWith(FilteredOgcTileSuffix);

        var primaryTile = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(
            await client.GetAsync(ExpandTilePath(primaryTileUrl)));
        var filteredTile = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(
            await client.GetAsync(ExpandTilePath(filteredTileUrl)));

        primaryTile.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
            .And.Contain(PublishedLayerScopeMatrixFixture.HiddenRow);
        filteredTile.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
            .And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiStyles, TestProtocols.OgcApiTiles)]
    [Endpoint("GET /api/styles/{layerId}.json")]
    public async Task Style_ThemeForFilteredLayer_TileSourcePointsAtFilteredLayer()
    {
        using var client = fixture.App.CreateAdminClient();

        var filteredTileUrl = await ReadPrimaryTileTemplateAsync(client, FilteredStylePath + "?theme=dark");

        filteredTileUrl.Should().EndWith(FilteredOgcTileSuffix);
        var filteredTile = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(
            await client.GetAsync(ExpandTilePath(filteredTileUrl)));
        filteredTile.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
            .And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiStyles, TestProtocols.OgcApiTiles)]
    [Endpoint("GET /api/styles/{layerId}.json")]
    public async Task Style_CallerMayReadOnlyTheFilteredLayer_FollowsTileSourceWithoutPrimaryAccess()
    {
        var previous = fixture.ShowOnlyTheFilteredLayerToEveryone();
        try
        {
            using var visitor = fixture.App.CreateClient();
            using var refusedPrimary = await visitor.GetAsync(PrimaryStylePath);
            refusedPrimary.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);

            var filteredTileUrl = await ReadPrimaryTileTemplateAsync(visitor, FilteredStylePath);
            filteredTileUrl.Should().EndWith(FilteredOgcTileSuffix);

            var filteredTile = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(
                await visitor.GetAsync(ExpandTilePath(filteredTileUrl)));
            filteredTile.Should().Contain(PublishedLayerScopeMatrixFixture.ShownRow)
                .And.NotContain(PublishedLayerScopeMatrixFixture.HiddenRow);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    private static async Task<string> ReadPrimaryTileTemplateAsync(HttpClient client, string stylePath)
    {
        var body = await PublishedLayerScopeMatrixFixture.ReadBodyAsync(await client.GetAsync(stylePath));
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("sources").GetProperty("layer-0").GetProperty("tiles")[0].GetString()!;
    }

    private static string ExpandTilePath(string tileTemplate)
        => new Uri(tileTemplate).PathAndQuery
            .Replace("{z}", "8", StringComparison.Ordinal)
            .Replace("{x}", "40", StringComparison.Ordinal)
            .Replace("{y}", "99", StringComparison.Ordinal)
            .Replace("%7Bz%7D", "8", StringComparison.OrdinalIgnoreCase)
            .Replace("%7Bx%7D", "40", StringComparison.OrdinalIgnoreCase)
            .Replace("%7By%7D", "99", StringComparison.OrdinalIgnoreCase);
}
