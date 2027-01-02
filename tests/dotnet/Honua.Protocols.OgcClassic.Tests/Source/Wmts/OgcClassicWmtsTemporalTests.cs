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

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wmts;

[Collection("Database")]
[Protocol(TestProtocols.Wmts10)]
public sealed class OgcClassicWmtsTemporalTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync() => await _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_TimeAwareLayer_AdvertisesTimeDimension()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        // WMTS dimension element with the "time" identifier and an explicit
        // <Default> populated from the layer extent. The continuous-extent
        // <Value> is rendered using the resolved min/max range with a continuous-interval
        // resolution of 0. "PT0S" is a zero-length duration that is not
        // a valid resolution and that desktop GSR clients reject.
        content.Should().Contain("<ows:Identifier>time</ows:Identifier>");
        content.Should().Contain("<Default>");
        content.Should().Contain("/0<");
        content.Should().NotContain("PT0S");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_EmptyTimeAwareLayer_OmitsTimeDimensionAndTemplateParameter()
    {
        await ClearLayerFeaturesAsync();
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().NotContain("<ows:Identifier>time</ows:Identifier>");
        content.Should().NotContain("{time}");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_NonTimeAwareLayer_DoesNotAdvertiseTimeDimension()
    {
        await ClearLayerTemporalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().NotContain("<ows:Identifier>time</ows:Identifier>");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_TimeAwareLayer_WithoutTime_ReturnsTile()
    {
        // Non-regression: an advertised but optional time dimension must not
        // require the parameter on every GetTile request.
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        (await response.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_TimeAwareLayer_WithTimeIso8601_ReturnsTile()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png&time=2024-06-15T12:00:00Z");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        (await response.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_TimeAwareLayer_WithMalformedTime_ReturnsBadRequest()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png&time=not-a-time");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_NonTimeAwareLayer_WithTime_IgnoresTime()
    {
        // WMTS ignores dimensions that the layer does not advertise.
        await ClearLayerTemporalAsync();

        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad" +
            "&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png";
        var baseline = await _fixture.Client.GetAsync(url);
        baseline.StatusCode.Should().Be(HttpStatusCode.OK);
        var expected = await baseline.Content.ReadAsByteArrayAsync();

        var response = await _fixture.Client.GetAsync(url + "&time=2024-06-15T12:00:00Z");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(expected);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_NonTimeAwareLayer_WithTime_IgnoresTime()
    {
        // WMTS ignores dimensions that the layer does not advertise.
        await ClearLayerTemporalAsync();

        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad" +
            "&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png&I=41&J=99&INFOFORMAT=application/json";
        var baseline = await _fixture.Client.GetAsync(url);
        baseline.StatusCode.Should().Be(HttpStatusCode.OK);
        var expected = await baseline.Content.ReadAsStringAsync();
        ReadFeatures(expected).Should().NotBeEmpty();

        var response = await _fixture.Client.GetAsync(url + "&time=2024-06-15T12:00:00Z");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Be(expected);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_TimeAwareLayer_WithTimeDefault_ReturnsTile()
    {
        // GetCapabilities advertises the dynamic time dimension's <Default>
        // and <Current> as the layer's max timestamp. Requests sending those
        // tokens must therefore validate and resolve to a real instant rather
        // than be rejected as InvalidParameterValue.
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png&time=default");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        (await response.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_TimeAwareLayer_WithTimeCurrent_ReturnsTile()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png&time=current");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        (await response.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_TimeAwareLayer_WithTimeCurrent_ReturnsOnlyTheLatestFeature()
    {
        // GetFeatureInfo must accept the same tokens GetCapabilities
        // advertises. "current" is the single latest instant of the layer, so
        // the older features under the same pixel are left out.
        const long latestId = 9101;
        await InsertFeatureAsync(latestId, "2023-03-01T00:00:00Z");
        await ConfigureLayerAsTimeAwareAsync();

        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png" +
            "&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=41&J=99" +
            "&INFOFORMAT=application/json" +
            "&time=current";

        var response = await _fixture.Client.GetAsync(url);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        ReadFeatures(content).Select(static feature => feature.GetProperty("properties").GetProperty("objectid").GetInt64())
            .Should().Equal(latestId);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_TimeAwareLayer_OutOfRangeTime_ReturnsEmptyFeatures()
    {
        // Seeded test layer rows have `timestamp` values in 2022–2023; a time
        // window in 2099 must filter them all out, proving the WMTS time
        // dimension actually feeds the FeatureQuery temporal filter rather
        // than being silently dropped.
        await ConfigureLayerAsTimeAwareAsync();

        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png" +
            "&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=41&J=99" +
            "&INFOFORMAT=application/json" +
            "&time=" + Uri.EscapeDataString("2099-01-01T00:00:00Z/2099-12-31T23:59:59Z");

        var response = await _fixture.Client.GetAsync(url);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        ReadFeatures(content).Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetFeatureInfo_TimeAwareLayer_InRangeTime_ReturnsFeatures()
    {
        // Companion to the out-of-range test: a window covering the seeded
        // 2023 timestamps must still surface features so we know the empty
        // response above is caused by the temporal filter and not by the
        // pixel-tolerance click missing every feature.
        await ConfigureLayerAsTimeAwareAsync();

        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png" +
            "&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=41&J=99" +
            "&INFOFORMAT=application/json" +
            "&time=" + Uri.EscapeDataString("2022-01-01T00:00:00Z/2024-01-01T00:00:00Z");

        var response = await _fixture.Client.GetAsync(url);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        ReadFeatures(content).Should().NotBeEmpty();
    }

    private static JsonElement[] ReadFeatures(string content)
    {
        var collection = JsonElement.Parse(content);
        collection.GetProperty("type").GetString().Should().Be("FeatureCollection");
        return [.. collection.GetProperty("features").EnumerateArray()];
    }

    private async Task ClearLayerFeaturesAsync()
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM features WHERE layer_id = @layerId";
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertFeatureAsync(long objectId, string timestamp)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (objectid, layer_id, geometry, attributes)
            VALUES (@objectId, @layerId, ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326),
                jsonb_build_object('objectid', @objectId, 'timestamp', @timestamp))
            """;
        command.Parameters.AddWithValue("objectId", objectId);
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("timestamp", timestamp);
        await command.ExecuteNonQueryAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetCapabilities_InvalidTimeInfo_DoesNotAdvertiseTimeDimension()
    {
        // Layer metadata updates do not validate that the configured
        // StartTimeField actually exists as a Date/DateTime attribute. If we
        // advertise a time dimension solely because TimeInfo.StartTimeField is
        // non-empty, GetCapabilities will publish an unusable dimension that
        // OgcTemporalFilterParser cannot fulfill (the layer's AttributeFields
        // do not contain that field as Date/DateTime). The WMTS handler must
        // therefore gate the dimension on the same opt-in resolvability check
        // used by TryResolveTemporalRangeV2Async.
        await ConfigureLayerWithInvalidTimeInfoAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().NotContain("<ows:Identifier>time</ows:Identifier>");
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_InvalidTimeInfo_WithTime_IgnoresTime()
    {
        // WMTS ignores dimensions that the layer does not advertise.
        await ConfigureLayerWithInvalidTimeInfoAsync();

        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad" +
            "&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png";
        var baseline = await _fixture.Client.GetAsync(url);
        baseline.StatusCode.Should().Be(HttpStatusCode.OK);
        var expected = await baseline.Content.ReadAsByteArrayAsync();

        var response = await _fixture.Client.GetAsync(url + "&time=2024-06-15T12:00:00Z");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(expected);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_NonTerrainLayer_WithElevation_IgnoresElevation()
    {
        // WMTS ignores dimensions that the layer does not advertise.
        await ClearLayerTemporalAsync();

        var url =
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad" +
            "&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png";
        var baseline = await _fixture.Client.GetAsync(url);
        baseline.StatusCode.Should().Be(HttpStatusCode.OK);
        var expected = await baseline.Content.ReadAsByteArrayAsync();

        var response = await _fixture.Client.GetAsync(url + "&elevation=400");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(expected);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task Wmts_GetTile_NonTerrainLayer_WithoutElevation_ReturnsTile()
    {
        // Omitting elevation must behave exactly as before for ordinary layers: the layer
        // advertises no elevation dimension, so the request is a plain GetTile. (The
        // "default 100 when omitted" behavior applies only to the Terrain layer that
        // advertises the dimension and is exercised by the WMTS CITE suite.)
        await ClearLayerTemporalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&FORMAT=image/png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        (await response.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
    }

    private Task ConfigureLayerAsTimeAwareAsync()
    {
        // Time info lives on MetadataV2Object.Temporal.
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            temporal: new MetadataV2ObjectTemporal { StartTimeField = "timestamp" });
        return Task.CompletedTask;
    }

    private Task ConfigureLayerWithInvalidTimeInfoAsync()
    {
        // The seeded "name" attribute is a string column, not a Date/DateTime,
        // so configuring it as StartTimeField simulates the misconfiguration
        // the metadata update path allows today (no field-type validation).
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            temporal: new MetadataV2ObjectTemporal { StartTimeField = "name" });
        return Task.CompletedTask;
    }

    private Task ClearLayerTemporalAsync()
    {
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
        return Task.CompletedTask;
    }
}
