// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

public sealed partial class DatacubeTileEndpointTests
{
    private const string RisingRoot = "cubes/rising";
    private const string FallingRoot = "cubes/falling";

    [IntegrationTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}")]
    [Endpoint("GET /api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}/plan")]
    [Endpoint("GET /api/v1/datacubes/{layerId}/plan")]
    public async Task DatacubeRoutes_TwoScannedStoresOnOneLayer_NameTheStoreWhosePixelsTheyServe()
    {
        var client = await StartAsync(CreateTwoStoreFixture());
        var rising = await RegisterScannedStoreAsync(client, "rising", RisingRoot);
        var falling = await RegisterScannedStoreAsync(client, "falling", FallingRoot);

        var risingTile = await ReadStoreTileAsync(client, $"?storeId={rising}");
        var fallingTile = await ReadStoreTileAsync(client, $"?storeId={falling}");
        var defaultTile = await ReadStoreTileAsync(client, string.Empty);

        risingTile.Should().Be(new ServedStoreTile($"{rising}", FirstPixelGray: 0));
        fallingTile.Should().Be(new ServedStoreTile($"{falling}", FirstPixelGray: 255));
        defaultTile.Should().BeOneOf(risingTile, fallingTile);

        var worldWindow = FormattableString.Invariant(
            $"plan?bbox={-WorldExtent},{-WorldExtent},{WorldExtent},{WorldExtent}&crs=EPSG:3857");
        foreach (var planRoute in new[] { "tiles/WebMercatorQuad/0/0/0/plan?", worldWindow + "&" })
        {
            (await ReadPlannedStoreAsync(client, $"{planRoute}storeId={rising}")).Should().Be($"{rising}");
            (await ReadPlannedStoreAsync(client, $"{planRoute}storeId={falling}")).Should().Be($"{falling}");
            (await ReadPlannedStoreAsync(client, planRoute)).Should().Be(defaultTile.StoreId);
        }
    }

    private static WebAppFixture CreateTwoStoreFixture()
    {
        var objects = BuildStore(RisingRoot, Sample);
        foreach (var (key, value) in BuildStore(FallingRoot, static (row, col) => -Sample(row, col)))
        {
            objects[key] = value;
        }

        return new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<ICloudRangeReader>();
            services.AddSingleton<ICloudRangeReader>(new InMemoryZarrRangeReader(objects));
        });
    }

    private static Dictionary<string, byte[]> BuildStore(string root, Func<int, int, float> sample)
        => ZarrFixtureBuilder.BuildGroupedZlib(
            root, Grid, Grid, 3, 3, sample, 3857, -WorldExtent, -WorldExtent, WorldExtent, WorldExtent);

    private static async Task<ServedStoreTile> ReadStoreTileAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync($"/api/v1/datacubes/{CubeLayerId}/tiles/WebMercatorQuad/0/0/0{query}");
        var image = MiniPngDecoder.Decode(await ReadTilePngAsync(response));
        return new ServedStoreTile(
            response.Headers.GetValues("X-Honua-Zarr-Store-Id").Single(), image.Pixel(0, 0).R);
    }

    private static async Task<string?> ReadPlannedStoreAsync(HttpClient client, string planRoute)
    {
        using var response = await client.GetAsync($"/api/v1/datacubes/{CubeLayerId}/{planRoute}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var plan = JsonDocument.Parse(body);
        plan.RootElement.GetProperty("decision").GetProperty("outcome").GetString().Should().Be("allow", body);
        var selection = plan.RootElement.GetProperty("store_selection");
        selection.GetProperty("candidate_store_ids").GetArrayLength().Should().Be(2);
        return selection.GetProperty("store_id").GetString();
    }

    private sealed record ServedStoreTile(string StoreId, byte FirstPixelGray);
}
