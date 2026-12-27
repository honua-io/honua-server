// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.Server.Tests.Features.Protocols.Scene;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Honua.Protocols.Scene.ComponentTests;

[Protocol(ProtocolNames.Scene)]
public sealed class SceneEditionGateEndpointTests
{
    private const string SigningKey = SceneObjectOriginHost.SigningKey;
    private const string AdminKey = SceneObjectOriginHost.AdminKey;

    [IntegrationTheory]
    [InlineData(HonuaEdition.Community, "GET", "/scenes/ent-public/tileset.json")]
    [InlineData(HonuaEdition.Community, "HEAD", "/scenes/ent-public/tileset.json")]
    [InlineData(HonuaEdition.Community, "GET", "/scenes/ent-public/tiles/0.b3dm")]
    [InlineData(HonuaEdition.Community, "HEAD", "/scenes/ent-public/tiles/0.b3dm")]
    [InlineData(HonuaEdition.Pro, "GET", "/scenes/ent-public/tileset.json")]
    [InlineData(HonuaEdition.Pro, "GET", "/scenes/ent-public/tiles/0.b3dm")]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/tileset.json")]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task AssetAndTilesetEndpoints_WhenUnentitledEditionGate_Return402NoStore(
        HonuaEdition edition,
        string method,
        string path)
    {
        await using var host = await StartHostAsync(new TestLicenseEntitlementService(edition));

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await host.Client.SendAsync(request);

        AssertPaymentRequiredNoStore(response);
    }

    [IntegrationTheory]
    [InlineData(HonuaEdition.Community, "GET")]
    [InlineData(HonuaEdition.Community, "HEAD")]
    [InlineData(HonuaEdition.Pro, "GET")]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/copc")]
    public async Task CopcEndpoint_WhenUnentitledEditionGate_Return402NoStore(
        HonuaEdition edition,
        string method)
    {
        await using var host = await StartHostAsync(new TestLicenseEntitlementService(edition));

        using var request = new HttpRequestMessage(new HttpMethod(method), "/scenes/ent-copc/copc");
        request.Headers.Add("Range", "bytes=0-3");
        using var response = await host.Client.SendAsync(request);

        AssertPaymentRequiredNoStore(response);
    }

    [IntegrationTheory]
    [InlineData(HonuaEdition.Community, "/scenes/ent-protected/access-envelope")]
    [InlineData(HonuaEdition.Pro, "/scenes/ent-protected/access-envelope")]
    [InlineData(HonuaEdition.Community, "/scenes/ent-public/access-envelope")]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /scenes/{sceneId}/access-envelope")]
    public async Task AccessEnvelopeEndpoint_WhenUnentitledEditionGate_Returns402NoStore(
        HonuaEdition edition,
        string path)
    {
        await using var host = await StartHostAsync(new TestLicenseEntitlementService(edition));

        using var request = AuthenticatedRequest(HttpMethod.Post, path);
        using var response = await host.Client.SendAsync(request);

        AssertPaymentRequiredNoStore(response);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /scenes/{sceneId}/exports/openusd/stage.usda")]
    public async Task OpenUsdEndpoint_ProEditionOnEnterpriseGatedScene_Returns402NoStore()
    {
        await using var host = await StartHostAsync(new TestLicenseEntitlementService(HonuaEdition.Pro));

        using var proGated = await host.Client.GetAsync("/scenes/pro-public/exports/openusd/stage.usda");
        using var entGated = await host.Client.GetAsync("/scenes/ent-public/exports/openusd/stage.usda");

        proGated.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertPaymentRequiredNoStore(entGated);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /scenes/{sceneId}/exports/openusd/stage.usda")]
    public async Task OpenUsdEndpoint_ExpiredProLicenseOnProGatedScene_Returns402NoStore()
    {
        var expired = new TestLicenseEntitlementService(HonuaEdition.Pro, LicenseValidationState.Expired);
        await using var host = await StartHostAsync(expired);

        using var response = await host.Client.GetAsync("/scenes/pro-public/exports/openusd/stage.usda");

        AssertPaymentRequiredNoStore(response);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/tileset.json")]
    [Endpoint("GET /scenes/{sceneId}/copc")]
    [Endpoint("POST /scenes/{sceneId}/access-envelope")]
    [Endpoint("GET /scenes/{sceneId}/exports/openusd/stage.usda")]
    public async Task ProtectedGatedScene_PreservesAuthFirst_AndBlocksPreIssuedTokenAfterDowngrade()
    {
        await using var enterprise = await StartHostAsync(new TestLicenseEntitlementService(HonuaEdition.Enterprise));
        var tilesToken = await MintTokenAsync(enterprise.Client, "ent-protected");
        var copcToken = await MintTokenAsync(enterprise.Client, "ent-protected-copc");

        await using var community = await StartHostAsync(new TestLicenseEntitlementService(HonuaEdition.Community));

        using var unauthTiles = await community.Client.GetAsync("/scenes/ent-protected/tileset.json");
        using var unauthEnvelope = await community.Client.PostAsync("/scenes/ent-protected/access-envelope", null);
        using var tokenTiles = await SendTokenRequestAsync(community.Client, "/scenes/ent-protected/tileset.json", tilesToken);
        using var tokenCopc = await SendTokenRequestAsync(community.Client, "/scenes/ent-protected-copc/copc", copcToken);

        unauthTiles.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unauthEnvelope.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        AssertPaymentRequiredNoStore(tokenTiles);
        AssertPaymentRequiredNoStore(tokenCopc);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/tileset.json")]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    [Endpoint("GET /scenes/{sceneId}/copc")]
    [Endpoint("POST /scenes/{sceneId}/access-envelope")]
    [Endpoint("GET /scenes/{sceneId}/exports/openusd/stage.usda")]
    public async Task EnterpriseEdition_AllowsAllEnterpriseGatedDeliveryEndpoints()
    {
        await using var host = await StartHostAsync(new TestLicenseEntitlementService(HonuaEdition.Enterprise));

        using var tileset = await host.Client.GetAsync("/scenes/ent-public/tileset.json");
        using var tile = await host.Client.GetAsync("/scenes/ent-public/tiles/0.b3dm");
        using var copcRequest = new HttpRequestMessage(HttpMethod.Get, "/scenes/ent-copc/copc");
        copcRequest.Headers.Add("Range", "bytes=0-3");
        using var copc = await host.Client.SendAsync(copcRequest);
        using var envelopeRequest = AuthenticatedRequest(HttpMethod.Post, "/scenes/ent-protected/access-envelope");
        using var envelope = await host.Client.SendAsync(envelopeRequest);
        using var openUsd = await host.Client.GetAsync("/scenes/ent-public/exports/openusd/stage.usda");

        tileset.StatusCode.Should().Be(HttpStatusCode.OK);
        tile.StatusCode.Should().Be(HttpStatusCode.OK);
        copc.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        envelope.StatusCode.Should().Be(HttpStatusCode.OK);
        openUsd.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /scenes/{sceneId}/tileset.json")]
    public async Task ConfigDeclaredEditionGate_AndCustomEntitlementSlug_AreEnforced()
    {
        var fixtureRoot = SceneFixturePaths.ResolveFixtureRoot();
        await using var community = await StartConfigGatedHostAsync(
            fixtureRoot,
            new TestLicenseEntitlementService(HonuaEdition.Community));
        await using var enterprise = await StartConfigGatedHostAsync(
            fixtureRoot,
            new TestLicenseEntitlementService(HonuaEdition.Enterprise));

        using var denied = await community.Client.GetAsync("/scenes/cfg-ent/tileset.json");
        using var communityOpen = await community.Client.GetAsync("/scenes/cfg-community/tileset.json");
        using var customDenied = await community.Client.GetAsync("/scenes/cfg-custom/tileset.json");
        using var allowed = await enterprise.Client.GetAsync("/scenes/cfg-ent/tileset.json");
        using var customAllowed = await enterprise.Client.GetAsync("/scenes/cfg-custom/tileset.json");

        AssertPaymentRequiredNoStore(denied);
        communityOpen.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertPaymentRequiredNoStore(customDenied);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        customAllowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static Task<ComponentTestHost> StartHostAsync(TestLicenseEntitlementService license)
    {
        var fixtureRoot = SceneFixturePaths.ResolveFixtureRoot();
        var store = new PinnedSceneObjectStore();
        store.Put("scenes/ent-copc/cloud.copc.laz", [1, 2, 3, 4, 5, 6, 7, 8]);
        store.Put("scenes/ent-protected-copc/cloud.copc.laz", [1, 2, 3, 4, 5, 6, 7, 8]);
        var hostContext = new EditionHostContext(license, new StubEditionSceneRegistry(fixtureRoot), store);

        return SceneComponentTests.StartAsync(new SceneHostOptions
        {
            AssetRoot = fixtureRoot,
            Configure = builder => ConfigureEditionHost(builder, hostContext),
        });
    }

    private static Task<ComponentTestHost> StartConfigGatedHostAsync(
        string fixtureRoot,
        TestLicenseEntitlementService license)
        => SceneComponentTests.StartAsync(new SceneHostOptions
        {
            AssetRoot = fixtureRoot,
            Configure = builder =>
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Scenes:Datasets:2:Id"] = "cfg-ent",
                    ["Scenes:Datasets:2:Name"] = "Config Enterprise",
                    ["Scenes:Datasets:2:AssetRoot"] = fixtureRoot,
                    ["Scenes:Datasets:2:EditionGate"] = "enterprise",
                    ["Scenes:Datasets:3:Id"] = "cfg-community",
                    ["Scenes:Datasets:3:Name"] = "Config Community",
                    ["Scenes:Datasets:3:AssetRoot"] = fixtureRoot,
                    ["Scenes:Datasets:3:EditionGate"] = "community",
                    ["Scenes:Datasets:4:Id"] = "cfg-custom",
                    ["Scenes:Datasets:4:Name"] = "Config Custom Entitlement",
                    ["Scenes:Datasets:4:AssetRoot"] = fixtureRoot,
                    ["Scenes:Datasets:4:EditionGate"] = "serve.i3s-scene",
                });
                RegisterLicense(builder.Services, license);
            },
        });

    private sealed record EditionHostContext(
        TestLicenseEntitlementService License,
        ISceneDatasetRegistry Registry,
        PinnedSceneObjectStore Store);

    private static void ConfigureEditionHost(WebApplicationBuilder builder, EditionHostContext hostContext)
    {
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Public:BaseUrl"] = "https://gis.example.test",
            ["Honua:SceneAccessSigning:SigningKey"] = SigningKey,
            ["Scenes:ObjectOrigin:MaxRangeReadBytes"] = "64",
            ["Capabilities:Experimental:serve.3d-tiles-scene:Enabled"] = "true",
        });
        RegisterLicense(builder.Services, hostContext.License);
        builder.Services.AddSingleton(hostContext.Registry);
        builder.Services.AddSingleton<ICloudFileStorage>(hostContext.Store);
        builder.Services.AddSingleton<ICloudRangeReader>(hostContext.Store);
        builder.Services.Configure<CloudStorageOptions>(
            static options => options.AwsS3 = new AwsS3Options { BucketName = PinnedSceneObjectStore.Bucket });
    }

    private static void RegisterLicense(IServiceCollection services, TestLicenseEntitlementService license)
    {
        services.AddSingleton<ILicenseEntitlementService>(license);
        services.AddSingleton<ILicenseStatusProvider>(license);
    }

    private static HttpRequestMessage AuthenticatedRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-API-Key", AdminKey);
        return request;
    }

    private static async Task<string> MintTokenAsync(HttpClient client, string sceneId)
    {
        using var request = AuthenticatedRequest(HttpMethod.Post, $"/scenes/{sceneId}/access-envelope");
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendTokenRequestAsync(HttpClient client, string path, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Honua-Token", token);
        return await client.SendAsync(request);
    }

    private static void AssertPaymentRequiredNoStore(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
    }

    private sealed class StubEditionSceneRegistry(string fixtureRoot) : ISceneDatasetRegistry
    {
        public ValueTask<SceneDataset?> FindAsync(string id, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(id switch
            {
                "ent-public" => BuildLocal(id, "enterprise"),
                "pro-public" => BuildLocal(id, "pro"),
                "ent-protected" => BuildLocal(id, "enterprise") with { AccessPolicy = new AccessPolicy { AllowAnonymous = false } },
                "ent-copc" => BuildCopc(id, "enterprise"),
                "ent-protected-copc" => BuildCopc(id, "enterprise") with { AccessPolicy = new AccessPolicy { AllowAnonymous = false } },
                _ => null,
            });

        private SceneDataset BuildLocal(string id, string editionGate) => new()
        {
            Id = id,
            Name = id,
            DatasetId = Guid.NewGuid(),
            AssetRoot = fixtureRoot,
            EditionGate = editionGate,
        };

        private SceneDataset BuildCopc(string id, string editionGate) => new()
        {
            Id = id,
            Name = id,
            DatasetId = Guid.NewGuid(),
            AssetRoot = fixtureRoot,
            AssetStoragePrefix = $"scenes/{id}",
            TilesetFileName = "cloud.copc.laz",
            ServingFormat = SceneServingFormat.Copc,
            EditionGate = editionGate,
        };
    }
}
