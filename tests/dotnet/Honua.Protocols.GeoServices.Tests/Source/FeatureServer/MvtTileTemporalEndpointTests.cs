// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Helpers;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.GetTile)]
public sealed class MvtTileTemporalEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro);
    private const int TestLayerId = WebAppFixture.TestLayerId;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();

        _fixture.UpdateV2ResourceMetadata(
            TestLayerId,
            temporal: new MetadataV2ObjectTemporal
            {
                StartTimeField = "timestamp",
                EndTimeField = "event_date",
            });
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_NoTimeParameter_ReturnsTile()
    {
        // Non-regression: tiles requested without ?time= must be unaffected.
        var response = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/1/0/0.mvt");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the seeded features lie inside this tile and the time filter keeps them");
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_WithTimeRangeUnixMs_ReturnsTile()
    {
        var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var end = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var response = await _fixture.Client.GetAsync(
            $"/tiles/{TestLayerId}/1/0/0.mvt?time={start},{end}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "seeded features overlap the requested 2024 range");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/vnd.mapbox-vector-tile");
        (await response.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_WithTimeRangeIso8601_ReturnsTile()
    {
        var range = "2024-01-01T00:00:00Z,2024-12-31T23:59:59Z";
        var encoded = Uri.EscapeDataString(range);

        var response = await _fixture.Client.GetAsync(
            $"/tiles/{TestLayerId}/1/0/0.mvt?time={encoded}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the seeded features lie inside this tile and the time filter keeps them");
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_WithTimeOpenStart_ReturnsTile()
    {
        var end = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var response = await _fixture.Client.GetAsync(
            $"/tiles/{TestLayerId}/1/0/0.mvt?time=null,{end}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the seeded features lie inside this tile and the time filter keeps them");
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_WithTimeRangeBeforeAnySeededFeature_ReturnsNoContent()
    {
        var start = new DateTimeOffset(1990, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var end = new DateTimeOffset(1990, 12, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var response = await _fixture.Client.GetAsync(
            $"/tiles/{TestLayerId}/1/0/0.mvt?time={start},{end}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, "no seeded feature is valid in 1990, so the time filter empties the tile");
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_WithMalformedTime_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/tiles/{TestLayerId}/1/0/0.mvt?time=not-a-timestamp");

        // Binary vector tile routes return real HTTP 400 + problem+json (never HTTP 200 JSON).
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_WithBothBoundsNull_TreatedAsNoFilter()
    {
        // The temporal-animation contract documents time=null,null as a no-op
        // ("Treated as no filter; full result set returned"). The MVT path
        // must therefore parse it without invoking the Pro edition gate or
        // requiring the layer to be time-aware — equivalent to omitting the
        // parameter entirely.
        var communityFixture = new WebAppFixture().WithTestLicense(HonuaEdition.Community);
        await communityFixture.InitializeAsync();
        try
        {
            communityFixture.UpdateV2ResourceMetadata(TestLayerId, clearTemporal: true);

            var response = await communityFixture.Client.GetAsync(
                $"/tiles/{TestLayerId}/1/0/0.mvt?time=null,null");

            response.StatusCode.Should().Be(HttpStatusCode.OK, "time=null,null bypasses both the Pro gate and temporal metadata requirement");
        }
        finally
        {
            await communityFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_WithReversedTimeRange_ReturnsBadRequest()
    {
        // Start > End is rejected by GeoServicesTemporalQueryBuilder.TryParseTimeParameter
        var start = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var end = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var response = await _fixture.Client.GetAsync(
            $"/tiles/{TestLayerId}/1/0/0.mvt?time={start},{end}");

        // Binary vector tile routes return real HTTP 400 + problem+json (never HTTP 200 JSON).
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_NonExistentLayerWithTime_ReturnsNotFound()
    {
        var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var end = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var response = await _fixture.Client.GetAsync(
            $"/tiles/9999/1/0/0.mvt?time={start},{end}");

        // /tiles is not a GSR protocol surface; layer-not-found is
        // a real HTTP 404 + problem+json, not the GeoServices 200-envelope.
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_NonTimeAwareLayer_WithTime_ReturnsBadRequest()
    {
        // The temporal-animation contract says non-time-aware layers reject
        // non-empty time= filters with HTTP 400; falling back to the first
        // Date/DateTime attribute would silently filter on a non-temporal
        // column. Strict opt-in matches the WMS/WMTS rejection behavior.
        // Clear the resource temporal so the layer is
        // unambiguously non-time-aware.
        _fixture.UpdateV2ResourceMetadata(TestLayerId, clearTemporal: true);

        var start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var end = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var response = await _fixture.Client.GetAsync(
            $"/tiles/{TestLayerId}/1/0/0.mvt?time={start},{end}");

        // Binary vector tile routes return real HTTP 400 + problem+json (never HTTP 200 JSON).
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetTile_DifferentTimeRanges_ProduceDistinctCacheEntries()
    {
        // Cache-key and filtering regression for the temporal-animation contract.
        // The first window intersects seeded feature intervals in this tile; the
        // second is later than every seeded interval. Requesting the populated
        // window first also proves that the empty response is not a cached copy.
        var rangeA =
            $"{new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()},"
            + new DateTimeOffset(2023, 1, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var rangeB =
            $"{new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()},"
            + new DateTimeOffset(2025, 1, 31, 23, 59, 59, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var responseA = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/1/0/0.mvt?time={rangeA}");
        var responseB = await _fixture.Client.GetAsync($"/tiles/{TestLayerId}/1/0/0.mvt?time={rangeB}");

        responseA.StatusCode.Should().Be(HttpStatusCode.OK);
        (await responseA.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
        responseB.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
