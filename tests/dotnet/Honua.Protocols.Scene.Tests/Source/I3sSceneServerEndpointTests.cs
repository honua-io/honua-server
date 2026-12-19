// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Conversion;
using Honua.Core.Features.Scene.Domain;
using Honua.Protocols.Scene.I3s;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Scene;

[Collection("Database")]
[Protocol(TestProtocols.Scene)]
public sealed class I3sSceneServerEndpointTests : IClassFixture<I3sSceneServerEndpointTests.SceneHosts>
{
    private const string SceneId = "i3s-fixture";
    private const string ProtectedSceneId = "i3s-protected";
    private const string NoGeometrySceneId = "i3s-no-geometry";
    private const string AdminPassword = "i3s-auth-test-key";

    // A database-backed scene carrying a persisted WGS-84 extent so the
    // registration branch of ResolveExtentAsync (record.Extent) is exercised and
    // the I3S descriptor's fullExtent is populated. Config scenes carry no
    // extent and so only cover the null-extent path.
    private const string ExtentSceneId = "i3s-extent-scene";

    // A database-backed scene whose source kind is Building so the descriptor's
    // I3S layerType mapping is exercised end to end.
    private const string BuildingSceneId = "i3s-building-scene";
    private const double ExtentXMin = -122.5;
    private const double ExtentYMin = 37.7;
    private const double ExtentXMax = -122.4;
    private const double ExtentYMax = 37.8;

    private readonly WebAppFixture _enterpriseFixture;
    private readonly WebAppFixture _communityFixture;
    private readonly HttpClient _authenticatedClient;

    public I3sSceneServerEndpointTests(SceneHosts hosts)
    {
        _enterpriseFixture = hosts.Enterprise;
        _communityFixture = hosts.Community;
        _authenticatedClient = hosts.AuthenticatedClient;
    }

    // Every case only reads, so one enterprise and one community host, with the extent and
    // building scenes registered once, serve the whole class.
    public sealed class SceneHosts : IAsyncLifetime
    {
        private readonly string _fixtureRoot = SceneFixturePaths.ResolveFixtureRoot();

        public SceneHosts()
        {
            Enterprise = BuildFixture(HonuaEdition.Enterprise);
            Community = BuildFixture(HonuaEdition.Community);
        }

        public WebAppFixture Enterprise { get; }

        public WebAppFixture Community { get; }

        public HttpClient AuthenticatedClient { get; private set; } = null!;

        private WebAppFixture BuildFixture(HonuaEdition edition)
        {
            var fixture = new WebAppFixture()
                .ConfigureWebHost(builder =>
                {
                    builder.UseSetting("HONUA_DEV_AUTH", "false");
                    builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                    builder.ConfigureAppConfiguration((_, configBuilder) =>
                    {
                        configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                        {
                            [$"Scenes:Datasets:0:Id"] = SceneId,
                            [$"Scenes:Datasets:0:Name"] = "I3S Fixture Scene",
                            [$"Scenes:Datasets:0:Description"] = "Static scene used by I3S serving tests",
                            [$"Scenes:Datasets:0:AssetRoot"] = _fixtureRoot,

                            // Protected scene — requires an authenticated principal so
                            // the I3S SceneServer access-policy enforcement is covered
                            // (mirrors the gRPC and HTTP tileset RBAC parity tests).
                            [$"Scenes:Datasets:1:Id"] = ProtectedSceneId,
                            [$"Scenes:Datasets:1:Name"] = "I3S Protected Scene",
                            [$"Scenes:Datasets:1:AssetRoot"] = _fixtureRoot,
                            [$"Scenes:Datasets:1:AccessPolicy:AllowAnonymous"] = "false",

                            // Scene the stub geometry provider answers with null, so
                            // the geometries route's honest 404 path is covered.
                            [$"Scenes:Datasets:2:Id"] = NoGeometrySceneId,
                            [$"Scenes:Datasets:2:Name"] = "I3S No-Geometry Scene",
                            [$"Scenes:Datasets:2:AssetRoot"] = _fixtureRoot,
                        });
                    });
                })
                .ConfigureServices(services =>
                {
                    var licenseService = new TestLicenseEntitlementService(edition);
                    services.AddSingleton<ILicenseEntitlementService>(licenseService);
                    services.AddSingleton<ILicenseStatusProvider>(licenseService);
                    // Test-only protocol-shape provider: this certifies the
                    // deferred binary contract and must not be read as
                    // evidence that a production host can render I3S.
                    services.AddSingleton<ISceneNodeGeometryProvider, StubSceneNodeGeometryProvider>();
                });

            return fixture;
        }

        public async Task InitializeAsync()
        {
            await Enterprise.InitializeAsync();
            await Community.InitializeAsync();
            AuthenticatedClient = Enterprise.CreateClient(
                c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            await RegisterExtentSceneAsync();
            await RegisterBuildingSceneAsync();
        }

        private async Task RegisterBuildingSceneAsync()
        {
            var registration = Enterprise.GetService<ISceneRegistrationService>();
            await registration.RegisterAsync(new SceneDatasetRecord
            {
                DatasetId = Guid.NewGuid(),
                Id = BuildingSceneId,
                Name = "I3S Building Scene",
                AssetRoot = _fixtureRoot,
                TilesetFileName = "tileset.json",
                DatasetType = SceneDatasetType.Building,
                Extent = new SceneExtent(ExtentXMin, ExtentYMin, ExtentXMax, ExtentYMax),
                CachePolicy = SceneCachePolicy.Default,
                IsPublic = true,
                Status = SceneDatasetStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = "test",
            });
        }

        private async Task RegisterExtentSceneAsync()
        {
            var registration = Enterprise.GetService<ISceneRegistrationService>();
            await registration.RegisterAsync(new SceneDatasetRecord
            {
                DatasetId = Guid.NewGuid(),
                Id = ExtentSceneId,
                Name = "I3S Extent Scene",
                AssetRoot = _fixtureRoot,
                TilesetFileName = "tileset.json",
                DatasetType = SceneDatasetType.HostedTiles,
                Extent = new SceneExtent(ExtentXMin, ExtentYMin, ExtentXMax, ExtentYMax),
                CachePolicy = SceneCachePolicy.Default,
                IsPublic = true,
                Status = SceneDatasetStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = "test",
            });
        }

        public async Task DisposeAsync()
        {
            AuthenticatedClient?.Dispose();
            await Enterprise.DisposeAsync();
            await Community.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    public async Task GetService_EnterpriseEdition_ReturnsI3sServiceDescriptor()
    {
        var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{SceneId}/SceneServer");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        root.GetProperty("serviceName").GetString().Should().Be("I3S Fixture Scene");
        root.GetProperty("serviceVersion").GetString().Should().Be("1.7");
        var layers = root.GetProperty("layers").EnumerateArray().ToArray();
        layers.Should().ContainSingle();
        layers[0].GetProperty("layerType").GetString().Should().Be("3DObject");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_EnterpriseEdition_ReturnsThreeDObjectLayer()
    {
        var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{SceneId}/SceneServer/layers/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        root.GetProperty("id").GetInt32().Should().Be(0);
        root.GetProperty("layerType").GetString().Should().Be("3DObject");
        root.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_UnknownLayerId_Returns404()
    {
        var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{SceneId}/SceneServer/layers/7");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    public async Task GetService_UnknownScene_Returns404()
    {
        var response = await _enterpriseFixture.Client.GetAsync("/scenes/does-not-exist/SceneServer");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    public async Task GetService_CommunityEdition_Returns402()
    {
        var response = await _communityFixture.Client.GetAsync($"/scenes/{SceneId}/SceneServer");

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    public async Task GetService_ProtectedScene_WithoutAuth_ReturnsUnauthorized()
    {
        // The I3S SceneServer root must enforce the scene access policy: an
        // anonymous caller against a protected scene is denied before the
        // descriptor is built. Guards against a regression dropping the
        // AccessPolicyHelpers.RequireAccess call.
        var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{ProtectedSceneId}/SceneServer");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_ProtectedScene_WithoutAuth_ReturnsUnauthorized()
    {
        var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{ProtectedSceneId}/SceneServer/layers/0");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    public async Task GetService_ProtectedScene_WithAuth_ReturnsI3sServiceDescriptor()
    {
        var response = await _authenticatedClient.GetAsync($"/scenes/{ProtectedSceneId}/SceneServer");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("serviceName").GetString().Should().Be("I3S Protected Scene");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_ProtectedScene_WithAuth_ReturnsThreeDObjectLayer()
    {
        var response = await _authenticatedClient.GetAsync($"/scenes/{ProtectedSceneId}/SceneServer/layers/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("layerType").GetString().Should().Be("3DObject");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodepages/{pageId:int}")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/statistics/{fieldKey}/0")]
    public async Task MetadataEndpoints_ProtectedScene_WithAuth_ReturnPrivateNoStoreAndCredentialVary()
    {
        string[] paths =
        [
            $"/scenes/{ProtectedSceneId}/SceneServer",
            $"/scenes/{ProtectedSceneId}/SceneServer/layers/0",
            $"/scenes/{ProtectedSceneId}/SceneServer/layers/0/nodepages/0",
            $"/scenes/{ProtectedSceneId}/SceneServer/layers/0/statistics/f_0/0",
        ];

        foreach (var path in paths)
        {
            using var response = await _authenticatedClient.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            response.Headers.CacheControl?.Private.Should().BeTrue(path);
            response.Headers.CacheControl?.NoStore.Should().BeTrue(path);
            response.Headers.Vary.Should().Contain("Authorization", path);
            response.Headers.Vary.Should().Contain("X-API-Key", path);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_TilesetWithInvertedVerticalRange_OmitsZBounds()
    {
        var tempDir = Path.Join(Path.GetTempPath(), "i3s-inverted-z-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var sceneId = "i3s-inverted-z-" + Guid.NewGuid().ToString("N")[..8];
        var registration = _enterpriseFixture.GetService<ISceneRegistrationService>();
        SceneDatasetRecord? registered = null;
        try
        {
            const string tilesetJson = """
                {
                  "asset": { "version": "1.1" },
                  "geometricError": 100,
                  "root": {
                    "boundingVolume": { "region": [-1.3, 0.7, -1.29, 0.71, 50.0, 10.0] },
                    "geometricError": 0
                  }
                }
                """;
            await File.WriteAllTextAsync(Path.Join(tempDir, "tileset.json"), tilesetJson);
            registered = await registration.RegisterAsync(new SceneDatasetRecord
            {
                DatasetId = Guid.NewGuid(),
                Id = sceneId,
                Name = sceneId,
                AssetRoot = tempDir,
                TilesetFileName = "tileset.json",
                DatasetType = SceneDatasetType.HostedTiles,
                Extent = new SceneExtent(-74.5, 40.1, -73.9, 40.7),
                CachePolicy = SceneCachePolicy.Default,
                IsPublic = true,
                Status = SceneDatasetStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = "test",
            });

            using var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{sceneId}/SceneServer/layers/0");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var fullExtent = json.RootElement.GetProperty("fullExtent");
            fullExtent.TryGetProperty("zmin", out _).Should().BeFalse();
            fullExtent.TryGetProperty("zmax", out _).Should().BeFalse();
        }
        finally
        {
            if (registered is not null)
            {
                await registration.DeactivateAsync(registered.DatasetId);
            }
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_SceneWithPersistedExtent_PopulatesFullExtent()
    {
        // The DB-registered scene carries a persisted extent, so the registration
        // branch of ResolveExtentAsync threads it into the descriptor's
        // fullExtent (xmin/ymin/xmax/ymax). Guards against a regression dropping
        // the extent lookup.
        var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{ExtentSceneId}/SceneServer/layers/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var fullExtent = json.RootElement.GetProperty("fullExtent");
        fullExtent.GetProperty("xmin").GetDouble().Should().BeApproximately(ExtentXMin, 1e-9);
        fullExtent.GetProperty("ymin").GetDouble().Should().BeApproximately(ExtentYMin, 1e-9);
        fullExtent.GetProperty("xmax").GetDouble().Should().BeApproximately(ExtentXMax, 1e-9);
        fullExtent.GetProperty("ymax").GetDouble().Should().BeApproximately(ExtentYMax, 1e-9);
        fullExtent.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    public async Task GetService_SceneWithPersistedExtent_PopulatesLayerFullExtent()
    {
        var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{ExtentSceneId}/SceneServer");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var layer = json.RootElement.GetProperty("layers").EnumerateArray().Single();
        var fullExtent = layer.GetProperty("fullExtent");
        fullExtent.GetProperty("xmin").GetDouble().Should().BeApproximately(ExtentXMin, 1e-9);
        fullExtent.GetProperty("ymax").GetDouble().Should().BeApproximately(ExtentYMax, 1e-9);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer")]
    public async Task GetService_AtGeoServicesPath_ReturnsI3sServiceDescriptor()
    {
        // The canonical GeoServices path serves the same descriptor as
        // the legacy /scenes alias.
        var response = await _enterpriseFixture.Client.GetAsync($"/rest/services/{SceneId}/SceneServer");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        root.GetProperty("serviceName").GetString().Should().Be("I3S Fixture Scene");
        root.GetProperty("serviceVersion").GetString().Should().Be("1.7");
        root.GetProperty("layers").EnumerateArray().Single()
            .GetProperty("layerType").GetString().Should().Be("3DObject");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_AtGeoServicesPath_ReturnsThreeDObjectLayer()
    {
        var response = await _enterpriseFixture.Client.GetAsync($"/rest/services/{SceneId}/SceneServer/layers/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        root.GetProperty("layerType").GetString().Should().Be("3DObject");
        root.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer")]
    public async Task GetService_AtGeoServicesPath_CommunityEdition_Returns402()
    {
        var response = await _communityFixture.Client.GetAsync($"/rest/services/{SceneId}/SceneServer");

        await response.AssertGeoServicesErrorAsync(402);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_DescriptorIsHonest_RichMetadataAndNodePages()
    {
        // The enriched 1.7 descriptor carries the z-bearing fullExtent (read from
        // the tileset root bounding volume), heightModelInfo, and format
        // definitions/schema. The layer ALSO advertises the
        // I3S 1.7 nodePages model (the fixture tileset is loadable), while
        // the legacy 1.6 store.rootNode tree stays absent — Honua serves the
        // nodePages traversal model, not a 1.6 root-node tree.
        var response = await _enterpriseFixture.Client.GetAsync($"/rest/services/{ExtentSceneId}/SceneServer/layers/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;

        // Vertical extent threaded from the fixture tileset root region (min/max
        // height 0..20 metres).
        var fullExtent = root.GetProperty("fullExtent");
        fullExtent.GetProperty("zmin").GetDouble().Should().BeApproximately(0.0, 1e-9);
        fullExtent.GetProperty("zmax").GetDouble().Should().BeApproximately(20.0, 1e-9);

        // heightModelInfo + format definitions/schema present (descriptive only).
        root.GetProperty("heightModelInfo").GetProperty("heightModel").GetString().Should().Be("ellipsoidal");
        root.TryGetProperty("geometryDefinitions", out var geometryDefinitions).Should().BeTrue();
        geometryDefinitions.GetArrayLength().Should().BeGreaterThan(0);
        root.TryGetProperty("materialDefinitions", out _).Should().BeTrue();
        root.TryGetProperty("textureSetDefinitions", out _).Should().BeTrue();
        root.TryGetProperty("attributeStorageInfo", out _).Should().BeTrue();

        // The loadable tileset projects to fetchable node pages, so the
        // layer advertises nodePages (and a defaultGeometrySchema) but NOT
        // a legacy 1.6 rootNode tree.
        var store = root.GetProperty("store");
        store.TryGetProperty("rootNode", out _).Should().BeFalse();
        root.TryGetProperty("nodePages", out var nodePages).Should().BeTrue();
        nodePages.GetProperty("nodesPerPage").GetInt32().Should().BePositive();
        store.TryGetProperty("defaultGeometrySchema", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_BuildingScene_AdvertisesBuildingLayerType()
    {
        // A Building-source scene maps to the I3S Building layerType.
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{BuildingSceneId}/SceneServer/layers/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("layerType").GetString().Should().Be("Building");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_SceneWithLoadableTileset_AdvertisesNodePagesStore()
    {
        // Once the tileset projects to fetchable node pages, the layer
        // advertises nodePages so a conformant client traverses it.
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{ExtentSceneId}/SceneServer/layers/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var store = root.GetProperty("store");
        root.TryGetProperty("nodePages", out var nodePages).Should().BeTrue();
        nodePages.GetProperty("nodesPerPage").GetInt32().Should().BePositive();
        store.GetProperty("profile").GetString().Should().Be("meshpyramids");
        store.GetProperty("normalReferenceFrame").GetString().Should().Be("east-north-up");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodepages/{pageId:int}")]
    public async Task GetNodePage_ScenesAlias_CommunityEdition_Returns402()
    {
        var response = await _communityFixture.Client.GetAsync(
            $"/scenes/{SceneId}/SceneServer/layers/0/nodepages/0");

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodepages/{pageId:int}")]
    public async Task GetNodePage_ScenesAlias_EnterpriseEdition_ReturnsNodePage()
    {
        // The fixture scene (config registry) has a loadable tileset, so the
        // /scenes alias node-page route projects and serves page 0.
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/scenes/{SceneId}/SceneServer/layers/0/nodepages/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var nodes = json.RootElement.GetProperty("nodes");
        nodes.GetArrayLength().Should().BeGreaterThan(0);
        nodes[0].GetProperty("index").GetInt32().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/statistics/{fieldKey}/0")]
    public async Task GetStatistics_ScenesAlias_EnterpriseEdition_ReturnsStatistics()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/scenes/{SceneId}/SceneServer/layers/0/statistics/f_0/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("stats").GetProperty("totalValuesCount").GetInt64()
            .Should().BeGreaterThanOrEqualTo(0);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}")]
    public async Task GetNodeGeometry_EnterpriseEdition_ReturnsTranscodedI3sBuffer()
    {
        // The geometries route serves the transcoded I3S Default geometry
        // binary (not just the descriptor). The buffer must lead with the
        // vertexCount/featureCount header the transcoder emits.
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/0/nodes/0/geometries/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/octet-stream");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        bytes.Length.Should().BeGreaterThan(I3sGeometryTranscoder.HeaderBytes);

        var vertexCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        var featureCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        vertexCount.Should().Be(6u); // fixture square -> 2 triangles
        featureCount.Should().Be(1u);

        var expectedLength = I3sGeometryTranscoder.HeaderBytes
            + ((int)vertexCount * I3sGeometryTranscoder.VertexStrideBytes)
            + ((int)featureCount * I3sGeometryTranscoder.FeatureRecordBytes);
        bytes.Length.Should().Be(expectedLength);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}")]
    public async Task GetNodeGeometry_AtScenesAlias_ReturnsTranscodedI3sBuffer()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/scenes/{SceneId}/SceneServer/layers/0/nodes/0/geometries/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/octet-stream");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}")]
    public async Task GetNodeGeometry_CommunityEdition_Returns402()
    {
        var response = await _communityFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/0/nodes/0/geometries/0");

        await response.AssertGeoServicesErrorAsync(402);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}")]
    public async Task GetNodeGeometry_UnknownGeometryId_Returns404()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/0/nodes/0/geometries/7");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}")]
    public async Task GetNodeGeometry_UnknownLayerId_Returns404()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/7/nodes/0/geometries/0");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}")]
    public async Task GetNodeGeometry_SceneWithNoTranscodableGeometry_Returns404()
    {
        // The provider returns null for this scene, so the route answers an
        // honest 404 rather than fabricating an empty buffer.
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{NoGeometrySceneId}/SceneServer/layers/0/nodes/0/geometries/0");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}")]
    public async Task GetNodeGeometry_ProtectedScene_WithoutAuth_ReturnsUnauthorized()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{ProtectedSceneId}/SceneServer/layers/0/nodes/0/geometries/0");

        await response.AssertGeoServicesErrorAsync(401, 499);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task GetNodeAttribute_EnterpriseEdition_ReturnsObjectIdAttributeFile()
    {
        // The attributes route serves the per-field OBJECTID binary file an
        // GSR SceneLayer client reads for identify. The values are the served
        // geometry's feature ids (the stub transcodes one feature with Id=1).
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/0/nodes/0/attributes/f_0/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/octet-stream");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        count.Should().Be(1u); // single fixture feature
        var objectId = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
        objectId.Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task GetNodeAttribute_AtScenesAlias_ReturnsObjectIdAttributeFile()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/scenes/{SceneId}/SceneServer/layers/0/nodes/0/attributes/f_0/0");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/octet-stream");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task GetNodeAttribute_CommunityEdition_Returns402()
    {
        var response = await _communityFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/0/nodes/0/attributes/f_0/0");

        await response.AssertGeoServicesErrorAsync(402);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task GetNodeAttribute_UnknownField_Returns404()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/0/nodes/0/attributes/f_99/0");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task GetNodeAttribute_UnknownAttributeId_Returns404()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/0/nodes/0/attributes/f_0/7");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task GetNodeAttribute_UnknownLayerId_Returns404()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{SceneId}/SceneServer/layers/7/nodes/0/attributes/f_0/0");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task GetNodeAttribute_SceneWithNoTranscodableGeometry_Returns404()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{NoGeometrySceneId}/SceneServer/layers/0/nodes/0/attributes/f_0/0");

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task GetNodeAttribute_ProtectedScene_WithoutAuth_ReturnsUnauthorized()
    {
        var response = await _enterpriseFixture.Client.GetAsync(
            $"/rest/services/{ProtectedSceneId}/SceneServer/layers/0/nodes/0/attributes/f_0/0");

        await response.AssertGeoServicesErrorAsync(401, 499);
    }

    private sealed class StubSceneNodeGeometryProvider : ISceneNodeGeometryProvider
    {
        public Task<I3sTranscodedGeometry?> GetNodeGeometryAsync(
            SceneDataset scene,
            int nodeId,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(scene);

            if (string.Equals(scene.Id, NoGeometrySceneId, StringComparison.Ordinal))
            {
                return Task.FromResult<I3sTranscodedGeometry?>(null);
            }

            var feature = new SceneFeature
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Polygon,
                    Vertices = new[]
                    {
                        new SceneVertex(-122.4200, 37.7700, 10.0),
                        new SceneVertex(-122.4199, 37.7700, 10.0),
                        new SceneVertex(-122.4199, 37.7701, 10.0),
                        new SceneVertex(-122.4200, 37.7701, 10.0),
                    },
                },
            };

            return Task.FromResult<I3sTranscodedGeometry?>(
                I3sGeometryTranscoder.Transcode(new[] { feature }));
        }
    }

}

[Protocol(TestProtocols.Scene)]
public sealed class I3sProductionRouteRegistrationTests
{
    [UnitTest]
    public void ScopedProvider_WithScopeValidation_MapsGeometryRoutesWithoutResolvingProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        services.AddScoped<ISceneNodeGeometryProvider>(_ =>
            throw new InvalidOperationException("Endpoint mapping must not instantiate the provider."));
        using var serviceProvider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true });

        var endpoints = new TestEndpointRouteBuilder(serviceProvider);
        var map = () => endpoints.MapI3sSceneServerEndpoints();

        map.Should().NotThrow();
        endpoints.DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .Should().Contain(pattern =>
                pattern!.Contains("/geometries/", StringComparison.Ordinal));
    }

    [UnitTest]
    public void ProviderFreeContainer_AdvertisesMetadataPreviewOnly()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        using var serviceProvider = services.BuildServiceProvider();
        serviceProvider.GetService<ISceneNodeGeometryProvider>().Should().BeNull();

        var endpoints = new TestEndpointRouteBuilder(serviceProvider);
        endpoints.MapI3sSceneServerEndpoints();

        var routePatterns = endpoints.DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .Where(pattern => pattern is not null)
            .ToArray();

        routePatterns.Should().NotContain(pattern =>
            pattern!.Contains("/geometries/", StringComparison.Ordinal));
        routePatterns.Should().NotContain(pattern =>
            pattern!.Contains("/attributes/", StringComparison.Ordinal));
        routePatterns.Should().Contain(pattern =>
            pattern!.Contains("/SceneServer/layers/{layerId:int}", StringComparison.Ordinal));
    }

    private sealed class TestEndpointRouteBuilder(IServiceProvider serviceProvider) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider { get; } = serviceProvider;

        public ICollection<EndpointDataSource> DataSources { get; } = [];

        public IApplicationBuilder CreateApplicationBuilder()
            => new ApplicationBuilder(ServiceProvider);
    }
}
