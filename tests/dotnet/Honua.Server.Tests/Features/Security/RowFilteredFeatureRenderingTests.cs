// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Server.Tests.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Security;

// Drawing a layer is a read: the caller's row filter removes a feature from the picture exactly as it does from a query.
// A cached tile draws every layer of the service, so every layer is filtered.
[Collection("Database")]
[Protocol(TestProtocols.MapServer, TestProtocols.Wms13)]
public sealed class RowFilteredFeatureRenderingTests : IAsyncLifetime
{
    private const string Extent = "-123,37,-122,38";
    private const string WmsGetMap =
        $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap" +
        $"&CRS=CRS:84&BBOX={Extent}&WIDTH=64&HEIGHT=64&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png";
    private const string MapServerExport =
        $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export?bbox={Extent}&bboxSR=4326" +
        "&size=64,64&format=png&transparent=false&layers=show:0&f=image";
    private const string MapServerTileContainingFeature = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/tile/4/6/2";

    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
        await InsertPointFeatureAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/tile/{z}/{y}/{x}")]
    [InlineData(WmsGetMap)]
    [InlineData(MapServerExport)]
    [InlineData(MapServerTileContainingFeature)]
    public async Task RenderedImage_RowFilteredFeature_IsNotDrawn(string url)
    {
        (await CountDrawnPixelsAsync(url)).Should().BeGreaterThan(0, "the unfiltered feature is drawn");

        var policies = new List<CallerReadPolicy>();
        try
        {
            foreach (var resource in _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId.Values)
            {
                policies.Add(await CallerReadPolicy.RestrictAsync(_fixture.Services, resource.Metadata.Name, ReadRestriction.RowFilter));
            }

            (await CountDrawnPixelsAsync(url)).Should().Be(0, "a row the caller may not read is never drawn");
        }
        finally
        {
            foreach (var policy in policies)
            {
                await policy.DisposeAsync();
            }
        }
    }

    private async Task<int> CountDrawnPixelsAsync(string url)
    {
        using var response = await _fixture.Client.GetAsync(url);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        using var bitmap = SKBitmap.Decode(bytes)!;
        return Enumerable.Range(0, bitmap.Height)
            .SelectMany(y => Enumerable.Range(0, bitmap.Width).Select(x => bitmap.GetPixel(x, y)))
            .Count(IsDrawn);
    }

    private static bool IsDrawn(SKColor pixel)
        => pixel.Alpha > 0 && (pixel.Red < 250 || pixel.Green < 250 || pixel.Blue < 250);

    private async Task InsertPointFeatureAsync()
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326), jsonb_build_object('name', 'drawn-row'));
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        await command.ExecuteNonQueryAsync();
    }
}
