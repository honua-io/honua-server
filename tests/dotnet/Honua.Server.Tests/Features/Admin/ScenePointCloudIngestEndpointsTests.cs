// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Scene;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public class ScenePointCloudIngestEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "scene-pcloud-ingest-admin-key";
    private const string IngestUrl = "/api/v1/admin/scenes/ingest/pointcloud";

    private readonly WebAppFixture _fixture;
    private readonly string _outputRoot;
    private HttpClient _client = null!;

    public ScenePointCloudIngestEndpointsTests()
    {
        // Generated tilesets must land in a temp directory rather than the
        // server's default content-root-relative "scenes-generated" folder, so
        // an end-to-end ingest never leaks artifacts into the source tree.
        // The second segment is a generated "honua-pcloud-it-{guid}" literal, so
        // it can never be rooted and silently discard Path.GetTempPath().
        _outputRoot = Path.Join(Path.GetTempPath(), $"honua-pcloud-it-{Guid.NewGuid():N}");
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("SceneGeneration:OutputRoot", _outputRoot);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        if (Directory.Exists(_outputRoot))
        {
            Directory.Delete(_outputRoot, recursive: true);
        }
    }

    private static MultipartFormDataContent BuildUpload(byte[] document, params (string Key, string Value)[] fields)
    {
        var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(document);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(fileContent, "file", "cloud.las");
        foreach (var (key, value) in fields)
        {
            content.Add(new StringContent(value, Encoding.UTF8), key);
        }
        return content;
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_Copc_RequiresSynchronousExecution()
    {
        var fixturePath = RepositoryPaths.Resolve(
            "tests", "dotnet", "Honua.Worker.Gdal.Tests", "Fixtures", "PointCloudProof", "genuine-7.copc.laz");
        var document = await File.ReadAllBytesAsync(fixturePath);
        var sceneId = $"copc-ingest-{Guid.NewGuid():N}";

        using var disabledUpload = BuildUpload(document, ("sceneId", sceneId), ("servingFormat", "copc"), ("async", "true"));
        using var disabledResponse = await _client.PostAsync(IngestUrl, disabledUpload);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, disabledResponse.StatusCode);

        _fixture.Services.GetRequiredService<IOptions<SceneGenerationServerOptions>>().Value.EnableExperimentalAsyncJobs = true;
        using var enabledUpload = BuildUpload(document, ("sceneId", sceneId), ("servingFormat", "copc"), ("async", "true"));
        using var enabledResponse = await _client.PostAsync(IngestUrl, enabledUpload);
        Assert.Equal(HttpStatusCode.BadRequest, enabledResponse.StatusCode);
        Assert.Contains("Direct COPC ingest requires synchronous execution.", await enabledResponse.Content.ReadAsStringAsync());

        using var syncUpload = BuildUpload(document, ("sceneId", sceneId), ("servingFormat", "copc"));
        using var syncResponse = await _client.PostAsync(IngestUrl, syncUpload);
        Assert.Equal(HttpStatusCode.Created, syncResponse.StatusCode);
        var scene = await syncResponse.Content.ReadFromJsonAsync<PointCloudIngestResponse>();
        Assert.NotNull(scene);
        Assert.Equal("copc", scene.ServingFormat);
        Assert.Equal(sceneId, scene.SceneId);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_AgentAdministrator_RequiresHumanAndLeavesSceneAbsent()
    {
        var sceneId = $"agent-denied-{Guid.NewGuid():N}";
        var key = await _fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "scene-ingest-agent", ["admin", "agent"], null, "test", CancellationToken.None);
        using var agent = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", key.Key));
        using var upload = BuildUpload(PointCloudSceneFixtures.ColoredGridGeographic(),
            ("sceneId", sceneId), ("requiresAuth", "false"));

        using var response = await agent.PostAsync(IngestUrl, upload);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("ask one to make this change in Console", await response.Content.ReadAsStringAsync());
        var registry = _fixture.Services.GetRequiredService<ISceneDatasetRegistry>();
        Assert.Null(await registry.FindAsync(sceneId));
        Assert.False(Directory.Exists(Path.Join(_outputRoot, sceneId)));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_Unauthenticated_Returns401()
    {
        using var unauth = _fixture.CreateClient();
        using var upload = BuildUpload(PointCloudSceneFixtures.ColoredGridGeographic());

        var response = await unauth.PostAsync(IngestUrl, upload);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_EmptyFile_Returns400()
    {
        using var upload = BuildUpload(Array.Empty<byte>());

        var response = await _client.PostAsync(IngestUrl, upload);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_MalformedDocument_Returns400()
    {
        using var upload = BuildUpload(Encoding.UTF8.GetBytes("this is not a LAS point cloud"));

        var response = await _client.PostAsync(IngestUrl, upload);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_LazCompressed_WithoutWorker_Returns400()
    {
        // The default fixture has no live point-cloud worker, so the auto-dispatch
        // submits the pcloud.translate plan, the runtime cannot run it, and
        // the decompression failure surfaces as a 400 problem-detail — the
        // compressed buffer is still never tiled by the managed reader.
        using var upload = BuildUpload(
            PointCloudSceneFixtures.MarkCompressed(PointCloudSceneFixtures.ColoredGridGeographic()),
            ("sceneId", "pcloud-laz-rejected"));

        var response = await _client.PostAsync(IngestUrl, upload);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_LazCompressed_WithDecompressor_Returns201AndServesTileset()
    {
        // With a decompressor registered, a LAZ upload is routed through
        // the worker, which returns uncompressed geographic LAS; the managed tiler
        // then tiles it inline exactly as for a natively-uploaded LAS. A fake
        // factory stands in for the out-of-tree PDAL worker so the dispatch path
        // is exercised end-to-end without a live PDAL install.
        // Second segment is a generated relative literal, so it can never be
        // rooted and silently discard Path.GetTempPath().
        var outputRoot = Path.Join(Path.GetTempPath(), $"honua-pcloud-laz-{Guid.NewGuid():N}");
        var fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IPointCloudDecompressorFactory>(
                new FakePointCloudDecompressorFactory(PointCloudSceneFixtures.ColoredGridGeographic()))
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("SceneGeneration:OutputRoot", outputRoot);
            });
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            using var upload = BuildUpload(
                PointCloudSceneFixtures.MarkCompressed(PointCloudSceneFixtures.ColoredGridGeographic()),
                ("sceneId", "pcloud-laz-ingested"),
                ("editionGate", "enterprise"));

            var response = await client.PostAsync(IngestUrl, upload);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<PointCloudIngestResponse>();
            Assert.NotNull(body);
            Assert.Equal("pcloud-laz-ingested", body!.SceneId);
            Assert.Equal(256, body.PointCount);

            var tileset = await client.GetAsync("/scenes/pcloud-laz-ingested/tileset.json");
            Assert.Equal(HttpStatusCode.OK, tileset.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
            if (Directory.Exists(outputRoot))
            {
                Directory.Delete(outputRoot, recursive: true);
            }
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_LazDeclaringMorePointsThanTheBudget_Returns413WithoutDecompressing()
    {
        var decompressor = new FakePointCloudDecompressorFactory(PointCloudSceneFixtures.ColoredGridGeographic());
        var fixture = CreateDecompressorFixture(decompressor, _outputRoot);
        await fixture.InitializeAsync();
        try
        {
            var laz = PointCloudSceneFixtures.MarkCompressed(PointCloudSceneFixtures.ColoredGridGeographic());
            BinaryPrimitives.WriteUInt32LittleEndian(laz.AsSpan(107, 4), uint.MaxValue);
            using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            using var upload = BuildUpload(laz, ("sceneId", "pcloud-laz-too-large"));

            var response = await client.PostAsync(IngestUrl, upload);

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            Assert.Equal(0, decompressor.Calls);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_CompressedLatLon_WithoutProjectedEpsg_PreservesAxisOrder()
    {
        var outputRoot = Path.Join(Path.GetTempPath(), $"honua-pcloud-laz-latlon-{Guid.NewGuid():N}");
        // Fake decompressor returns verbatim (lat, lon) coordinates because the worker skips
        // reprojection when sourceEpsg is absent or geographic.
        var latLonLas = PointCloudSceneFixtures.ColoredGridGeographic(originLon: 37.5, originLat: -122.5);
        var fakeFactory = new FakePointCloudDecompressorFactory(latLonLas);
        var fixture = CreateDecompressorFixture(fakeFactory, outputRoot);
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            await PostAndAssertLatLonBoundsAsync(client, fakeFactory, (latLonLas, "pcloud-laz-latlon-none", null));
            await PostAndAssertLatLonBoundsAsync(client, fakeFactory, (latLonLas, "pcloud-laz-latlon-4326", "EPSG:4326"));
        }
        finally
        {
            await fixture.DisposeAsync();
            if (Directory.Exists(outputRoot))
            {
                Directory.Delete(outputRoot, recursive: true);
            }
        }
    }

    private static WebAppFixture CreateDecompressorFixture(FakePointCloudDecompressorFactory fakeFactory, string outputRoot)
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IPointCloudDecompressorFactory>(fakeFactory)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("SceneGeneration:OutputRoot", outputRoot);
            });

    private static async Task PostAndAssertLatLonBoundsAsync(
        HttpClient client,
        FakePointCloudDecompressorFactory fakeFactory,
        (byte[] Las, string SceneId, string? SourceEpsg) request)
    {
        var fields = new List<(string Key, string Value)>
        {
            ("sceneId", request.SceneId),
            ("sourceCrsAxisOrder", "latlon"),
            ("editionGate", "enterprise"),
        };
        if (request.SourceEpsg is not null)
        {
            fields.Add(("sourceEpsg", request.SourceEpsg));
        }

        using var upload = BuildUpload(PointCloudSceneFixtures.MarkCompressed(request.Las), [.. fields]);
        var response = await client.PostAsync(IngestUrl, upload);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PointCloudIngestResponse>();
        Assert.NotNull(body);
        Assert.NotNull(body!.BoundingRegionDegrees);
        Assert.InRange(body.BoundingRegionDegrees![0], -123.0, -122.0);
        Assert.InRange(body.BoundingRegionDegrees[1], 37.0, 38.0);
        Assert.Null(fakeFactory.LastSourceSrs);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_ProjectedSourceEpsg_WithDecompressor_ReprojectsAndServesTileset()
    {
        // A projected sourceEpsg on an (uncompressed) LAS upload also routes through
        // the worker for reprojection to geographic EPSG:4979 before tiling.
        // Second segment is a generated relative literal, so it can never be
        // rooted and silently discard Path.GetTempPath().
        var outputRoot = Path.Join(Path.GetTempPath(), $"honua-pcloud-proj-{Guid.NewGuid():N}");
        var fakeFactory = new FakePointCloudDecompressorFactory(PointCloudSceneFixtures.ColoredGridGeographic());
        var fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IPointCloudDecompressorFactory>(fakeFactory)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("SceneGeneration:OutputRoot", outputRoot);
            });
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            using var upload = BuildUpload(
                PointCloudSceneFixtures.ColoredGridGeographic(),
                ("sceneId", "pcloud-proj-ingested"),
                ("sourceEpsg", "EPSG:32610"),
                ("editionGate", "enterprise"));

            var response = await client.PostAsync(IngestUrl, upload);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal("EPSG:32610", fakeFactory.LastSourceSrs);
        }
        finally
        {
            await fixture.DisposeAsync();
            if (Directory.Exists(outputRoot))
            {
                Directory.Delete(outputRoot, recursive: true);
            }
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_InvalidSourceEpsg_Returns400()
    {
        using var upload = BuildUpload(
            PointCloudSceneFixtures.ColoredGridGeographic(),
            ("sceneId", "pcloud-bad-epsg"),
            ("sourceEpsg", "EPSG:32610; rm -rf /"));

        var response = await _client.PostAsync(IngestUrl, upload);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_ValidLas_Returns201AndServesTileset()
    {
        using var upload = BuildUpload(
            PointCloudSceneFixtures.ColoredGridGeographic(),
            ("sceneId", "pcloud-ingest-it"),
            ("displayName", "Point Cloud Ingest IT"),
            ("editionGate", "enterprise"));

        var response = await _client.PostAsync(IngestUrl, upload);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PointCloudIngestResponse>();
        Assert.NotNull(body);
        Assert.Equal("pcloud-ingest-it", body!.SceneId);
        Assert.Equal(256, body.PointCount);
        Assert.True(body.TileCount >= 1);
        Assert.True(body.HasColor);
        Assert.EndsWith("/scenes/pcloud-ingest-it/tileset.json", body.TilesetUrl);

        // The registered tileset must be servable through the standard scene path.
        var tileset = await _client.GetAsync("/scenes/pcloud-ingest-it/tileset.json");
        Assert.Equal(HttpStatusCode.OK, tileset.StatusCode);
        var tilesetBody = await tileset.Content.ReadAsStringAsync();
        Assert.Contains("geometricError", tilesetBody);

        // A referenced .pnts tile must resolve through the asset-path serving route.
        var tile = await _client.GetAsync("/scenes/pcloud-ingest-it/points_0000.pnts");
        Assert.Equal(HttpStatusCode.OK, tile.StatusCode);
        var tileBytes = await tile.Content.ReadAsByteArrayAsync();
        // "pnts" magic in little-endian leading bytes.
        Assert.True(tileBytes.Length >= 4);
        Assert.Equal((byte)'p', tileBytes[0]);
        Assert.Equal((byte)'n', tileBytes[1]);
        Assert.Equal((byte)'t', tileBytes[2]);
        Assert.Equal((byte)'s', tileBytes[3]);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_LiteralRoute_AcceptsValidUpload()
    {
        // Issues the POST against the literal route string so the API-surface
        // drift scanner (EndpointRegistryDriftTests) can match this method body
        // to the "POST /api/v1/admin/scenes/ingest/pointcloud" registry entry; the
        // other tests in this class reach the route through the IngestUrl
        // constant, which the source scanner cannot resolve.
        using var upload = BuildUpload(
            PointCloudSceneFixtures.ColoredGridGeographic(),
            ("sceneId", "pcloud-ingest-literal"),
            ("editionGate", "enterprise"));

        var response = await _client.PostAsync("/api/v1/admin/scenes/ingest/pointcloud", upload);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/scenes/ingest/pointcloud")]
    public async Task Ingest_NonEnterpriseEdition_Returns402()
    {
        // A fresh fixture without the Enterprise entitlement: the admin operator
        // is authenticated but the entitlement gate must deny the ingest.
        var proFixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            });
        await proFixture.InitializeAsync();
        try
        {
            using var proClient = proFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            using var upload = BuildUpload(PointCloudSceneFixtures.SinglePointGeographic(), ("sceneId", "pro-denied"));

            var response = await proClient.PostAsync(IngestUrl, upload);

            Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        }
        finally
        {
            await proFixture.DisposeAsync();
        }
    }

    private sealed class FakePointCloudDecompressorFactory(byte[] decompressedLas) : IPointCloudDecompressorFactory
    {
        private readonly byte[] _decompressedLas = decompressedLas;

        public string? LastSourceSrs { get; private set; }

        public int Calls { get; private set; }

        public IPointCloudDecompressor Create(ClaimsPrincipal principal) => new FakeDecompressor(this);

        private sealed class FakeDecompressor(FakePointCloudDecompressorFactory owner) : IPointCloudDecompressor
        {
            public Task<byte[]> DecompressAsync(byte[] source, string? sourceSrs, CancellationToken cancellationToken)
            {
                owner.Calls++;
                owner.LastSourceSrs = sourceSrs;
                return Task.FromResult(owner._decompressedLas);
            }
        }
    }
}
