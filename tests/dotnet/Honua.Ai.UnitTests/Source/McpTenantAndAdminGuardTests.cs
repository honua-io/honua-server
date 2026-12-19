// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.Deployment.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpTenantAndAdminGuardTests
{
    private const string ServiceId = "svc-parcels";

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
            .Returns(ActivePublishedService("svc-other"));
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
            .Returns([ActivePublishedService("svc-other")]);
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

    private static PublishedServiceRecord ActivePublishedService(string serviceId) => new()
    {
        ServiceId = serviceId,
        IntentId = "intent-other",
        SourceKind = PublishSourceKind.ResultPackage,
        SourceId = "pkg-other",
        TargetKind = PublishTargetKind.FeatureService,
        Status = PublishedServiceStatus.Active,
        PublishedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch
    };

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

    private sealed class WorkspaceContextSpec
    {
        public string? TenantId { get; init; }
        public bool MultiTenant { get; init; }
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
