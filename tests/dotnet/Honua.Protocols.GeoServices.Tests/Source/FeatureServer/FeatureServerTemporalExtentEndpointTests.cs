// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerTemporalExtentEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync() => await _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    public async Task TemporalExtent_TimeAwareLayer_ReturnsExtentWithFields()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/temporalExtent?f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        root.GetProperty("layerId").GetInt32().Should().Be(WebAppFixture.TestLayerId);
        root.TryGetProperty("startTimeField", out var startField).Should().BeTrue();
        startField.ValueKind.Should().Be(JsonValueKind.String);
        startField.GetString().Should().NotBeNullOrWhiteSpace();

        // Min/max may be either ISO 8601 or null when no rows exist; but the
        // base seed populates rows so we expect a non-null pair.
        root.TryGetProperty("min", out var min).Should().BeTrue();
        root.TryGetProperty("max", out var max).Should().BeTrue();
        min.ValueKind.Should().Be(JsonValueKind.String);
        max.ValueKind.Should().Be(JsonValueKind.String);

        // Epoch ms variant must mirror the ISO timestamps for GSR-compatible clients.
        root.TryGetProperty("minEpochMs", out var minEpoch).Should().BeTrue();
        root.TryGetProperty("maxEpochMs", out var maxEpoch).Should().BeTrue();
        minEpoch.ValueKind.Should().Be(JsonValueKind.Number);
        maxEpoch.ValueKind.Should().Be(JsonValueKind.Number);
        maxEpoch.GetInt64().Should().BeGreaterThanOrEqualTo(minEpoch.GetInt64());
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    public async Task TemporalExtent_NonexistentLayer_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/9999/temporalExtent?f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    public async Task TemporalExtent_NonexistentService_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/nonexistent/FeatureServer/{WebAppFixture.TestLayerId}/temporalExtent?f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    public async Task TemporalExtent_UnsupportedFormat_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/temporalExtent?f=xml");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    public async Task TemporalExtent_DisallowedQueryParameter_ReturnsBadRequest()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/temporalExtent?where=1=1&f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    public async Task TemporalExtent_LayerWithoutTimeInfo_ReturnsNotFound()
    {
        // Discovery is opt-in: a layer with a Date / DateTime column but no
        // TimeInfo.StartTimeField must NOT surface a temporal extent. The
        // shared TryResolveTemporalRangeV2Async helper falls back to the first
        // temporal attribute for OGC API Features collection metadata; the
        // FeatureServer endpoint guards against that fallback so SDK clients
        // do not infer "time-aware" from arbitrary date columns. Other tests
        // in the shared `Database` collection (WMS / WMTS temporal suites)
        // may leave TimeInfo set on the same layer, so clear it first.
        await ClearLayerTemporalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/temporalExtent?f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task LayerMetadata_LayerWithoutTimeInfo_DoesNotEmitTimeInfo()
    {
        // Companion to TemporalExtent_LayerWithoutTimeInfo_ReturnsNotFound:
        // FeatureServer layer metadata must mirror the same opt-in contract
        // (docs/gis/temporal-animation-api.md). Layers with a Date / DateTime
        // column but no TimeInfo.StartTimeField must NOT publish timeInfo on
        // /rest/services/{id}/FeatureServer/{layerId} either, otherwise SDK
        // clients would infer "time-aware" from arbitrary date columns and
        // diverge from the temporalExtent endpoint and the WMS/WMTS time
        // dimension contract that already gate on opt-in.
        await ClearLayerTemporalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}?f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        if (root.TryGetProperty("timeInfo", out var timeInfoElement))
        {
            timeInfoElement.ValueKind.Should().Be(JsonValueKind.Null,
                "non-time-aware layers must not publish a timeInfo block");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_NonTimeAwareLayer_WithTime_ReturnsBadRequest()
    {
        // The temporal-animation contract rejects query?time= on non-time-aware layers
        // with HTTP 400; see docs/gis/temporal-animation-api.md,
        // Empty-range and non-time-aware behavior.
        await ClearLayerTemporalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query"
            + "?time=2024-06-15T12:00:00Z&f=json");

        // GeoServices always returns HTTP 200; error code is in the JSON body.
        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_NonTimeAwareLayer_WithTimeNullPair_ReturnsOk()
    {
        // Non-regression: time=null,null is the documented no-op (treated as
        // "no temporal filter") — it must not trip the new opt-in gate so
        // SDK clients can pass a parameter unconditionally.
        await ClearLayerTemporalAsync();

        var baseline = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1%3D1&f=json");
        baseline.StatusCode.Should().Be(HttpStatusCode.OK);
        using var baselineDoc = JsonDocument.Parse(await baseline.Content.ReadAsStringAsync());
        var expectedCount = baselineDoc.RootElement.GetProperty("features").GetArrayLength();
        expectedCount.Should().BeGreaterThan(0);

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query"
            + "?time=null,null&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(expectedCount);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task LayerMetadata_TimeAwareLayer_EmitsTimeInfo()
    {
        // Companion confirmation that opt-in layers still publish the timeInfo
        // block — the new opt-in gate must not regress configured layers.
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}?f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        root.TryGetProperty("timeInfo", out var timeInfoElement).Should().BeTrue();
        timeInfoElement.ValueKind.Should().Be(JsonValueKind.Object);
        timeInfoElement.GetProperty("startTimeField").GetString()
            .Should().Be("timestamp");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/temporalExtent")]
    public async Task TemporalExtent_EpochMillisStoredValues_ReturnsExtent()
    {
        // A time field whose JSONB value is stored as epoch-milliseconds (a JSON number,
        // as GSR applyEdits posts it) must NOT 500 with Postgres 22008 "date/time field
        // value out of range". The MIN/MAX temporal-extent cast has to detect numeric
        // epoch-ms and convert via to_timestamp, mirroring the WHERE/filter path. Insert
        // a row whose `timestamp` attribute is a raw epoch-ms number alongside the
        // ISO-string seed rows.
        await ConfigureLayerAsTimeAwareAsync();

        var epochMs = new DateTimeOffset(2023, 1, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await _fixture.Postgres.ExecuteAsync(
            "INSERT INTO features (layer_id, geometry, attributes) VALUES " +
            $"(0, NULL, jsonb_build_object('name', 'epoch-row', 'timestamp', {epochMs}::bigint));",
            _fixture.CurrentSchema);

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/temporalExtent?f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;

        root.TryGetProperty("minEpochMs", out var minEpoch).Should().BeTrue();
        root.TryGetProperty("maxEpochMs", out var maxEpoch).Should().BeTrue();
        minEpoch.ValueKind.Should().Be(JsonValueKind.Number);
        maxEpoch.ValueKind.Should().Be(JsonValueKind.Number);
        // The epoch-ms row's instant must participate in the resolved extent.
        minEpoch.GetInt64().Should().BeLessThanOrEqualTo(epochMs);
    }

    private Task ConfigureLayerAsTimeAwareAsync()
    {
        // TimeInfo lives on MetadataV2Object.Temporal.
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            temporal: new MetadataV2ObjectTemporal { StartTimeField = "timestamp" });
        return Task.CompletedTask;
    }

    private Task ClearLayerTemporalAsync()
    {
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
        return Task.CompletedTask;
    }
}
