// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Rendering;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Coverages;

[Collection("Database.OgcApiData")]
[Protocol(TestProtocols.OgcApiCoverages)]
public sealed class OgcCoveragesRenderCapacityTests : IAsyncLifetime
{
    private readonly List<RasterQuery> _exports = [];
    private readonly WebAppFixture _app;
    private readonly RasterRenderCapacityLimiter _limiter = new(4, 1024 * 1024, TimeSpan.Zero);

    public OgcCoveragesRenderCapacityTests()
    {
        var raster = CoverageDepthRasterStore.CreateRasterInfo(734, 20_000, 20_000, 0.00001);
        _app = new WebAppFixture()
            .ReplaceService(CoverageDepthRasterStore.Create(raster, _exports, null))
            .ReplaceService(_limiter);
    }

    public Task InitializeAsync() => _app.InitializeAsync();
    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _limiter.Dispose();
    }

    [IntegrationTheory]
    [InlineData("bbox=-122.499995001,37.899994999,-122.499994999,37.899995001&scale-factor=0.0001220703125", HttpStatusCode.ServiceUnavailable)]
    [InlineData("subset=Lon(-122.499995001:-122.499994999),Lat(37.899994999:37.899995001)&resolution=0.000000002", HttpStatusCode.ServiceUnavailable)]
    [InlineData("bbox=-122.499995001,37.899994999,-122.499994999,37.899995001&scale-factor=0.00006103515625", HttpStatusCode.BadRequest)]
    [InlineData("subset=Lon(-122.499995001:-122.499994999),Lat(37.899994999:37.899995001)&resolution=0.000000001", HttpStatusCode.BadRequest)]
    [InlineData("bbox=-122.5,37.7,-122.3,37.9&scale-factor=4", HttpStatusCode.ServiceUnavailable)]
    [InlineData("bbox=-122.5,37.7,-122.3,37.9&resolution=0.00004", HttpStatusCode.ServiceUnavailable)]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task GetCoverage_ScaledNativeWindowExceedsLimit_RejectsBeforeExport(string query, HttpStatusCode expected)
    {
        using var response = await _app.Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?{query}");

        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync());
        _exports.Should().BeEmpty();
    }

    [IntegrationTheory]
    [InlineData("bbox=-122.499995001,37.899994999,-122.499994999,37.899995001&scale-factor=0.01")]
    [InlineData("subset=Lon(-122.499995001:-122.499994999),Lat(37.899994999:37.899995001)&resolution=0.0000001")]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task GetCoverage_ScaledNativeWindowFitsCapacity_ExportsClippedWindow(string query)
    {
        using var response = await _app.Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _exports.Should().ContainSingle().Which.ClipRegion.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task GetCoverage_RotatedGridResolutionExceedsLimit_RejectsBeforeExport()
    {
        var raster = CoverageDepthRasterStore.CreateRasterInfo(734, 20_000, 20_000, 0.00001) with
        {
            GeoTransform = [-122.5, 0, 0.00001, 37.7, 0.00001, 0]
        };
        var app = new WebAppFixture()
            .ReplaceService(CoverageDepthRasterStore.Create(raster, _exports, null));
        try
        {
            await app.InitializeAsync();
            using var response = await app.Client.GetAsync(
                $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?bbox=-122.499995001,37.899994999,-122.499994999,37.899995001&resolution=0.000000002");

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
            _exports.Should().BeEmpty();
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

}
