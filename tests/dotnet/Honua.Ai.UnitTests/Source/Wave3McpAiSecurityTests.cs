// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.AnalysisContent;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.Deployment.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Core.Features.Query;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class Wave3McpAiSecurityTests
{
    private const string ServiceId = "svc-parcels";
    private const string ResourceId = "res-parcels";
    private const int StorageLayerId = 42;

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments")]
    public async Task PromotionIndex_Deployments_NonAdminCaller_IsDenied()
    {
        var deployments = Substitute.For<IDeploymentStore>();
        deployments.ListActiveAsync(Arg.Any<CancellationToken>())
            .Returns([ActiveDeployment("dep-1")]);
        var resource = new PromotionSurfaceIndexResource(
            Substitute.For<IPublishedServiceStore>(),
            deployments,
            Substitute.For<IGeoprocessingJobService>(),
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        var act = () => resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            McpResourceUris.DeploymentsRoot,
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await deployments.DidNotReceiveWithAnyArgs().ListActiveAsync(default);
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments/{deploymentId}")]
    public async Task DeploymentResource_TenantBoundAdmin_IsDeniedWhenMultiTenancyEnabled()
    {
        var deployments = Substitute.For<IDeploymentStore>();
        deployments.GetAsync("dep-1", Arg.Any<CancellationToken>()).Returns(ActiveDeployment("dep-1"));
        var resource = new DeploymentResource(
            deployments,
            Substitute.For<IGeoprocessingJobService>(),
            NullLogger<DeploymentResource>.Instance);
        var context = BuildTenantAdminContext("tenant-a");

        var act = () => resource.ReadAsync(
            context,
            McpResourceUris.DeploymentUri("dep-1"),
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await deployments.DidNotReceiveWithAnyArgs().GetAsync(default!, default);
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments")]
    public async Task PromotionIndex_Deployments_TenantBoundAdmin_IsDeniedWhenMultiTenancyEnabled()
    {
        var deployments = Substitute.For<IDeploymentStore>();
        deployments.ListActiveAsync(Arg.Any<CancellationToken>()).Returns([ActiveDeployment("dep-1")]);
        var resource = new PromotionSurfaceIndexResource(
            Substitute.For<IPublishedServiceStore>(),
            deployments,
            Substitute.For<IGeoprocessingJobService>(),
            NullLogger<PromotionSurfaceIndexResource>.Instance);
        var context = BuildTenantAdminContext("tenant-a");

        var act = () => resource.ReadAsync(context, McpResourceUris.DeploymentsRoot, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await deployments.DidNotReceiveWithAnyArgs().ListActiveAsync(default);
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_TenantBoundCaller_CannotReadGlobalPromotionStore()
    {
        var services = Substitute.For<IPublishedServiceStore>();
        services.FindByPublicIdAsync("svc-other", Arg.Any<CancellationToken>())
            .Returns(new PublishedServiceRecord
            {
                ServiceId = "svc-other",
                IntentId = "intent-other",
                SourceKind = PublishSourceKind.ResultPackage,
                SourceId = "pkg-other",
                TargetKind = PublishTargetKind.FeatureService,
                Status = PublishedServiceStatus.Active,
                PublishedAt = DateTimeOffset.UnixEpoch,
                UpdatedAt = DateTimeOffset.UnixEpoch
            });
        var resource = new PublishedServiceResource(
            services,
            Substitute.For<IDeploymentStore>(),
            Substitute.For<IGeoprocessingJobService>(),
            NullLogger<PublishedServiceResource>.Instance);
        var context = BuildTenantAdminContext("tenant-a");

        var act = () => resource.ReadAsync(
            context,
            McpResourceUris.PublishedServiceUri("svc-other"),
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
        await services.DidNotReceiveWithAnyArgs().FindByPublicIdAsync(default!, default);
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services")]
    public async Task PromotionIndex_PublishedServices_TenantBoundCaller_SkipsGlobalPromotionStore()
    {
        var services = Substitute.For<IPublishedServiceStore>();
        services.ListActiveAsync(Arg.Any<CancellationToken>())
            .Returns(
            [
                new PublishedServiceRecord
                {
                    ServiceId = "svc-other",
                    IntentId = "intent-other",
                    SourceKind = PublishSourceKind.ResultPackage,
                    SourceId = "pkg-other",
                    TargetKind = PublishTargetKind.FeatureService,
                    Status = PublishedServiceStatus.Active,
                    PublishedAt = DateTimeOffset.UnixEpoch,
                    UpdatedAt = DateTimeOffset.UnixEpoch
                }
            ]);
        var resource = new PromotionSurfaceIndexResource(
            services,
            Substitute.For<IDeploymentStore>(),
            Substitute.For<IGeoprocessingJobService>(),
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        var result = await resource.ReadAsync(
            BuildTenantAdminContext("tenant-a"),
            McpResourceUris.PublishedServicesRoot,
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("count").GetInt32().Should().Be(0);
        await services.DidNotReceiveWithAnyArgs().ListActiveAsync(default);
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://workspaces/{workspaceId}")]
    public async Task WorkspaceResource_MultiTenantEnabled_WithNullWorkspaceScope_ReturnsNotFound()
    {
        var resource = BuildWorkspaceResource(scopeId: null);
        var context = BuildWorkspaceContext(new WorkspaceContextSpec { TenantId = "tenant-a", MultiTenant = true });

        var act = () => resource.ReadAsync(context, "honua://workspaces/ws-legacy", CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://workspaces/{workspaceId}")]
    public async Task WorkspaceResource_MultiTenantEnabled_WithNullRequestTenant_ReturnsNotFound()
    {
        var resource = BuildWorkspaceResource(scopeId: "tenant-a");
        var context = BuildWorkspaceContext(new WorkspaceContextSpec { TenantId = null, MultiTenant = true });

        var act = () => resource.ReadAsync(context, "honua://workspaces/ws-legacy", CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RenderMap_AppliedStyleReferencingMaskedField_StripsWithheldLayerBeforeRender()
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_status"));
        var styleCatalog = Substitute.For<IStyleCatalog>();
        styleCatalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns([SecretFilteredStyle()]);
        MapRenderRequest? captured = null;
        var renderer = CapturingRenderer(req => captured = req);
        using var services = BuildRenderServices(new RenderServiceSpec
        {
            MaskSource = maskSource,
            StyleCatalog = styleCatalog,
            Renderer = renderer
        });

        var response = await DispatchRenderAsync(services, "[-10,-10,10,10]");

        response.Error.Should().BeNull();
        captured.Should().NotBeNull();
        captured!.Value.AppliedStyleJsonByLayerId.Should().ContainKey(StorageLayerId);
        captured.Value.AppliedStyleJsonByLayerId![StorageLayerId].Should().NotContain("secret_status");
        captured.Value.AppliedStyleJsonByLayerId[StorageLayerId].Should().NotContain("secret-layer");
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    public async Task PublishResultMaterializer_InputLayerWithRlsPolicy_RefusesPublication()
    {
        var rlsStore = Substitute.For<IRlsPolicyStore>();
        rlsStore.ListPoliciesAsync(Arg.Any<CancellationToken>())
            .Returns(
            [
                new RlsPolicy
                {
                    PolicyId = Guid.NewGuid(),
                    Role = "analyst",
                    Service = ServiceId,
                    Layer = "Parcels Dataset",
                    Attribute = "owner_id",
                    ClaimType = "sub"
                }
            ]);
        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizeLayerAsync(
                Arg.Any<ClaimsPrincipal>(), StorageLayerId, AuthorizationOperation.Query, Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        using var services = BuildPublishServices(rlsStore, authorizer);
        var context = AuthenticatedContext(services);

        var act = () => PublishResultMaterializer.EnsureAudienceNotWidenedAsync(
            context,
            JobReadingLayer(StorageLayerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*row*field*");
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobFailureAsync_WithConnectionStringAndSqlPath_RedactsMessage()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-leak", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(FailedJob("job-leak", "ERROR: relation \"private_parcels\" does not exist; Host=db.internal;Database=honua;Username=svc_reader"));
        var sut = CreateAnalysisService(jobService, []);

        var failure = await sut.GetJobFailureAsync("job-leak", AnalysisPrincipal(), CancellationToken.None);

        failure.Message.Should().NotContain("db.internal");
        failure.Message.Should().NotContain("private_parcels");
        failure.Message.Should().NotContain("svc_reader");
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobLogsAsync_WithPathCloudKeyAndSensitiveMetadataKeys_RedactsAndDrops()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-log-leak", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(FailedJob("job-log-leak", "failed"));
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync("job-log-leak", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionLogTail
            {
                Items =
                [
                    new ExecutionLogEntry
                    {
                        Timestamp = DateTimeOffset.UtcNow,
                        Level = ExecutionLogLevel.Error,
                        Message = "Failed reading /app/secrets/key.pem with AKIAIOSFODNN7EXAMPLE",
                        Metadata = new Dictionary<string, string>
                        {
                            ["authorization"] = "opaque-header",
                            ["dsn"] = "opaque-dsn",
                            ["host"] = "internal-db",
                            ["stage"] = "prepare"
                        }
                    }
                ],
                TotalCount = 1
            });
        var sut = CreateAnalysisService(jobService, [logStore]);

        var logs = await sut.GetJobLogsAsync("job-log-leak", 50, AnalysisPrincipal(), CancellationToken.None);

        var entry = logs.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain("/app/secrets/key.pem");
        entry.Message.Should().NotContain("AKIAIOSFODNN7EXAMPLE");
        entry.Metadata.Should().NotContainKey("authorization");
        entry.Metadata.Should().NotContainKey("dsn");
        entry.Metadata.Should().NotContainKey("host");
        entry.Metadata!["stage"].Should().Be("prepare");
    }

    private static Deployment ActiveDeployment(string deploymentId) => new()
    {
        DeploymentId = deploymentId,
        Source = DeploymentSource.FromPublishedService(ServiceId),
        Target = new DeploymentTarget
        {
            TargetId = "target-1",
            Kind = DeploymentKind.FeatureService,
            HostingMode = HostingMode.ManagedService
        },
        Status = DeploymentStatus.Active,
        PublicationState = DeploymentPublicationState.Published,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch
    };

    private static DefaultHttpContext BuildTenantAdminContext(string tenantId)
    {
        var context = McpTestFactory.AuthenticatedHttpContextWithServices(services =>
        {
            var authorization = Substitute.For<IAuthorizationService>();
            authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
                .Returns(AuthorizationResult.Success());
            services.AddSingleton(authorization);
            services.Configure<TenantContextOptions>(options => options.Enabled = true);
        });
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "tenant-admin"),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim("tenant_id", tenantId)
            ],
            authenticationType: "Test"));
        return context;
    }

    private static WorkspaceResource BuildWorkspaceResource(string? scopeId)
    {
        var lifecycle = Substitute.For<IWorkspaceLifecycleService>();
        lifecycle.GetWorkspaceAsync("ws-legacy", Arg.Any<CancellationToken>())
            .Returns(new Workspace
            {
                WorkspaceId = "ws-legacy",
                Kind = WorkspaceKind.Scratch,
                Label = "legacy",
                OwnerId = "alice",
                ScopeId = scopeId,
                State = WorkspaceLifecycleState.Active,
                CreatedAt = DateTimeOffset.UnixEpoch
            });
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var scopeFactory = new SingleServiceScopeFactory(typeof(IWorkspaceLifecycleService), lifecycle);
        return new WorkspaceResource(jobService, scopeFactory, NullLogger<WorkspaceResource>.Instance);
    }

    private static DefaultHttpContext BuildWorkspaceContext(WorkspaceContextSpec spec)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(spec.TenantId);
        var context = McpTestFactory.AuthenticatedHttpContextWithServices(services =>
        {
            services.AddSingleton(tenant);
            services.Configure<TenantContextOptions>(options => options.Enabled = spec.MultiTenant);
        });
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "alice")],
            authenticationType: "Test"));
        return context;
    }

    private static StyleCatalogRecord SecretFilteredStyle() => new()
    {
        StyleId = "style-secret",
        Title = "Secret Style",
        StyleVersion = 1,
        MapLibreStyleJson = """
            {"version":8,"sources":{},"layers":[{"id":"secret-layer","type":"fill","filter":["==","secret_status","vip"],"paint":{"fill-color":"#ff0000"}}]}
            """
    };

    private static IRasterMapRenderer CapturingRenderer(Action<MapRenderRequest> capture)
    {
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Do(capture), Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = [1, 2, 3, 4], ContentType = "image/png", Width = 64, Height = 64 });
        return renderer;
    }

    private static ServiceProvider BuildRenderServices(RenderServiceSpec spec)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider());
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddOptions<RbacOptions>();
        services.AddSingleton(Substitute.For<IFeatureReader>());
        services.AddSingleton(spec.Renderer);
        var tempFiles = Substitute.For<ITemporaryFileService>();
        tempFiles.StoreTemporaryFileAsync(
                Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<TimeSpan?>(),
                Arg.Any<ClaimsPrincipal?>(), Arg.Any<CancellationToken>())
            .Returns("honua://artifacts/map.png");
        services.AddSingleton(tempFiles);
        if (spec.MaskSource is not null)
        {
            services.AddSingleton(spec.MaskSource);
        }
        if (spec.StyleCatalog is not null)
        {
            services.AddSingleton(spec.StyleCatalog);
        }
        return services.BuildServiceProvider();
    }

    private static async Task<McpJsonRpcResponse> DispatchRenderAsync(IServiceProvider services, string bboxJson)
    {
        var surface = new McpDataAccessSurface(
            [new RenderMapTool(NullLogger<RenderMapTool>.Instance)],
            [],
            NullLogger<McpDataAccessSurface>.Instance);
        using var idDoc = JsonDocument.Parse("\"render-1\"");
        using var paramsDoc = JsonDocument.Parse(
            "{\"name\":\"" + RenderMapTool.ToolName + "\",\"arguments\":{\"layers\":[{\"serviceId\":\""
            + ServiceId + "\",\"serviceLayerIndex\":0}],\"bbox\":" + bboxJson + "}}");
        var request = new McpJsonRpcRequest
        {
            JsonRpc = "2.0",
            Id = idDoc.RootElement.Clone(),
            Method = "tools/call",
            Params = paramsDoc.RootElement.Clone()
        };
        return (await surface.DispatchAsync(AuthenticatedContext(services), request, CancellationToken.None))!;
    }

    private static ServiceProvider BuildPublishServices(IRlsPolicyStore rlsStore, ILayerAccessAuthorizer authorizer)
    {
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.GetProcess("buffer").Returns(new ProcessDefinition
        {
            ProcessId = "buffer",
            Title = "Buffer",
            Description = "Buffer geometries.",
            Category = "geometry",
            ExecutionKind = ProcessExecutionKind.Job,
            OutputArtifactKinds = [ArtifactKind.FeatureLayer],
            Parameters =
            [
                new ProcessParameterSpec
                {
                    Name = "inputLayer",
                    DisplayName = "Input Layer",
                    Description = "Input layer id.",
                    ValueType = ProcessParameterValueType.LayerId,
                    Required = true,
                    IsAuthorizationSelector = true
                }
            ]
        });
        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddSingleton(authorizer);
        services.AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider());
        services.AddSingleton(rlsStore);
        return services.BuildServiceProvider();
    }

    private static ExecutionJobRecord JobReadingLayer(int layerId) => new()
    {
        OperationId = "job-1",
        Status = ExecutionJobStatus.Succeeded,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "test",
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = "gp-buffer",
            Parameters = new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "buffer",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.inputLayer"] = layerId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }
        }
    };

    private static ExecutionJobRecord FailedJob(string jobId, string errorMessage) => new()
    {
        OperationId = jobId,
        Status = ExecutionJobStatus.Failed,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        ErrorMessage = errorMessage,
        CompletedAt = DateTimeOffset.UtcNow,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "test",
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = "gp-test",
            Parameters = new Dictionary<string, string>()
        }
    };

    private static AnalysisContentService CreateAnalysisService(
        IGeoprocessingJobService jobService,
        IEnumerable<IExecutionLogStore> logStores)
        => new(
            new InMemoryAnalysisContentStore(TimeProvider.System),
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            jobService,
            logStores,
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

    private static ClaimsPrincipal AnalysisPrincipal() => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "platform-admin"), new Claim(ClaimTypes.Role, "admin")],
        authenticationType: "Test"));

    private static DefaultHttpContext AuthenticatedContext(IServiceProvider services)
    {
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.RequestServices = services;
        return context;
    }

    private static TestMetadataV2GraphProvider BuildGraphProvider()
    {
        var spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Polygon,
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
            Bbox = new MetadataV2Bbox { West = -10, South = -10, East = 10, North = 10 }
        };
        return new TestMetadataV2GraphBuilder()
            .AddResource(
                ResourceId,
                "Parcels Dataset",
                spatial: spatial,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "secret_status", Type = MetadataV2FieldType.String, Nullable = true }
                ])
            .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .AddService(ServiceId, "Parcels")
            .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: 0, storageBindingId: "bind-parcels")
            .BuildProvider();
    }

    private sealed class WorkspaceContextSpec
    {
        public string? TenantId { get; init; }
        public bool MultiTenant { get; init; }
    }

    private sealed class RenderServiceSpec
    {
        public IFieldMaskSource? MaskSource { get; init; }
        public IStyleCatalog? StyleCatalog { get; init; }
        public required IRasterMapRenderer Renderer { get; init; }
    }

    private sealed class SingleServiceScopeFactory(Type serviceType, object instance) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(new Provider(serviceType, instance));

        private sealed class Scope(IServiceProvider provider) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = provider;
            public void Dispose()
            {
            }
        }

        private sealed class Provider(Type serviceType, object instance) : IServiceProvider
        {
            public object? GetService(Type requestedType) => requestedType == serviceType ? instance : null;
        }
    }
}
