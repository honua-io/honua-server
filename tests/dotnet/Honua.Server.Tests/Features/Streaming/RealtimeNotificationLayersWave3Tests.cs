// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Realtime;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Streaming;

[SecurityTest]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class RealtimeNotificationLayersWave3Tests
{
    [UnitTheory]
    [InlineData("svc-tenant-a")]
    [InlineData("alpha")]
    [InlineData("svc-draft")]
    [InlineData("draft-city")]
    public async Task HandleLayersAsync_CrossTenantOrDraftService_ReturnsNotFoundInsteadOfForbidden(string probe)
    {
        var graph = BuildTenantAndDraftGraph();
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow);
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        var graphs = Substitute.For<IMetadataV2GraphProvider>();
        graphs.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var history = Substitute.For<IMetadataV2EnvironmentSnapshotReader>();

        await using var services = CreateServices("tenant-b");
        var context = CreateContext(services, $"?serviceId={probe}");

        var result = await RealtimeNotificationEndpoints.HandleLayersAsync(context, provider, graphs, history);

        Assert.Equal(StatusCodes.Status404NotFound, ((IStatusCodeHttpResult)result).StatusCode);
        provider.DidNotReceive().Subscribe(Arg.Any<RealtimeSubscriptionRequest>());
    }

    [UnitTest]
    public async Task HandleLayersAsync_DuplicateDisplayNameAcrossTenants_ResolvesCallersTenantService()
    {
        var before = new MetadataV2GraphSnapshot(BuildSharedNameGraph("v1"), "before", DateTimeOffset.UtcNow);
        var after = new MetadataV2GraphSnapshot(BuildSharedNameGraph("v2"), "after", DateTimeOffset.UtcNow);
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        var graphs = Substitute.For<IMetadataV2GraphProvider>();
        var history = Substitute.For<IMetadataV2EnvironmentSnapshotReader>();
        graphs.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(after);
        history.GetByEtagAsync(after.Graph.Environment, "before", Arg.Any<CancellationToken>()).Returns(before);
        history.GetByEtagAsync(after.Graph.Environment, "after", Arg.Any<CancellationToken>()).Returns(after);
        provider.Subscribe(Arg.Do<RealtimeSubscriptionRequest>(value =>
        {
            value.Writer.TryWrite(new RealtimeDelivery.Event(new RealtimeEvent(
                RealtimeFamily.Catalog,
                2,
                after.Graph.Environment,
                "catalog.changed",
                JsonElement.Parse("{\"etag\":\"after\",\"previousEtag\":\"before\"}"),
                DateTimeOffset.UtcNow)));
            value.Writer.TryComplete();
        })).Returns(Substitute.For<IRealtimeSubscription>());

        await using var services = CreateServices("tenant-b");
        var context = CreateContext(services, "?serviceId=shared-city");
        context.Request.Headers["Last-Event-ID"] = "catalog:1";

        var result = await RealtimeNotificationEndpoints.HandleLayersAsync(context, provider, graphs, history);

        Assert.NotEqual(StatusCodes.Status403Forbidden, (result as IStatusCodeHttpResult)?.StatusCode);
        Assert.NotEqual(StatusCodes.Status404NotFound, (result as IStatusCodeHttpResult)?.StatusCode);
        var output = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.Contains("\"serviceId\":\"svc-b\"", output);
        Assert.Contains("\"layerId\":7", output);
        Assert.DoesNotContain("svc-a", output);
    }

    [UnitTest]
    public async Task HandleLayersAsync_PublicationScopedToOtherTenant_IsHiddenFromCaller()
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-shared", "shared", protocols: ServiceProtocols.All)
            .AddResource("res-a", "resource-a")
            .AddPublication("pub-a", "svc-shared", "res-a", layerIndex: 0);
        var baseGraph = builder.Build();
        var graph = baseGraph with
        {
            Publications =
            [
                baseGraph.Publications[0] with
                {
                    Metadata = baseGraph.Publications[0].Metadata with { Tenant = "tenant-a" },
                },
            ],
        };
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag-pub", DateTimeOffset.UtcNow);
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        var graphs = Substitute.For<IMetadataV2GraphProvider>();
        graphs.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var history = Substitute.For<IMetadataV2EnvironmentSnapshotReader>();

        await using var services = CreateServices("tenant-b");
        var context = CreateContext(services, "?serviceId=svc-shared");

        var result = await RealtimeNotificationEndpoints.HandleLayersAsync(context, provider, graphs, history);

        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)result).StatusCode);
        provider.DidNotReceive().Subscribe(Arg.Any<RealtimeSubscriptionRequest>());
    }

    [UnitTest]
    public async Task HandleLayersAsync_LayerRefusedByFieldMask_ReturnsForbidden()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-shared", "shared", protocols: ServiceProtocols.All)
            .AddResource("res-a", "resource-a")
            .AddPublication("pub-a", "svc-shared", "res-a", layerIndex: 0)
            .Build();
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag-mask", DateTimeOffset.UtcNow);
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        var graphs = Substitute.For<IMetadataV2GraphProvider>();
        graphs.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var history = Substitute.For<IMetadataV2EnvironmentSnapshotReader>();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException()));

        await using var services = CreateServices("tenant-a", masks);
        var context = CreateContext(services, "?serviceId=svc-shared");

        var result = await RealtimeNotificationEndpoints.HandleLayersAsync(context, provider, graphs, history);

        Assert.Equal(StatusCodes.Status403Forbidden, ((IStatusCodeHttpResult)result).StatusCode);
        provider.DidNotReceive().Subscribe(Arg.Any<RealtimeSubscriptionRequest>());
    }

    private static MetadataV2Graph BuildTenantAndDraftGraph()
    {
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddService("svc-tenant-a", "alpha", protocols: ServiceProtocols.All)
            .AddResource("res-a", "res-a")
            .AddPublication("pub-a", "svc-tenant-a", "res-a", layerIndex: 0)
            .AddService("svc-draft", "draft-city", protocols: ServiceProtocols.All)
            .AddResource("res-draft", "res-draft")
            .AddPublication("pub-draft", "svc-draft", "res-draft", layerIndex: 0)
            .Build();

        return baseGraph with
        {
            Services =
            [
                baseGraph.Services[0] with
                {
                    Metadata = baseGraph.Services[0].Metadata with { Tenant = "tenant-a" },
                },
                baseGraph.Services[1] with
                {
                    Metadata = baseGraph.Services[1].Metadata with { Tenant = "tenant-b" },
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Draft },
                },
            ],
        };
    }

    private static MetadataV2Graph BuildSharedNameGraph(string suffix)
    {
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddService("svc-a", "shared-city", protocols: ServiceProtocols.All)
            .AddResource("res-a", "a-" + suffix)
            .AddPublication("pub-a", "svc-a", "res-a", layerIndex: 0)
            .AddService("svc-b", "shared-city", protocols: ServiceProtocols.All)
            .AddResource("res-b", "b-" + suffix)
            .AddPublication("pub-b", "svc-b", "res-b", layerIndex: 7)
            .Build();

        return baseGraph with
        {
            Services =
            [
                baseGraph.Services[0] with { Metadata = baseGraph.Services[0].Metadata with { Tenant = "tenant-a" } },
                baseGraph.Services[1] with { Metadata = baseGraph.Services[1].Metadata with { Tenant = "tenant-b" } },
            ],
            Resources =
            [
                baseGraph.Resources[0] with { Metadata = baseGraph.Resources[0].Metadata with { Tenant = "tenant-a" } },
                baseGraph.Resources[1] with { Metadata = baseGraph.Resources[1].Metadata with { Tenant = "tenant-b" } },
            ],
            Publications =
            [
                baseGraph.Publications[0] with { Metadata = baseGraph.Publications[0].Metadata with { Tenant = "tenant-a" } },
                baseGraph.Publications[1] with { Metadata = baseGraph.Publications[1].Metadata with { Tenant = "tenant-b" } },
            ],
        };
    }

    private static ServiceProvider CreateServices(string tenantId, IFieldMaskSource? masks = null)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        tenant.Source.Returns(TenantContextSource.Claim);
        var services = new ServiceCollection()
            .AddOptions()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(tenant);
        if (masks is not null)
        {
            services.AddSingleton(masks);
        }

        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services, string query)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "requester")], "test")),
        };
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();
        return context;
    }
}
