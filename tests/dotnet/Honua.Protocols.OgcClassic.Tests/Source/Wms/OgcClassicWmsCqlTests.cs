// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
public sealed class OgcClassicWmsCqlTests : IAsyncLifetime
{
    private const string MatchName = "WmsCqlMatchRow";
    private const string ExcludedName = "WmsCqlExcludedRow";
    private const string BaseWmsUrl =
        $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&VERSION=1.3.0" +
        "&CRS=CRS:84&BBOX=-123,37,-122,38&WIDTH=64&HEIGHT=64&LAYERS=" + WebAppFixture.TestOgcLayerName;

    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
        await InsertPointFeatureAsync(MatchName);
        await InsertPointFeatureAsync(ExcludedName);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetFeatureInfo_CqlFilterAndHtml_FiltersPostGisRowsAndSanitizesErrors()
    {
        var (matchStatus, matchType, matchBody) = await GetFeatureInfoHtmlAsync("name = 'WmsCqlMatchRow'");
        matchStatus.Should().Be(HttpStatusCode.OK, matchBody);
        matchType.Should().Be("text/html");
        matchBody.Should().Contain(MatchName).And.NotContain(ExcludedName);

        var (missStatus, _, missBody) = await GetFeatureInfoHtmlAsync("name = 'WmsCqlNoSuchRow'");
        missStatus.Should().Be(HttpStatusCode.OK, missBody);
        missBody.Should().Contain("No features found.").And.NotContain(MatchName);

        var (badStatus, _, badBody) = await GetFeatureInfoHtmlAsync("BOGUS(name) = 1");
        badStatus.Should().Be(HttpStatusCode.BadRequest, badBody);
        badBody.Should().Contain("InvalidParameterValue")
            .And.Contain("Invalid CQL_FILTER expression.")
            .And.NotContain("BOGUS");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_CqlFilterAndPng8_RendersOnlyMatchingPostGisRows()
    {
        var (matchStatus, matchType, matchBytes) = await GetMapAsync("image/png8", "name = 'WmsCqlMatchRow'");
        matchStatus.Should().Be(HttpStatusCode.OK);
        matchType.Should().Be("image/png");
        matchBytes[25].Should().Be(3);
        CountNonWhitePixels(matchBytes).Should().BeGreaterThan(0);

        var (missStatus, _, missBytes) = await GetMapAsync("image/png8", "name = 'WmsCqlNoSuchRow'");
        missStatus.Should().Be(HttpStatusCode.OK);
        CountNonWhitePixels(missBytes).Should().Be(0);
    }

    private async Task InsertPointFeatureAsync(string name)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326), jsonb_build_object('name', @name));
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("name", name);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<(HttpStatusCode Status, string? ContentType, string Body)> GetFeatureInfoHtmlAsync(string cqlFilter)
    {
        var url = $"{BaseWmsUrl}&REQUEST=GetFeatureInfo&QUERY_LAYERS={WebAppFixture.TestOgcLayerName}&INFO_FORMAT=text/html&I=32&J=32" +
            $"&CQL_FILTER={Uri.EscapeDataString(cqlFilter)}";
        using var response = await _fixture.Client.GetAsync(url);
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsStringAsync());
    }

    private async Task<(HttpStatusCode Status, string? ContentType, byte[] Bytes)> GetMapAsync(string format, string cqlFilter)
    {
        var url = $"{BaseWmsUrl}&REQUEST=GetMap&STYLES=&FORMAT={Uri.EscapeDataString(format)}" +
            $"&CQL_FILTER={Uri.EscapeDataString(cqlFilter)}";
        using var response = await _fixture.Client.GetAsync(url);
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsByteArrayAsync());
    }

    private static int CountNonWhitePixels(byte[] imageBytes)
    {
        using var bitmap = SKBitmap.Decode(imageBytes)!;
        var count = 0;
        for (var y = 0; y < bitmap.Height; y++)
        {
            count += CountNonWhiteRowPixels(bitmap, y);
        }

        return count;
    }

    private static int CountNonWhiteRowPixels(SKBitmap bitmap, int y)
    {
        var count = 0;
        for (var x = 0; x < bitmap.Width; x++)
        {
            var c = bitmap.GetPixel(x, y);
            if (c.Red < 250 || c.Green < 250 || c.Blue < 250)
            {
                count++;
            }
        }

        return count;
    }
}
