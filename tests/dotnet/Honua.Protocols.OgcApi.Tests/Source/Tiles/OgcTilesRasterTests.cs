// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

[Protocol(TestProtocols.OgcApiTiles)]
[Collection("Database.OgcApiTiles")]
public sealed class OgcTilesRasterTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WithPngFormat_ReturnsRasterImage()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Png);
        var content = await response.Content.ReadAsByteArrayAsync();
        content.Should().NotBeEmpty();
        content.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetCollectionTile_WithPngFormat_ReturnsRasterImage()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Png);
        var content = await response.Content.ReadAsByteArrayAsync();
        content.Should().NotBeEmpty();
        content.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetCollectionTile_WithAcceptPng_ReturnsRasterImage()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0");
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("image/png");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Png);
        var content = await response.Content.ReadAsByteArrayAsync();
        content.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetCollectionTile_WithPngPreferredOverVector_ReturnsRasterImage()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0");
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("image/png;q=1.0, application/vnd.mapbox-vector-tile;q=0.1");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Png);
        var content = await response.Content.ReadAsByteArrayAsync();
        content.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetCollectionTile_AfterCachedPngRequest_InvalidAcceptStillReturnsNotAcceptable()
    {
        using var pngRequest = new HttpRequestMessage(HttpMethod.Get,
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0");
        pngRequest.Headers.Accept.Clear();
        pngRequest.Headers.Accept.ParseAdd(MediaTypes.Png);

        var pngResponse = await _fixture.Client.SendAsync(pngRequest);
        pngResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        pngResponse.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Png);

        using var invalidAcceptRequest = new HttpRequestMessage(HttpMethod.Get,
            "/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0");
        invalidAcceptRequest.Headers.Accept.Clear();
        invalidAcceptRequest.Headers.Accept.ParseAdd("text/plain");

        var invalidAcceptResponse = await _fixture.Client.SendAsync(invalidAcceptRequest);
        invalidAcceptResponse.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTheory]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?f=png", new[] { 0 })]
    [InlineData("/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0,1&f=png", new[] { 0, 1 })]
    public async Task GetTile_MoreFeaturesThanMaxFeaturesPerTile_DrawsEveryFeatureOfEveryLayer(string url, int[] collections)
    {
        const int FeaturesPerLayer = 5;
        var returned = new ConcurrentDictionary<int, int>();
        var queries = new ConcurrentBag<FeatureQuery>();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var layerId = call.ArgAt<int>(0);
            var query = call.ArgAt<FeatureQuery>(1);
            queries.Add(query);
            var page = Enumerable.Range(0, FeaturesPerLayer)
                .Skip(query.Offset ?? 0)
                .Take(query.Limit!.Value)
                .Select(index => PointAt(layerId, index))
                .ToImmutableArray();
            returned.AddOrUpdate(layerId, page.Length, (_, count) => count + page.Length);
            return new QueryResult<Feature> { Items = page, TotalCount = FeaturesPerLayer };
        });
        await using var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.PostConfigure<LimitsOptions>(static options => options.Tiles.MaxFeaturesPerTile = 2);
            services.RemoveAll<IFeatureReader>();
            services.AddSingleton(reader);
        });
        await fixture.InitializeAsync();

        using var response = await fixture.Client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        returned.Should().HaveCount(collections.Length).And.OnlyContain(layer => layer.Value == FeaturesPerLayer);
        queries.Should().OnlyContain(
            query => query.ExcludeAttributes || query.OutFields != null,
            "a tile reads only the attributes its style uses");
        await AssertEveryFeatureIsDrawnAsync(response, returned.Keys, FeaturesPerLayer);
    }

    [IntegrationTheory]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [InlineData("0,1", new[] { 0, 1 })]
    [InlineData("1,0", new[] { 1, 0 })]
    [InlineData("1,0,1", new[] { 1, 0 })]
    public async Task GetTile_SeveralCollections_AreDrawnInTheRequestedOrder(string collections, int[] drawn)
    {
        var queried = new ConcurrentQueue<int>();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            queried.Enqueue(call.ArgAt<int>(0));
            return new QueryResult<Feature> { Items = [PointAt(call.ArgAt<int>(0), 0)], TotalCount = 1 };
        });
        await using var fixture = new WebAppFixture().ReplaceService(reader);
        await fixture.InitializeAsync();

        using var response = await fixture.Client.GetAsync($"/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections={collections}&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        queried.Distinct().Should().Equal(drawn);
    }

    private static async Task AssertEveryFeatureIsDrawnAsync(HttpResponseMessage response, IEnumerable<int> layerIds, int featuresPerLayer)
    {
        using var image = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        foreach (var layerId in layerIds)
        {
            for (var index = 0; index < featuresPerLayer; index++)
            {
                image.GetPixel(PixelX(index), PixelY(layerId)).Alpha.Should().BePositive();
            }
        }
    }

    [IntegrationTheory]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/0?f=png")]
    [InlineData("/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0,1&f=png")]
    public async Task GetTile_PngWhileRenderCapacityIsUsedUp_ReturnsServiceUnavailableUntilCapacityFrees(string url)
    {
        var memory = Substitute.For<IMemoryPressureProbe>();
        memory.Sample().Returns(new MemoryPressureSnapshot(1L << 30, 2L << 30));
        await using var fixture = new WebAppFixture()
            .OverrideConfiguration(new Dictionary<string, string?>
            {
                ["Limits:HeavyWork:MaxConcurrentOperations"] = "1",
                ["Limits:HeavyWork:AcquireTimeoutMs"] = "0"
            })
            .ReplaceService(memory);
        await fixture.InitializeAsync();
        var gate = fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();

        using (var active = await gate.TryAcquireAsync("mapserver.export"))
        {
            active.IsAdmitted.Should().BeTrue();
            using var refused = await fixture.Client.GetAsync(url);
            refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            refused.Headers.RetryAfter.Should().NotBeNull();
        }

        using var drawn = await fixture.Client.GetAsync(url);
        drawn.StatusCode.Should().Be(HttpStatusCode.OK);
        gate.ActiveOperations.Should().Be(0);
    }

    private static int PixelX(int index) => 40 + (index * 40);

    private static int PixelY(int layerId) => 64 + (layerId % 4 * 40);

    private static Feature PointAt(int layerId, int index)
    {
        const double WorldHalfWidth = 20037508.342789244;
        const double MetersPerPixel = 2 * WorldHalfWidth / 256;
        return new Feature
        {
            Id = index + 1,
            Geometry = new WKBWriter().Write(new Point(
                ((PixelX(index) + 0.5) * MetersPerPixel) - WorldHalfWidth,
                WorldHalfWidth - ((PixelY(layerId) + 0.5) * MetersPerPixel))),
            Attributes = ImmutableDictionary<string, object?>.Empty
        };
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WithPngFormat_WorldCRS84Quad_ReturnsRasterImage()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/tiles/WorldCRS84Quad/0/0/0?collections=0&f=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be(MediaTypes.Png);
        var content = await response.Content.ReadAsByteArrayAsync();
        content.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WithUnsupportedFormat_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            "/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0&f=geojson");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetTile_WithPngFormatAndIncompatibleAccept_ReturnsNotAcceptable()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/ogc/tiles/tiles/WebMercatorQuad/0/0/0?collections=0&f=png");
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("application/json");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTheory]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/99/0/0")]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/5/0")]
    [InlineData("/ogc/tiles/collections/0/tiles/WebMercatorQuad/0/0/5")]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task GetCollectionTile_WithOutOfBoundsCoordinates_ReturnsNotFound(string path)
    {
        var response = await _fixture.Client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
