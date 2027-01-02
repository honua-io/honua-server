// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Shared.Models;
using Honua.Server.Features.Protocols.Zarr;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Formats;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Collection("Database")]
[Protocol(TestProtocols.Zarr)]
[Operation(Operations.ZarrAdmin)]
public class ZarrEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores")]
    public async Task RegisterZarr_WithMissingName_Returns400()
    {
        var request = new
        {
            layerId = 1,
            name = string.Empty,
            provider = "AwsS3",
            bucket = "test-bucket",
            rootPath = "datasets/example"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/zarr-stores", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores")]
    [SecurityTest]
    public async Task RegisterZarr_WithTraversalRootPath_Returns400()
    {
        var request = new
        {
            layerId = 1,
            name = "bad-path",
            provider = "AwsS3",
            bucket = "test-bucket",
            rootPath = "../etc/passwd"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/zarr-stores", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTheory]
    [InlineData("name", "bad\r\n[ERR] forged")]
    [InlineData("description", "desc\r\nforged")]
    [InlineData("bucket", "../../169.254.169.254/latest/meta-data/")]
    [InlineData("bucket", "test-bucket\r\nforged")]
    [InlineData("bucket", "test..bucket")]
    [InlineData("bucket", ".")]
    [InlineData("rootPath", "datasets/example\r\nforged.zarr")]
    [InlineData("rootPath", "http://169.254.169.254/latest/meta-data/")]
    [InlineData("rootPath", "file:///etc/passwd")]
    [Endpoint("POST /api/v1/admin/zarr-stores")]
    public async Task RegisterZarr_WithUnsafeInputFields_Returns400BeforeLayerLookup(string field, string value)
    {
        // Use a non-existent layerId (99999) to verify validation rejects with 400 before layer lookup (404).
        var request = new
        {
            layerId = 99999,
            name = field == "name" ? value : "valid-name",
            description = field == "description" ? value : null,
            provider = "AwsS3",
            bucket = field == "bucket" ? value : "test-bucket",
            rootPath = field == "rootPath" ? value : "datasets/example.zarr"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/zarr-stores", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores")]
    public async Task RegisterZarr_WithOverLengthName_Returns400()
    {
        var request = new
        {
            layerId = 99999,
            name = new string('a', 256),
            provider = "AwsS3",
            bucket = "test-bucket",
            rootPath = "datasets/example.zarr"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/zarr-stores", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores")]
    public async Task RegisterZarr_WithMissingLayer_Returns404()
    {
        var request = new
        {
            layerId = 99999,
            name = "missing-layer-zarr",
            provider = "AwsS3",
            bucket = "test-bucket",
            rootPath = "missing-layer.zarr"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/zarr-stores", request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/zarr-stores")]
    public async Task ListZarr_WithoutLayerId_Returns400()
    {
        var response = await _client.GetAsync("/api/v1/admin/zarr-stores");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/zarr-stores/{id}")]
    public async Task GetZarr_WithNonexistentId_Returns404()
    {
        var response = await _client.GetAsync("/api/v1/admin/zarr-stores/99999");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/zarr-stores/{id}")]
    public async Task DeleteZarr_WithNonexistentId_Returns404()
    {
        var response = await _client.DeleteAsync("/api/v1/admin/zarr-stores/99999");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores/{id}/refresh")]
    public async Task RefreshZarr_WithNonexistentId_Returns404()
    {
        var response = await _client.PostAsync("/api/v1/admin/zarr-stores/99999/refresh", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores")]
    public async Task ZarrCrud_RegisterListGetDelete_Lifecycle()
    {
        var request = new
        {
            layerId = 1,
            name = "lifecycle-test-zarr",
            description = "Integration test Zarr store",
            provider = "AwsS3",
            bucket = "test-bucket",
            rootPath = "datasets/lifecycle.zarr"
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/zarr-stores", request);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        using var createDoc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        var id = createDoc.RootElement.GetProperty("id").GetInt64();
        id.Should().BeGreaterThan(0);
        createDoc.RootElement.GetProperty("name").GetString().Should().Be("lifecycle-test-zarr");
        createDoc.RootElement.GetProperty("rootPath").GetString().Should().Be("datasets/lifecycle.zarr");

        var listResponse = await _client.GetAsync("/api/v1/admin/zarr-stores?layerId=1");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var listDoc = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
        listDoc.RootElement.GetArrayLength().Should().BeGreaterOrEqualTo(1);
        listDoc.RootElement.EnumerateArray()
            .Should().Contain(e => e.GetProperty("id").GetInt64() == id);

        var getResponse = await _client.GetAsync($"/api/v1/admin/zarr-stores/{id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var deleteResponse = await _client.DeleteAsync($"/api/v1/admin/zarr-stores/{id}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterDeleteResponse = await _client.GetAsync($"/api/v1/admin/zarr-stores/{id}");
        afterDeleteResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/zarr-stores/{id}/refresh")]
    public async Task RefreshZarr_SupersededScanCompletingAfterNewerVersion_PreservesNewerMetadata()
    {
        const string root = "datasets/race-cube";
        var store = _fixture.Services.GetRequiredService<IZarrStore>();
        var registration = await store.RegisterAsync(new ZarrRegistrationRequest
        {
            LayerId = 1,
            Name = "race-zarr",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "test-bucket",
            RootPath = root,
        });

        var (v1Reader, pausedOnTarget, releasePause) = CreatePausingRangeReader(
            BuildCubeReader(root, size: 4),
            root + "/temperature/.zarray");
        var v2Reader = BuildCubeReader(root, size: 8);
        var extractor = new ZarrMetadataExtractor();

        var staleRefresh = ZarrEndpoints.RescanAsync(CreateScan(registration, v1Reader, (store, extractor)), CancellationToken.None);
        await pausedOnTarget.WaitAsync(TimeSpan.FromSeconds(10));

        var current = await store.GetAsync(registration.Id);
        var newer = await ZarrEndpoints.RescanAsync(CreateScan(current!, v2Reader, (store, extractor)), CancellationToken.None);
        releasePause();
        var staleResult = await staleRefresh;

        var persisted = await store.GetAsync(registration.Id);
        persisted.Should().NotBeNull();
        persisted!.RootVersion.Should().Be(newer.RootVersion);
        persisted.Metadata!.Arrays.Single().Shape.Should().Equal(8, 8);
        staleResult.Metadata!.Arrays.Single().Shape.Should().Equal(8, 8);
    }

    private static ZarrEndpoints.ZarrRefreshScan CreateScan(
        ZarrRegistration registration,
        ICloudRangeReader reader,
        (IZarrStore Store, ZarrMetadataExtractor Extractor) services) => new()
        {
            Registration = registration,
            Reader = reader,
            Store = services.Store,
            Extractor = services.Extractor,
            Logger = NullLogger<ZarrEndpointsLog>.Instance,
        };

    private static InMemoryZarrRangeReader BuildCubeReader(string root, int size)
        => new(ZarrFixtureBuilder.BuildGroupedZlib(
            root, size, size, size, size, (row, col) => (row * size) + col, 3857,
            -SpatialConstants.WebMercatorExtent, -SpatialConstants.WebMercatorExtent,
            SpatialConstants.WebMercatorExtent, SpatialConstants.WebMercatorExtent));

    private static (ICloudRangeReader Reader, Task PausedOnTarget, Action Release) CreatePausingRangeReader(
        ICloudRangeReader inner,
        string pauseKey)
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 1;
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(inner.Provider);
        reader.GetObjectSizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.GetObjectSizeAsync(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<CancellationToken>(2)));
        reader.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.GetObjectMetadataAsync(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<CancellationToken>(2)));
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var key = call.ArgAt<string>(1);
                var ct = call.ArgAt<CancellationToken>(4);
                if (string.Equals(key, pauseKey, StringComparison.Ordinal) && Interlocked.Exchange(ref armed, 0) == 1)
                {
                    paused.TrySetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                }

                return await inner.ReadRangeAsync(call.ArgAt<string>(0), key, call.ArgAt<long>(2), call.ArgAt<int>(3), ct)
                    .ConfigureAwait(false);
            });
        return (reader, paused.Task, () => release.TrySetResult());
    }
}
