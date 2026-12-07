// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Import.TileCachePackage;
using Honua.Server.Tests.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class TileCachePackageEndpointTests : IAsyncLifetime
{
    private const int CompactV2HeaderSize = 64;
    private const int CompactV2IndexEntries = 128 * 128;
    private const int CompactV2IndexSize = CompactV2IndexEntries * 8;

    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/tile-package")]
    public async Task ImportTilePackage_WithMissingTilesetId_ReturnsBadRequest()
    {
        using var content = new ByteArrayContent([1, 2, 3]);
        var response = await _client.PostAsync("/api/v1/admin/import/tile-package?fileName=x.tpkx", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("'tilesetId' is required");
    }

    [IntegrationTheory]
    [InlineData("minZoom=abc", "'minZoom' must be an integer")]
    [InlineData("maxZoom=1.5", "'maxZoom' must be an integer")]
    [InlineData("dryRun=maybe", "'dryRun' must be true or false")]
    [InlineData("dryRun=", "'dryRun' must be true or false")]
    [InlineData("minZoom=", "'minZoom' must be an integer")]
    [Endpoint("POST /api/v1/admin/import/tile-package")]
    public async Task ImportTilePackage_WithMalformedQueryValue_NamesTheParameter(string query, string expected)
    {
        using var content = new ByteArrayContent([1, 2, 3]);
        var response = await _client.PostAsync(
            $"/api/v1/admin/import/tile-package?tilesetId=demo&fileName=x.tpkx&{query}", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(expected);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/tile-package")]
    public async Task ImportTilePackage_WithUnknownFormat_ReturnsBadRequest()
    {
        using var content = new ByteArrayContent([1, 2, 3]);
        var response = await _client.PostAsync(
            "/api/v1/admin/import/tile-package?tilesetId=demo&fileName=x.gpkg", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/tile-package")]
    public async Task ImportTilePackage_DryRun_ReportsPlanWithoutWriting()
    {
        var package = BuildCompactV2Package(
            tiles: [(2, 5, Encoding.ASCII.GetBytes("PNGDATA"))], level: 3);
        using var content = new ByteArrayContent(package);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        var response = await _client.PostAsync(
            "/api/v1/admin/import/tile-package?tilesetId=dryrun-demo&fileName=demo.tpkx&dryRun=true", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("dataType").GetString().Should().Be("raster");
        doc.RootElement.GetProperty("tilesImported").GetInt32().Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/imported/{tileCacheId}/{z}/{x}/{y}")]
    public async Task ImportTilePackage_ThenServesTileAndTileSet()
    {
        var tileBytes = Encoding.ASCII.GetBytes("RASTER-TILE-BYTES");
        // global (z=3, row=2, col=5)
        var package = BuildCompactV2Package(tiles: [(2, 5, tileBytes)], level: 3);

        using var content = new ByteArrayContent(package);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        // The tileset id names a published layer the test client can read, so its tiles
        // serve under that layer's read policy.
        var tilesetId = await PublishedLayerResourceIdAsync();
        var importResponse = await _client.PostAsync(
            $"/api/v1/admin/import/tile-package?tilesetId={Uri.EscapeDataString(tilesetId)}&fileName=served.tpkx", content);
        importResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var importDoc = JsonDocument.Parse(await importResponse.Content.ReadAsStringAsync());
        var root = importDoc.RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();
        root.GetProperty("tilesImported").GetInt32().Should().Be(1);
        var tileCacheId = root.GetProperty("tileCacheId").GetString();
        tileCacheId.Should().NotBeNullOrEmpty();

        // Serving binding: TileJSON descriptor.
        var tileSetResponse = await _client.GetAsync($"/tiles/imported/{tileCacheId}");
        tileSetResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var tileSetDoc = JsonDocument.Parse(await tileSetResponse.Content.ReadAsStringAsync());
        tileSetDoc.RootElement.GetProperty("dataType").GetString().Should().Be("raster");
        tileSetDoc.RootElement.GetProperty("format").GetString().Should().Be("image/png");

        // Serving binding: actual tile bytes round-trip.
        var tileResponse = await _client.GetAsync($"/tiles/imported/{tileCacheId}/3/5/2");
        tileResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var served = await tileResponse.Content.ReadAsByteArrayAsync();
        served.Should().Equal(tileBytes);

        // Missing tile -> 404.
        var missing = await _client.GetAsync($"/tiles/imported/{tileCacheId}/3/99/99");
        await missing.AssertGeoServicesErrorAsync(404, allowEmpty: true);
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/imported/{tileCacheId}")]
    [Endpoint("GET /tiles/imported/{tileCacheId}/{z}/{x}/{y}")]
    public async Task ImportTilePackage_TilesetIdNamingNoLayer_IsNotServed()
    {
        var package = BuildCompactV2Package(
            tiles: [(2, 5, Encoding.ASCII.GetBytes("UNBOUND-TILE"))], level: 3);
        using var content = new ByteArrayContent(package);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        var importResponse = await _client.PostAsync(
            "/api/v1/admin/import/tile-package?tilesetId=unbound-demo&fileName=unbound.tpkx", content);
        importResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var importDoc = JsonDocument.Parse(await importResponse.Content.ReadAsStringAsync());
        var tileCacheId = importDoc.RootElement.GetProperty("tileCacheId").GetString();
        tileCacheId.Should().NotBeNullOrEmpty();

        // No published layer carries the id, so there is no read policy to apply: the
        // cache answers exactly like a missing one.
        var tileSetResponse = await _client.GetAsync($"/tiles/imported/{tileCacheId}");
        await tileSetResponse.AssertGeoServicesErrorAsync(404);

        var tileResponse = await _client.GetAsync($"/tiles/imported/{tileCacheId}/3/5/2");
        await tileResponse.AssertGeoServicesErrorAsync(404, allowEmpty: true);
    }

    [IntegrationTheory]
    [Endpoint("GET /tiles/imported/{tileCacheId}")]
    [Endpoint("GET /tiles/imported/{tileCacheId}/{z}/{x}/{y}")]
    [InlineData(ReadRestriction.RowFilter)]
    [InlineData(ReadRestriction.FieldMask)]
    public async Task ImportedTileCache_CallerReadPolicyRestrictsLayer_IsNotServed(ReadRestriction restriction)
    {
        var tileBytes = Encoding.ASCII.GetBytes("RESTRICTED-LAYER-TILE");
        var package = BuildCompactV2Package(tiles: [(2, 5, tileBytes)], level: 3);
        using var content = new ByteArrayContent(package);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var resource = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[WebAppFixture.TestLayerId];
        using var admin = _fixture.CreateAdminClient();
        var importResponse = await admin.PostAsync(
            $"/api/v1/admin/import/tile-package?tilesetId={Uri.EscapeDataString(resource.Metadata.Id)}&fileName=restricted.tpkx", content);
        importResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var importDoc = JsonDocument.Parse(await importResponse.Content.ReadAsStringAsync());
        var tileCacheId = importDoc.RootElement.GetProperty("tileCacheId").GetString();

        await using (await CallerReadPolicy.RestrictAsync(_fixture.Services, resource.Metadata.Name, restriction))
        {
            await (await admin.GetAsync($"/tiles/imported/{tileCacheId}")).AssertGeoServicesErrorAsync(404);
            var refused = await admin.GetAsync($"/tiles/imported/{tileCacheId}/3/5/2");
            await refused.AssertGeoServicesErrorAsync(404, allowEmpty: true);
        }

        var served = await admin.GetAsync($"/tiles/imported/{tileCacheId}/3/5/2");
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        (await served.Content.ReadAsByteArrayAsync()).Should().Equal(tileBytes);
    }

    [IntegrationTest]
    [Endpoint("GET /tiles/imported/{tileCacheId}")]
    public async Task GetImportedTileSet_UnknownCache_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/tiles/imported/tilecache:nope:nope:deadbeef");
        await response.AssertGeoServicesErrorAsync(404);
    }

    private Task<string> PublishedLayerResourceIdAsync() => PublishedLayerResourceIdAsync(_fixture);

    internal static async Task<string> PublishedLayerResourceIdAsync(WebAppFixture fixture)
    {
        // A numeric collection id is a service-local layer index and is shared across
        // services, so bind by the resource id, which names exactly one layer.
        var graphProvider = fixture.Services.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync();
        var resourceId = snapshot.Graph.Resources
            .Select(resource => resource.Metadata.Id)
            .FirstOrDefault(id => ImportedTileCacheAccess.ResolveSources(snapshot, id, (_, _, _) => true).Count > 0);
        resourceId.Should().NotBeNullOrEmpty("the seeded host publishes at least one layer");
        return resourceId!;
    }

    internal static byte[] BuildCompactV2Package((int Row, int Col, byte[] Bytes)[] tiles, int level)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "root.json", Encoding.UTF8.GetBytes($$"""
                {
                  "name": "Demo",
                  "tileBundlesPath": "./tile",
                  "storageInfo": { "storageFormat": "esriMapCacheStorageModeCompactV2", "packetSize": 128 },
                  "tileInfo": {
                    "rows": 256, "cols": 256, "format": "PNG",
                    "spatialReference": { "wkid": 3857, "latestWkid": 3857 },
                    "origin": { "x": -20037508.342789244, "y": 20037508.342789244 },
                    "lods": [ { "level": {{level.ToString(CultureInfo.InvariantCulture)}}, "resolution": {{MercatorResolution(level)}} } ]
                  }
                }
                """));

            WriteEntry(archive, $"tile/L{level:D2}/R0000C0000.bundle", BuildBundle(tiles));
        }

        return buffer.ToArray();
    }

    private static byte[] BuildBundle((int Row, int Col, byte[] Bytes)[] tiles)
    {
        var dataStart = CompactV2HeaderSize + CompactV2IndexSize;
        using var ms = new MemoryStream();
        var header = new byte[CompactV2HeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), CompactV2IndexEntries);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12, 4), 5);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32, 8), 40);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(60, 4), CompactV2IndexSize);
        ms.Write(header);

        var index = new byte[CompactV2IndexSize];
        using var blob = new MemoryStream();
        long cursor = dataStart;
        foreach (var (row, col, bytes) in tiles)
        {
            var entry = (row * 128) + col;
            long packed = ((long)bytes.Length << 40) | cursor;
            BinaryPrimitives.WriteInt64LittleEndian(index.AsSpan(entry * 8, 8), packed);
            blob.Write(bytes);
            cursor += bytes.Length;
        }

        ms.Write(index);
        ms.Write(blob.ToArray());
        return ms.ToArray();
    }

    private static string MercatorResolution(int level)
    {
        var resolution0 = (2d * 20037508.342789244) / 256d;
        return (resolution0 / Math.Pow(2d, level)).ToString("R", CultureInfo.InvariantCulture);
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] content)
    {
        var entry = archive.CreateEntry(name);
        using var s = entry.Open();
        s.Write(content);
    }
}
