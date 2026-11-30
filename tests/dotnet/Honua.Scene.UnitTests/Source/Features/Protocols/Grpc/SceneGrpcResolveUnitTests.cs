// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Catalog;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Scene;
using Honua.Scene.Grpc;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class SceneGrpcResolveUnitTests
{
    private const string PublicBaseUrl = "https://maps.example.test";
    private const string NativeGrpcTarget = "https://grpc.maps.example.test:443";
    private const string GrpcWebTarget = "https://web.maps.example.test:8443";

    [UnitTest]
    public void ToSceneMetadata_PopulatesCatalogAxesAuthAndLinks_WithExplicitUnclassified()
    {
        var legacy = new SceneDatasetRecord
        {
            Id = "legacy-district",
            Name = "Legacy District",
            AssetRoot = "/data/legacy",
            DatasetType = SceneDatasetType.HostedTiles,
            IsPublic = true,
            RequiresAuth = false,
            CreatedBy = "tester",
        };

        var metadata = SceneGrpcMapping.ToSceneMetadata(legacy, PublicBaseUrl);

        metadata.ServingFormat.Should().Be(Proto.SceneServingFormat.ThreeDTiles);
        metadata.ContentKind.Should().Be(Proto.SceneContentKind.Unclassified);
        ((int)metadata.ContentKind).Should().Be(5);
        metadata.Auth.Should().NotBeNull();
        metadata.Auth.RequiresAuthentication.Should().BeFalse();
        metadata.Auth.Schemes.Should().BeEmpty();
        metadata.Links.Should().Contain(link => link.Rel == "self" && link.Href == $"{PublicBaseUrl}/api/scenes/legacy-district");
        metadata.Links.Should().Contain(link => link.Rel == "resolve" && link.Href == $"{PublicBaseUrl}/api/scenes/legacy-district/resolve");
    }

    [UnitTest]
    public void ToResolveSceneResponse_ProtectedScene_EmitsPostAccessSessionForHttpOnlyAndOmitsForGrpc()
    {
        var record = new SceneDatasetRecord
        {
            Id = "protected-campus",
            Name = "Protected Campus",
            AssetRoot = "/data/campus",
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Mesh,
            IsPublic = false,
            RequiresAuth = true,
            AllowedRoles = ["campus-viewer"],
            CreatedBy = "tester",
        };
        var entry = SceneCatalog.ToEntry(record);
        var resolution = SceneCatalog.ResolveEndpoints(entry, PublicBaseUrl);
        var targets = SceneGrpcTargetResolver.ResolveTargets(BuildGrpcConfig("true"));

        var response = SceneGrpcResolutionMapper.ToResolveSceneResponse(new SceneResolveProjectionInput
        {
            Entry = entry,
            Resolution = resolution,
            SafeHttpBaseUrl = PublicBaseUrl,
            GrpcTargets = targets,
            EditionEntitled = true,
            ThreeDTilesDeliveryPermitted = true,
        });

        response.SceneId.Should().Be("protected-campus");
        response.ServingFormat.Should().Be(Proto.SceneServingFormat.ThreeDTiles);
        response.ContentKind.Should().Be(Proto.SceneContentKind.ThreeDObject);
        response.Auth.RequiresAuthentication.Should().BeTrue();
        response.Auth.Schemes.Should().Equal("Bearer", "ApiKey");
        response.Endpoints.Should().HaveCount(3);

        var httpEndpoint = response.Endpoints.Single(e => e.DeliveryCase == Proto.ResolvedSceneEndpoint.DeliveryOneofCase.Http);
        httpEndpoint.EndpointId.Should().Be("protected-campus:3d-tiles:http");
        httpEndpoint.EndpointFormat.Should().Be(Proto.SceneEndpointFormat.ThreeDTiles);
        httpEndpoint.Http.Url.Should().Be($"{PublicBaseUrl}/scenes/protected-campus/tileset.json");
        httpEndpoint.Http.AccessSession.Should().NotBeNull();
        httpEndpoint.Http.AccessSession.Href.Should().Be($"{PublicBaseUrl}/scenes/protected-campus/access-envelope");
        httpEndpoint.Http.AccessSession.Method.Should().Be("POST");

        var nativeGrpc = response.Endpoints.Single(e =>
            e.DeliveryCase == Proto.ResolvedSceneEndpoint.DeliveryOneofCase.GrpcTile
            && e.GrpcTile.TransportProfile == Proto.SceneGrpcTransportProfile.Grpc);
        AssertGrpcTileEndpoint(nativeGrpc, "protected-campus:3d-tiles:grpc", "application/grpc");
        nativeGrpc.GrpcTile.TargetUri.Should().Be(NativeGrpcTarget);
        nativeGrpc.GrpcTile.Authority.Should().Be("grpc.maps.example.test:443");

        var grpcWeb = response.Endpoints.Single(e =>
            e.DeliveryCase == Proto.ResolvedSceneEndpoint.DeliveryOneofCase.GrpcTile
            && e.GrpcTile.TransportProfile == Proto.SceneGrpcTransportProfile.GrpcWeb);
        AssertGrpcTileEndpoint(grpcWeb, "protected-campus:3d-tiles:grpc-web", "application/grpc-web");
        grpcWeb.GrpcTile.TargetUri.Should().Be(GrpcWebTarget);
        grpcWeb.GrpcTile.Authority.Should().Be("web.maps.example.test:8443");

        var serialized = JsonFormatter.Default.Format(response);
        serialized.Should().NotContain("campus-viewer").And.NotContain("token=").And.NotContain("X-Honua-Token");
    }

    private static void AssertGrpcTileEndpoint(
        Proto.ResolvedSceneEndpoint endpoint,
        string expectedId,
        string expectedMediaType)
    {
        endpoint.EndpointId.Should().Be(expectedId);
        endpoint.MediaType.Should().Be(expectedMediaType);
        endpoint.Http.Should().BeNull();
        endpoint.GrpcTile.TlsRequired.Should().BeTrue();
        endpoint.GrpcTile.ServiceName.Should().Be("geospatial.v1.TileService");
        endpoint.GrpcTile.SceneId.Should().Be("protected-campus");
        endpoint.GrpcTile.GetTile.FullMethodName.Should().Be("geospatial.v1.TileService/GetTile");
        endpoint.GrpcTile.GetTile.CallShape.Should().Be(Proto.SceneGrpcCallShape.Unary);
        endpoint.GrpcTile.StreamTiles.FullMethodName.Should().Be("geospatial.v1.TileService/StreamTiles");
        endpoint.GrpcTile.StreamTiles.CallShape.Should().Be(Proto.SceneGrpcCallShape.ServerStreaming);
    }

    [UnitTest]
    public void ToResolveSceneResponse_CopcScene_NeverAdvertisesTileService()
    {
        var record = new SceneDatasetRecord
        {
            Id = "lidar-harbor",
            Name = "Harbor LiDAR",
            AssetRoot = "/data/lidar",
            TilesetFileName = "harbor.copc.laz",
            ServingFormat = SceneServingFormat.Copc,
            ContentKind = SceneContentKind.PointCloud,
            IsPublic = false,
            RequiresAuth = true,
            CreatedBy = "tester",
        };
        var entry = SceneCatalog.ToEntry(record);
        var resolution = SceneCatalog.ResolveEndpoints(entry, PublicBaseUrl);
        var targets = SceneGrpcTargetResolver.ResolveTargets(BuildGrpcConfig("true"));

        var response = SceneGrpcResolutionMapper.ToResolveSceneResponse(new SceneResolveProjectionInput
        {
            Entry = entry,
            Resolution = resolution,
            SafeHttpBaseUrl = PublicBaseUrl,
            GrpcTargets = targets,
            EditionEntitled = true,
            ThreeDTilesDeliveryPermitted = false,
        });

        response.ServingFormat.Should().Be(Proto.SceneServingFormat.Copc);
        response.ContentKind.Should().Be(Proto.SceneContentKind.PointCloud);
        response.Endpoints.Should().ContainSingle();
        response.Endpoints[0].EndpointFormat.Should().Be(Proto.SceneEndpointFormat.Copc);
        response.Endpoints[0].DeliveryCase.Should().Be(Proto.ResolvedSceneEndpoint.DeliveryOneofCase.Http);
        response.Endpoints[0].Http.AccessSession.Method.Should().Be("POST");
    }

    [UnitTest]
    public async Task ResolveAndTileService_WhenEvidenceFlagDisabled_SuppressesAndBlocksDirectBypass()
    {
        var config = BuildGrpcConfig("false");
        var dataset = new SceneDataset
        {
            Id = "suppressed-scene",
            Name = "Suppressed Scene",
            AssetRoot = "/tmp/suppressed",
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Buildings,
        };
        var registry = new StubSceneRegistry(dataset);
        var callContext = CreateCallContext(config, licenseStatus: null, registration: null);

        var sceneService = new HonuaSceneGrpcService(
            registry,
            Options.Create(new SceneDatasetOptions()),
            NullLogger<HonuaSceneGrpcService>.Instance);
        var tileService = new HonuaTileGrpcService(registry, NullLogger<HonuaTileGrpcService>.Instance, config);

        var resolved = await sceneService.ResolveScene(new Proto.ResolveSceneRequest { SceneId = dataset.Id }, callContext);
        resolved.Endpoints.Should().BeEmpty();

        var getTile = async () => await tileService.GetTile(
            new Proto.GetTileRequest { SceneId = dataset.Id, NodeId = "0" },
            callContext);
        (await getTile.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);

        var streamTiles = async () => await tileService.StreamTiles(
            new Proto.StreamTilesRequest { SceneId = dataset.Id },
            new NoOpStreamWriter(),
            callContext);
        (await streamTiles.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
    }

    [UnitTest]
    public async Task ResolveAndTileService_WhenUnentitledEditionGate_SuppressesAndBlocksDirectBypass()
    {
        var config = BuildGrpcConfig("true");
        var record = new SceneDatasetRecord
        {
            Id = "enterprise-scene",
            Name = "Enterprise Scene",
            AssetRoot = "/tmp/enterprise",
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Buildings,
            EditionGate = "enterprise",
            IsPublic = true,
            Status = SceneDatasetStatus.Active,
            CreatedBy = "tester",
        };
        var communityLicense = new LicenseStatus(HonuaEdition.Community, IsValid: true, ExpiresAt: null, LicensedTo: "community");
        var registration = new StubSceneRegistration(record);
        var registry = new StubSceneRegistry(new SceneDataset
        {
            Id = record.Id,
            Name = record.Name,
            AssetRoot = record.AssetRoot,
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Buildings,
        });
        var callContext = CreateCallContext(config, communityLicense, registration);

        var sceneService = new HonuaSceneGrpcService(
            registry,
            Options.Create(new SceneDatasetOptions()),
            NullLogger<HonuaSceneGrpcService>.Instance);
        var tileService = new HonuaTileGrpcService(registry, NullLogger<HonuaTileGrpcService>.Instance, config);

        var resolved = await sceneService.ResolveScene(new Proto.ResolveSceneRequest { SceneId = record.Id }, callContext);
        resolved.Endpoints.Should().BeEmpty();

        var getTile = async () => await tileService.GetTile(
            new Proto.GetTileRequest { SceneId = record.Id, NodeId = "0" },
            callContext);
        (await getTile.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
    }

    [UnitTest]
    public async Task ResolveAndTileService_InactiveDatabaseRecordOverridingConfig_ReturnsNotFound()
    {
        var config = BuildGrpcConfig("true");
        var inactiveRecord = new SceneDatasetRecord
        {
            Id = "shadowed-scene",
            Name = "Shadowed Scene",
            AssetRoot = "/tmp/shadowed",
            Status = SceneDatasetStatus.Inactive,
            IsPublic = true,
            CreatedBy = "tester",
        };
        var configDataset = new SceneDataset
        {
            Id = "shadowed-scene",
            Name = "Config Fallback",
            AssetRoot = "/tmp/shadowed",
            ServingFormat = SceneServingFormat.ThreeDTiles,
        };
        var registry = new StubSceneRegistry(configDataset);
        var registration = new StubSceneRegistration(inactiveRecord);
        var callContext = CreateCallContext(config, licenseStatus: null, registration);

        var sceneService = new HonuaSceneGrpcService(
            registry,
            Options.Create(new SceneDatasetOptions()),
            NullLogger<HonuaSceneGrpcService>.Instance);
        var tileService = new HonuaTileGrpcService(registry, NullLogger<HonuaTileGrpcService>.Instance, config);

        var resolveAct = async () => await sceneService.ResolveScene(
            new Proto.ResolveSceneRequest { SceneId = "shadowed-scene" },
            callContext);
        (await resolveAct.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.NotFound);

        var tileAct = async () => await tileService.GetTile(
            new Proto.GetTileRequest { SceneId = "shadowed-scene", NodeId = "0" },
            callContext);
        (await tileAct.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.NotFound);
    }

    private static IConfiguration BuildGrpcConfig(string threeDTilesEnabledValue)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Public:BaseUrl"] = PublicBaseUrl,
                ["Public:Grpc:TargetUri"] = NativeGrpcTarget,
                ["Public:Grpc:WebTargetUri"] = GrpcWebTarget,
                ["Capabilities:Experimental:Enabled"] = "false",
                ["Capabilities:Experimental:scene.catalog:Enabled"] = "true",
                ["Capabilities:Experimental:serve.3d-tiles-scene:Enabled"] = threeDTilesEnabledValue,
            })
            .Build();

    private static TestCallContext CreateCallContext(
        IConfiguration configuration,
        LicenseStatus? licenseStatus,
        ISceneRegistrationService? registration)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(configuration);

        if (licenseStatus is not null)
        {
            services.AddSingleton<ILicenseStatusProvider>(new StaticLicenseStatusProvider(licenseStatus));
        }

        if (registration is not null)
        {
            services.AddSingleton(registration);
        }

        var context = new TestCallContext();
        context.UserState["__HttpContext"] = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity()),
        };
        return context;
    }

    private sealed class StubSceneRegistry(params SceneDataset[] datasets) : ISceneDatasetRegistry
    {
        private readonly Dictionary<string, SceneDataset> _map = datasets.ToDictionary(d => d.Id, StringComparer.Ordinal);

        public ValueTask<SceneDataset?> FindAsync(string id, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_map.TryGetValue(id, out var dataset) ? dataset : null);
    }

    private sealed class StubSceneRegistration(params SceneDatasetRecord[] records) : ISceneRegistrationService
    {
        private readonly Dictionary<string, SceneDatasetRecord> _byId = records.ToDictionary(r => r.Id, StringComparer.Ordinal);
        public Task<SceneDatasetRecord> RegisterAsync(SceneDatasetRecord record, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SceneDatasetRecord?> GetAsync(Guid datasetId, CancellationToken cancellationToken = default) => Task.FromResult(_byId.Values.FirstOrDefault(r => r.DatasetId == datasetId));
        public Task<SceneDatasetRecord?> GetBySceneIdAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(_byId.TryGetValue(id, out var record) ? record : null);
        public Task<IReadOnlyList<SceneDatasetRecord>> ListAsync(bool includeInactive = false, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SceneDatasetRecord>>(_byId.Values.ToArray());
        public Task<SceneDatasetRecord> UpdateAsync(SceneDatasetRecord record, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeactivateAsync(Guid datasetId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StaticLicenseStatusProvider(LicenseStatus status) : ILicenseStatusProvider
    {
        public LicenseStatus GetCurrentStatus() => status;

        public Task<LicenseUploadResult> UploadLicenseAsync(Stream licenseStream, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class NoOpStreamWriter : IServerStreamWriter<Proto.Tile>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(Proto.Tile message) => Task.CompletedTask;
        public Task WriteAsync(Proto.Tile message, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestCallContext : ServerCallContext
    {
        private readonly Metadata _responseTrailers = new();

        protected override string MethodCore => "/geospatial.v1.SceneService/ResolveScene";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
        protected override Metadata RequestHeadersCore => new();
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => _responseTrailers;
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options)
            => throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
