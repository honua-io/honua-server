// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class LayerProtocolEndpointsTests
{
    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    [Endpoint("GET /ogc/maps/collections/{collectionId}/map/tiles")]
    [Endpoint("GET /ogc/maps/collections")]
    [Endpoint("GET /ogc/maps")]
    public async Task UpdateLayerProtocols_DisableOgcTilesAndMapsOnOneLayer_UpdatesLinksCollectionsAndLandingExtent()
    {
        var provider = BuildTwoLayerOgcMapsProvider();
        await WithFixtureAsync(provider, async fixture =>
        {
            using var admin = fixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            using var disableTiles = await admin.PutAsJsonAsync(
                $"/api/v1/admin/services/{ServiceName}/layers/0/protocols",
                new { disabledProtocols = new[] { ServiceProtocols.OgcApiTiles } });
            disableTiles.StatusCode.Should().Be(HttpStatusCode.OK, await disableTiles.Content.ReadAsStringAsync());

            var parcelsTileLinks = await ReadOgcMapTileLinkHrefsAsync(fixture.Client, "parcels");
            parcelsTileLinks.Should().NotContain(href =>
                href.Contains("/ogc/tiles/", StringComparison.OrdinalIgnoreCase));

            var streamsTileLinks = await ReadOgcMapTileLinkHrefsAsync(fixture.Client, "streams");
            streamsTileLinks.Should().Contain(href =>
                href.Contains("/ogc/tiles/", StringComparison.OrdinalIgnoreCase));

            using var disableMaps = await admin.PutAsJsonAsync(
                $"/api/v1/admin/services/{ServiceName}/layers/0/protocols",
                new { disabledProtocols = new[] { ServiceProtocols.OgcApiMaps } });
            disableMaps.StatusCode.Should().Be(HttpStatusCode.OK, await disableMaps.Content.ReadAsStringAsync());

            await AssertOgcMapsCollectionsAndExtentExcludeParcelsAsync(fixture.Client);
        });
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    public async Task UpdateLayerProtocols_WhenStorageLayerIdDiffersFromIndex_InvalidatesStorageLayerCacheKey()
    {
        var removedKeys = new List<string>();
        var metadataCache = Substitute.For<ICacheService>();
        metadataCache.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                removedKeys.Add(callInfo.ArgAt<string>(0));
                return Task.CompletedTask;
            });

        await WithFixtureAsync(
            BuildTwoLayerProvider(),
            async fixture =>
            {
                using var admin = fixture.CreateClient(
                    client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

                using var putResponse = await admin.PutAsJsonAsync(
                    $"/api/v1/admin/services/{ServiceName}/layers/1/protocols",
                    new { disabledProtocols = new[] { ServiceProtocols.Wfs20 } });
                putResponse.StatusCode.Should().Be(HttpStatusCode.OK, await putResponse.Content.ReadAsStringAsync());

                removedKeys.Should().Contain(key =>
                    key.EndsWith($"layer:{ProjectedExtentLayerCatalog.LayerId}", StringComparison.OrdinalIgnoreCase));
                removedKeys.Should().Contain(key =>
                    key.EndsWith("layer:1", StringComparison.OrdinalIgnoreCase));
            },
            services =>
            {
                services.RemoveAll<ICacheService>();
                services.AddSingleton(metadataCache);
            });
    }

    private static async Task<string[]> ReadOgcMapTileLinkHrefsAsync(HttpClient client, string collectionId)
    {
        using var response = await client.GetAsync($"/ogc/maps/collections/{collectionId}/map/tiles");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("tilesets").EnumerateArray()
            .SelectMany(static ts => ts.GetProperty("links").EnumerateArray())
            .Select(static link => link.GetProperty("href").GetString() ?? string.Empty)
            .ToArray();
    }

    private static async Task AssertOgcMapsCollectionsAndExtentExcludeParcelsAsync(HttpClient client)
    {
        using var collectionsResponse = await client.GetAsync("/ogc/maps/collections?f=json");
        var collectionsBody = await collectionsResponse.Content.ReadAsStringAsync();
        collectionsResponse.StatusCode.Should().Be(HttpStatusCode.OK, collectionsBody);
        using var collectionsDoc = JsonDocument.Parse(collectionsBody);
        var ids = collectionsDoc.RootElement.GetProperty("collections").EnumerateArray()
            .Select(static item => item.GetProperty("id").GetString() ?? string.Empty)
            .ToArray();
        ids.Should().NotContain("0");
        ids.Should().NotContain("parcels");
        ids.Should().Contain(ProjectedExtentLayerCatalog.LayerId.ToString(CultureInfo.InvariantCulture));

        using var landingResponse = await client.GetAsync("/ogc/maps?f=json");
        var landingBody = await landingResponse.Content.ReadAsStringAsync();
        landingResponse.StatusCode.Should().Be(HttpStatusCode.OK, landingBody);
        using var landingDoc = JsonDocument.Parse(landingBody);
        var bbox = landingDoc.RootElement.GetProperty("extent").GetProperty("spatial").GetProperty("bbox")[0]
            .EnumerateArray().Select(static value => value.GetDouble()).ToArray();
        bbox.Should().Equal(10.0, 10.0, 20.0, 20.0);
    }

    private static TestMetadataV2GraphProvider BuildTwoLayerOgcMapsProvider()
    {
        var parcelsSpatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Point,
            Bbox = new MetadataV2Bbox { West = -10.0, South = -10.0, East = 0.0, North = 0.0 },
        };
        var streamsSpatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Point,
            Bbox = new MetadataV2Bbox { West = 10.0, South = 10.0, East = 20.0, North = 20.0 },
        };
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "parcels", MetadataV2ObjectType.FeatureDataset, accessPolicy: Anonymous, fields: Fields, spatial: parcelsSpatial)
            .AddResource("res-streams", "streams", MetadataV2ObjectType.FeatureDataset, accessPolicy: Anonymous, fields: Fields, spatial: streamsSpatial)
            .AddStorageBinding("binding-parcels", "res-parcels", "features", storageLayerId: WebAppFixture.TestLayerId)
            .AddStorageBinding("binding-streams", "res-streams", "projected_metadata_layer", storageLayerId: ProjectedExtentLayerCatalog.LayerId)
            .AddService(
                "svc-layer-proto",
                ServiceName,
                protocols: [ServiceProtocols.OgcApiMaps, ServiceProtocols.OgcApiTiles, ServiceProtocols.Wfs20],
                accessPolicy: Anonymous)
            .AddPublication("pub-parcels", "svc-layer-proto", "res-parcels", layerIndex: 0, storageBindingId: "binding-parcels", serviceLocalId: "parcels", publicationType: MetadataV2LayerType.OgcCollection, isPrimary: true)
            .AddPublication("pub-streams", "svc-layer-proto", "res-streams", layerIndex: 1, storageBindingId: "binding-streams", serviceLocalId: "streams", publicationType: MetadataV2LayerType.OgcCollection, isPrimary: true);
        return new TestMetadataV2GraphProvider(builder.Build());
    }
}
