// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Collection("Database")]
[Protocol(TestProtocols.Zarr)]
[Operation(Operations.ZarrAdmin)]
public sealed class ZarrStoreDurabilityEndpointTests : IAsyncLifetime
{
    private const string CubeRoot = "cubes/durable-cube";

    private const string CubeBucket = "durable-bucket";

    private const int CubeLayerId = 1;

    private const string TileRoute = "/api/v1/datacubes/1/tiles/WebMercatorQuad/0/0/0";

    private readonly Dictionary<string, byte[]> _objects = ZarrFixtureBuilder.BuildGroupedZlib(
        CubeRoot, 4, 4, 2, 2, (row, col) => (row * 4) + col, 3857,
        -SpatialConstants.WebMercatorExtent, -SpatialConstants.WebMercatorExtent,
        SpatialConstants.WebMercatorExtent, SpatialConstants.WebMercatorExtent);

    private readonly WebAppFixture _fixture;

    public ZarrStoreDurabilityEndpointTests()
    {
        var reader = new VersionedZarrRangeReader(_objects);
        _fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<ICloudRangeReader>();
            services.AddSingleton<ICloudRangeReader>(reader);
        });
    }

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/zarr-stores/{id}")]
    [Endpoint("GET /api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}")]
    public async Task GetZarrStore_AfterHostRestart_ReturnsRegistrationAndStillServesTiles()
    {
        _fixture.Services.GetRequiredService<IZarrStore>().GetType().Name.Should().Be("PostgresZarrStore");
        var id = await RegisterAndScanAsync();
        await AssertTileServedAsync();

        await _fixture.RestartHostAsync();

        var get = await _fixture.Client.GetAsync($"/api/v1/admin/zarr-stores/{id}");
        get.StatusCode.Should().Be(HttpStatusCode.OK, await get.Content.ReadAsStringAsync());
        using var registration = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        registration.RootElement.GetProperty("rootPath").GetString().Should().Be(CubeRoot);
        registration.RootElement.GetProperty("primaryVariable").GetString().Should().Be("temperature");
        registration.RootElement.GetProperty("metadataScannedAt").ValueKind.Should().Be(JsonValueKind.String);
        await AssertTileServedAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores/{id}/refresh")]
    public async Task RefreshZarrStore_SuccessfulScan_PersistsRootVersionAndNoCloudRasterRow()
    {
        var id = await RegisterAndScanAsync();

        using var scope = _fixture.Services.CreateScope();
        var zarrStore = scope.ServiceProvider.GetRequiredService<IZarrStore>();
        var persisted = await zarrStore.GetAsync(id);
        persisted!.RootVersion.Should().StartWith(".zgroup#");
        var cogRegistrations = await scope.ServiceProvider.GetRequiredService<ICogStore>().ListByLayerAsync(CubeLayerId);
        cogRegistrations.Should().NotContain(
            cog => cog.Bucket == CubeBucket,
            "Zarr registrations are never written to the COG catalog");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores/{id}/refresh")]
    [Endpoint("GET /api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}")]
    public async Task RefreshZarrStore_RootRewrittenAndRescanFails_StopsServingStaleMetadata()
    {
        var id = await RegisterAndScanAsync();
        await AssertTileServedAsync();

        _objects[CubeRoot + "/.zgroup"] = Encoding.UTF8.GetBytes("{\"zarr_format\":2,\"rewritten\":true}");
        _objects[CubeRoot + "/temperature/.zarray"] = Encoding.UTF8.GetBytes("{\"zarr_format\":2}");

        var refresh = await _fixture.Client.PostAsync($"/api/v1/admin/zarr-stores/{id}/refresh", null);
        refresh.IsSuccessStatusCode.Should().BeFalse(await refresh.Content.ReadAsStringAsync());

        using var registration = JsonDocument.Parse(
            await _fixture.Client.GetStringAsync($"/api/v1/admin/zarr-stores/{id}"));
        registration.RootElement.GetProperty("variableCount").ValueKind.Should().Be(
            JsonValueKind.Null, "metadata from the previous root version must not be reported");
        registration.RootElement.GetProperty("metadataScannedAt").ValueKind.Should().Be(JsonValueKind.Null);
        var tile = await _fixture.Client.GetAsync(TileRoute);
        tile.StatusCode.Should().Be(HttpStatusCode.NotFound, "tiles must not render from the previous root's metadata");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores/{id}/refresh")]
    public async Task RefreshZarrStore_RootUnchanged_KeepsServingAfterRepeatedRefresh()
    {
        var id = await RegisterAndScanAsync();

        var refresh = await _fixture.Client.PostAsync($"/api/v1/admin/zarr-stores/{id}/refresh", null);

        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());
        await AssertTileServedAsync();
    }

    private async Task<long> RegisterAndScanAsync()
    {
        var register = await _fixture.Client.PostAsJsonAsync("/api/v1/admin/zarr-stores", new
        {
            layerId = CubeLayerId,
            name = "durable-cube",
            provider = "AwsS3",
            bucket = CubeBucket,
            rootPath = CubeRoot,
        });
        register.StatusCode.Should().Be(HttpStatusCode.Created, await register.Content.ReadAsStringAsync());
        using var created = JsonDocument.Parse(await register.Content.ReadAsStringAsync());
        var id = created.RootElement.GetProperty("id").GetInt64();

        var refresh = await _fixture.Client.PostAsync($"/api/v1/admin/zarr-stores/{id}/refresh", null);
        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());
        return id;
    }

    private async Task AssertTileServedAsync()
    {
        var tile = await _fixture.Client.GetAsync(TileRoute);
        var body = await tile.Content.ReadAsByteArrayAsync();
        tile.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(body));
        tile.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        MiniPngDecoder.Decode(body).Pixel(0, 0).A.Should().Be(255);
    }

    private sealed class VersionedZarrRangeReader(Dictionary<string, byte[]> objects) : ICloudRangeReader
    {
        private readonly InMemoryZarrRangeReader _inner = new(objects);

        public CloudStorageProvider Provider => _inner.Provider;

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
            => _inner.ReadRangeAsync(bucket, key, offset, length, cancellationToken);

        public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
            => _inner.ReadRangeStreamAsync(bucket, key, offset, length, cancellationToken);

        public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => _inner.GetObjectSizeAsync(bucket, key, cancellationToken);

        public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
        {
            if (!objects.TryGetValue(key, out var content))
            {
                throw new FileNotFoundException(key);
            }

            return Task.FromResult(new CloudObjectMetadata
            {
                SizeBytes = content.Length,
                ETag = Convert.ToHexString(SHA256.HashData(content)),
            });
        }
    }
}
