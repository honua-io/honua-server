// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Collection("Database")]
[Protocol(TestProtocols.Grpc)]
public sealed class SceneGrpcResolveIntegrationTests : IAsyncLifetime
{
    private const string AdminPassword = "scene-resolve-grpc-auth-key";
    private const string PublicBaseUrl = "https://maps.example.test";
    private const string NativeGrpcTarget = "https://grpc.maps.example.test:443";
    private const string GrpcWebTarget = "https://web.maps.example.test:8443";
    private const string PublicSceneId = "resolve-public-3dtiles";
    private const string ProtectedSceneId = "resolve-protected-3dtiles";
    private const string LegacyUnclassifiedSceneId = "resolve-legacy-unclassified";
    private const string CopcSceneId = "resolve-copc-scene";
    private const string EnterpriseSceneId = "resolve-enterprise-gated";
    private const string InactiveSceneId = "resolve-inactive-scene";

    private readonly WebAppFixture _fixture;
    private readonly string _fixtureRoot;
    private GrpcChannel? _channel;
    private Proto.SceneService.SceneServiceClient? _sceneClient;
    private Proto.TileService.TileServiceClient? _tileClient;
    private Metadata? _headers;
    private Metadata? _authHeaders;

    public SceneGrpcResolveIntegrationTests()
    {
        _fixtureRoot = ResolveFixtureRoot();
        _fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Public:BaseUrl"] = PublicBaseUrl,
                        ["Public:Grpc:TargetUri"] = NativeGrpcTarget,
                        ["Public:Grpc:WebTargetUri"] = GrpcWebTarget,
                        ["Scenes:Datasets:0:Id"] = PublicSceneId,
                        ["Scenes:Datasets:0:Name"] = "Public Resolve Fixture",
                        ["Scenes:Datasets:0:AssetRoot"] = _fixtureRoot,
                        ["Scenes:Datasets:0:ServingFormat"] = "3d-tiles",
                        ["Scenes:Datasets:0:ContentKind"] = "buildings",
                        ["Scenes:Datasets:1:Id"] = ProtectedSceneId,
                        ["Scenes:Datasets:1:Name"] = "Protected Resolve Fixture",
                        ["Scenes:Datasets:1:AssetRoot"] = _fixtureRoot,
                        ["Scenes:Datasets:1:ServingFormat"] = "3d-tiles",
                        ["Scenes:Datasets:1:ContentKind"] = "mesh",
                        ["Scenes:Datasets:1:AccessPolicy:AllowAnonymous"] = "false",
                        ["Scenes:Datasets:1:AccessPolicy:AllowedRoles:0"] = "admin",
                    });
                });
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();

        var grpcWebHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, _fixture.CreateHandler());
        _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = grpcWebHandler });
        _sceneClient = new Proto.SceneService.SceneServiceClient(_channel);
        _tileClient = new Proto.TileService.TileServiceClient(_channel);

        _headers = CreateMetadata(apiKey: null);
        _authHeaders = CreateMetadata(AdminPassword);

        await SeedDatabaseScenesAsync();
    }

    public async Task DisposeAsync()
    {
        _channel?.Dispose();
        await _fixture.Postgres.ApplyGlobalSeedSqlAsync(
            $"DELETE FROM honua.scene_datasets WHERE id IN ('{LegacyUnclassifiedSceneId}', '{CopcSceneId}', '{EnterpriseSceneId}', '{InactiveSceneId}');");
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /geospatial.v1.SceneService/ResolveScene")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.SceneService/ResolveScene")]
    public async Task ResolveScene_Public3DTiles_ReturnsHttpAndTypedTileServiceDeliveriesAndServesTiles()
    {
        var response = await _sceneClient!.ResolveSceneAsync(
            new Proto.ResolveSceneRequest { SceneId = PublicSceneId },
            _headers);

        response.SceneId.Should().Be(PublicSceneId);
        response.ServingFormat.Should().Be(Proto.SceneServingFormat.ThreeDTiles);
        response.ContentKind.Should().Be(Proto.SceneContentKind.Building);
        response.Auth.RequiresAuthentication.Should().BeFalse();
        response.Links.Should().Contain(link => link.Rel == "self" && link.Href == $"{PublicBaseUrl}/api/scenes/{PublicSceneId}");

        var httpEndpoint = response.Endpoints.Single(e => e.DeliveryCase == Proto.ResolvedSceneEndpoint.DeliveryOneofCase.Http);
        httpEndpoint.Http.Url.Should().Be($"{PublicBaseUrl}/scenes/{PublicSceneId}/tileset.json");
        httpEndpoint.Http.AccessSession.Should().BeNull();

        var nativeGrpc = response.Endpoints.Single(e =>
            e.DeliveryCase == Proto.ResolvedSceneEndpoint.DeliveryOneofCase.GrpcTile
            && e.GrpcTile.TransportProfile == Proto.SceneGrpcTransportProfile.Grpc);
        AssertGrpcTileTarget(nativeGrpc, NativeGrpcTarget, "grpc.maps.example.test:443");

        var grpcWeb = response.Endpoints.Single(e =>
            e.DeliveryCase == Proto.ResolvedSceneEndpoint.DeliveryOneofCase.GrpcTile
            && e.GrpcTile.TransportProfile == Proto.SceneGrpcTransportProfile.GrpcWeb);
        AssertGrpcTileTarget(grpcWeb, GrpcWebTarget, "web.maps.example.test:8443");

        var tile = await _tileClient!.GetTileAsync(
            new Proto.GetTileRequest { SceneId = nativeGrpc.GrpcTile.SceneId, NodeId = "0" },
            _headers);
        tile.Tile.Content.Length.Should().BeGreaterThan(0);

        (await DrainStreamAsync(grpcWeb.GrpcTile.SceneId, _headers!)).Should().BeGreaterThan(0);
    }

    private static void AssertGrpcTileTarget(
        Proto.ResolvedSceneEndpoint endpoint,
        string expectedUri,
        string expectedAuthority)
    {
        endpoint.GrpcTile.TargetUri.Should().Be(expectedUri);
        endpoint.GrpcTile.Authority.Should().Be(expectedAuthority);
        endpoint.GrpcTile.TlsRequired.Should().BeTrue();
        endpoint.GrpcTile.ServiceName.Should().Be("geospatial.v1.TileService");
        endpoint.GrpcTile.SceneId.Should().Be(PublicSceneId);
        endpoint.GrpcTile.GetTile.FullMethodName.Should().Be("geospatial.v1.TileService/GetTile");
        endpoint.GrpcTile.GetTile.CallShape.Should().Be(Proto.SceneGrpcCallShape.Unary);
        endpoint.GrpcTile.StreamTiles.FullMethodName.Should().Be("geospatial.v1.TileService/StreamTiles");
        endpoint.GrpcTile.StreamTiles.CallShape.Should().Be(Proto.SceneGrpcCallShape.ServerStreaming);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /geospatial.v1.SceneService/ResolveScene")]
    public async Task ResolveScene_ProtectedScene_EmitsPostAccessSessionOnlyOnHttpAndLeaksNoCredentials()
    {
        var response = await _sceneClient!.ResolveSceneAsync(
            new Proto.ResolveSceneRequest { SceneId = ProtectedSceneId },
            _authHeaders);

        response.Auth.RequiresAuthentication.Should().BeTrue();
        response.Auth.Schemes.Should().Equal("Bearer", "ApiKey");

        var httpEndpoint = response.Endpoints.Single(e => e.DeliveryCase == Proto.ResolvedSceneEndpoint.DeliveryOneofCase.Http);
        httpEndpoint.Http.AccessSession.Should().NotBeNull();
        httpEndpoint.Http.AccessSession.Href.Should().Be($"{PublicBaseUrl}/scenes/{ProtectedSceneId}/access-envelope");
        httpEndpoint.Http.AccessSession.Method.Should().Be("POST");

        var grpcEndpoints = response.Endpoints
            .Where(e => e.DeliveryCase == Proto.ResolvedSceneEndpoint.DeliveryOneofCase.GrpcTile)
            .ToArray();
        grpcEndpoints.Should().HaveCount(2);
        grpcEndpoints.Should().OnlyContain(e => e.Http == null && e.Auth.RequiresAuthentication);

        var serialized = JsonFormatter.Default.Format(response);
        serialized.Should().NotContain(AdminPassword);
        serialized.Should().NotContain("token=");
        serialized.Should().NotContain("X-Honua-Token");

        var tile = await _tileClient!.GetTileAsync(
            new Proto.GetTileRequest { SceneId = grpcEndpoints[0].GrpcTile.SceneId, NodeId = "0" },
            _authHeaders);
        tile.Tile.Content.Length.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /geospatial.v1.SceneService/ResolveScene")]
    public async Task ResolveScene_ProtectedScene_WithoutAuth_IsDenied()
    {
        var act = async () => await _sceneClient!.ResolveSceneAsync(
            new Proto.ResolveSceneRequest { SceneId = ProtectedSceneId },
            _headers);

        (await act.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().BeOneOf(StatusCode.Unauthenticated, StatusCode.PermissionDenied);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /geospatial.v1.SceneService/ResolveScene")]
    public async Task ResolveScene_AndMetadata_LegacyHostedTiles_ReturnsExplicitUnclassified()
    {
        var getResponse = await _sceneClient!.GetSceneAsync(
            new Proto.GetSceneRequest { SceneId = LegacyUnclassifiedSceneId },
            _headers);
        getResponse.Scene.ServingFormat.Should().Be(Proto.SceneServingFormat.ThreeDTiles);
        getResponse.Scene.ContentKind.Should().Be(Proto.SceneContentKind.Unclassified);
        ((int)getResponse.Scene.ContentKind).Should().Be(5);

        var resolveResponse = await _sceneClient.ResolveSceneAsync(
            new Proto.ResolveSceneRequest { SceneId = LegacyUnclassifiedSceneId },
            _headers);
        resolveResponse.ContentKind.Should().Be(Proto.SceneContentKind.Unclassified);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /geospatial.v1.SceneService/ResolveScene")]
    public async Task ResolveScene_CopcScene_OmitsTileServiceAndBlocksDirectTileServiceCalls()
    {
        var response = await _sceneClient!.ResolveSceneAsync(
            new Proto.ResolveSceneRequest { SceneId = CopcSceneId },
            _headers);

        response.ServingFormat.Should().Be(Proto.SceneServingFormat.Copc);
        response.Endpoints.Should().ContainSingle();
        response.Endpoints[0].EndpointFormat.Should().Be(Proto.SceneEndpointFormat.Copc);
        response.Endpoints[0].DeliveryCase.Should().Be(Proto.ResolvedSceneEndpoint.DeliveryOneofCase.Http);

        var getTile = async () => await _tileClient!.GetTileAsync(
            new Proto.GetTileRequest { SceneId = CopcSceneId, NodeId = "0" },
            _headers);
        (await getTile.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);

        var streamTiles = async () => await DrainStreamAsync(CopcSceneId, _headers!);
        (await streamTiles.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /geospatial.v1.SceneService/ResolveScene")]
    public async Task ResolveScene_UnentitledEnterpriseScene_OmitsTileServiceAndBlocksDirectBypass()
    {
        var response = await _sceneClient!.ResolveSceneAsync(
            new Proto.ResolveSceneRequest { SceneId = EnterpriseSceneId },
            _headers);

        response.Endpoints.Should().BeEmpty();

        var getTile = async () => await _tileClient!.GetTileAsync(
            new Proto.GetTileRequest { SceneId = EnterpriseSceneId, NodeId = "0" },
            _headers);
        (await getTile.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /geospatial.v1.SceneService/ResolveScene")]
    public async Task ResolveScene_InactiveOrUnknownScene_ReturnsNotFound()
    {
        var inactiveAct = async () => await _sceneClient!.ResolveSceneAsync(
            new Proto.ResolveSceneRequest { SceneId = InactiveSceneId },
            _headers);
        (await inactiveAct.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.NotFound);

        var missingAct = async () => await _sceneClient!.ResolveSceneAsync(
            new Proto.ResolveSceneRequest { SceneId = "missing-scene-id" },
            _headers);
        (await missingAct.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /api/scenes/{sceneId}/resolve")]
    public async Task HttpResolve_ProtectedScene_RemainsUnchangedWithPostAccessSession()
    {
        using var client = _fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/scenes/{ProtectedSceneId}/resolve");
        request.Headers.Add("X-API-Key", AdminPassword);
        if (_fixture.CurrentSchema is not null)
        {
            request.Headers.Add("X-Honua-Test-Schema", _fixture.CurrentSchema);
        }

        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var endpoint = document.RootElement.GetProperty("endpoints")[0];
        endpoint.GetProperty("accessSession").GetProperty("method").GetString().Should().Be("POST");
        endpoint.GetProperty("accessSession").GetProperty("href").GetString()
            .Should().Be($"{PublicBaseUrl}/scenes/{ProtectedSceneId}/access-envelope");
    }

    private async Task SeedDatabaseScenesAsync()
    {
        var registration = _fixture.GetService<ISceneRegistrationService>();
        await registration.RegisterAsync(CreateSeedRecord(LegacyUnclassifiedSceneId, "Legacy Unclassified Scene") with
        {
            DatasetType = SceneDatasetType.HostedTiles,
        });
        await registration.RegisterAsync(CreateSeedRecord(CopcSceneId, "COPC Scene") with
        {
            TilesetFileName = "scene.copc.laz",
            DatasetType = SceneDatasetType.PointCloud,
            ServingFormat = SceneServingFormat.Copc,
            ContentKind = SceneContentKind.PointCloud,
        });
        await registration.RegisterAsync(CreateSeedRecord(EnterpriseSceneId, "Enterprise Scene") with
        {
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Buildings,
            EditionGate = "enterprise",
        });
        await registration.RegisterAsync(CreateSeedRecord(InactiveSceneId, "Inactive Scene") with
        {
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Buildings,
            Status = SceneDatasetStatus.Inactive,
        });
    }

    private SceneDatasetRecord CreateSeedRecord(string id, string name) => new()
    {
        DatasetId = Guid.NewGuid(),
        Id = id,
        Name = name,
        AssetRoot = _fixtureRoot,
        IsPublic = true,
        Status = SceneDatasetStatus.Active,
        CreatedAt = DateTimeOffset.UtcNow,
        CreatedBy = "test",
    };

    private async Task<int> DrainStreamAsync(string sceneId, Metadata headers)
    {
        using var call = _tileClient!.StreamTiles(new Proto.StreamTilesRequest { SceneId = sceneId }, headers);
        var count = 0;
        await foreach (var _ in call.ResponseStream.ReadAllAsync())
        {
            count++;
        }

        return count;
    }

    private Metadata CreateMetadata(string? apiKey)
    {
        var metadata = new Metadata();
        if (!string.IsNullOrEmpty(apiKey))
        {
            metadata.Add("X-API-Key", apiKey);
        }

        if (_fixture.CurrentSchema is not null)
        {
            metadata.Add("X-Honua-Test-Schema", _fixture.CurrentSchema);
        }

        return metadata;
    }

    private static string ResolveFixtureRoot()
    {
        var directory = AppContext.BaseDirectory;
        while (directory is not null)
        {
            var candidate = Path.Join(directory, "tests", "fixtures", "scenes", "fixture-tileset");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = Path.GetDirectoryName(directory);
        }

        throw new DirectoryNotFoundException("Could not locate tests/fixtures/scenes/fixture-tileset.");
    }
}
