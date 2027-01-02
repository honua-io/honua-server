// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpServiceCollectionExtensionsTests
{
    [UnitTest]
    public void AddMcpDataAccessSurface_DoesNotRegisterPromotionResourceHandlers()
    {
        var services = BuildBaseServices();
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredResourceHandlers(services)
            .Should().NotContain(new[]
            {
                typeof(PublishedServiceResource),
                typeof(DeploymentResource),
                typeof(PromotionSurfaceIndexResource)
            }, "the promotion surface is opt-in via AddMcpPromotionSurface");
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_RegistersFeatureCatalogResource()
    {
        var services = BuildBaseServices();
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredResourceHandlers(services)
            .Should().Contain(typeof(FeatureCatalogResource),
                "honua://catalog/features serves a static embedded drift-gated artifact (#1946), "
                + "so it is registered in the default composition unlike the persistence-backed "
                + "promotion resources.");
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_RegistersPublishServiceTool()
    {
        var services = BuildBaseServices();
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredToolHandlers(services)
            .Should().Contain(typeof(PublishServiceTool),
                "honua_publish_service is the default authoring/publishing tool; it gates "
                + "on IOperationInvoker at invocation time, so it is always advertised.");
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_RegistersPublishMapTool()
    {
        var services = BuildBaseServices();
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredToolHandlers(services)
            .Should().Contain(typeof(PublishMapTool));
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_DoesNotRegisterFallbackPromotionStores()
    {
        var services = BuildBaseServices();
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        services.Any(d => d.ServiceType == typeof(IPublishedServiceStore))
            .Should().BeFalse("the transport registrar must not invent canonical publishing persistence");
        services.Any(d => d.ServiceType == typeof(IDeploymentStore))
            .Should().BeFalse("the transport registrar must not invent canonical deployment persistence");
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_WithLocationServicesRegistered_RegistersGeocodeAndRouteTools()
    {
        var services = BuildBaseServices();
        services.AddScoped(_ => Substitute.For<IGeocodeCoordinatorService>());
        services.AddScoped(_ => Substitute.For<IRoutingProvider>());

        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredToolHandlers(services)
            .Should().Contain(new[]
            {
                typeof(GeocodeTool),
                typeof(RouteTool)
            }, "the default server composition registers geocoding and routing before the MCP operator surface");
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_WithoutOpsObservabilityReader_DoesNotRegisterOpsObservabilitySurface()
    {
        var services = BuildBaseServices();

        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredToolHandlers(services)
            .Should().NotContain(new[]
            {
                typeof(OpsHealthTool),
                typeof(OpsFindingsTool),
                typeof(AlertEventsTool),
                typeof(OperateEventsTool),
                typeof(OpsEventsTool),
                typeof(OpsRecentErrorsTool)
            }, "ops observability tools must only be advertised when the server reader is wired");
        RegisteredResourceHandlers(services)
            .Should().NotContain(new[]
            {
                typeof(OpsHealthResource),
                typeof(OpsFindingsResource)
            }, "ops resources must only be advertised when the server reader is wired");
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_WithOpsObservabilityReader_RegistersOpsObservabilitySurface()
    {
        var services = BuildBaseServices();
        services.AddScoped(_ => Substitute.For<IMcpOpsObservabilityReader>());

        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredToolHandlers(services)
            .Should().Contain(new[]
            {
                typeof(OpsHealthTool),
                typeof(OpsFindingsTool),
                typeof(AlertEventsTool),
                typeof(OperateEventsTool),
                typeof(OpsEventsTool),
                typeof(OpsRecentErrorsTool)
            }, "the full server composition registers the MCP ops reader before the operator surface");
        RegisteredResourceHandlers(services)
            .Should().Contain(new[]
            {
                typeof(OpsHealthResource),
                typeof(OpsFindingsResource)
            }, "ops health/findings are fixed MCP resources backed by the same reader");
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_WithoutPlatformOpsReader_DoesNotRegisterPlatformOpsTools()
    {
        var services = BuildBaseServices();

        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredToolHandlers(services)
            .Should().NotContain(new[]
            {
                typeof(PlatformReleaseStatusTool),
                typeof(DeployOperationsTool),
                typeof(SupportedOperationKindsTool),
                typeof(ProposeRollbackTool)
            }, "platform-ops tools must only be advertised when the server reader is wired");
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_WithPlatformOpsReader_RegistersPlatformOpsTools()
    {
        var services = BuildBaseServices();
        services.AddScoped(_ => Substitute.For<IMcpPlatformOpsReader>());

        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());

        RegisteredToolHandlers(services)
            .Should().Contain(new[]
            {
                typeof(PlatformReleaseStatusTool),
                typeof(DeployOperationsTool),
                typeof(SupportedOperationKindsTool),
                typeof(ProposeRollbackTool)
            }, "the full server composition registers the MCP platform-ops reader before the operator surface");
    }

    [UnitTest]
    public void AddMcpPromotionSurface_RegistersPromotionResourceHandlersOnly()
    {
        var services = BuildBaseServices();
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());
        services.AddMcpPromotionSurface();

        RegisteredResourceHandlers(services)
            .Should().Contain(new[]
            {
                typeof(PublishedServiceResource),
                typeof(DeploymentResource),
                typeof(PromotionSurfaceIndexResource)
            });

        services.Any(d => d.ServiceType == typeof(IPublishedServiceStore))
            .Should().BeFalse("AddMcpPromotionSurface must not register any store fallbacks");
        services.Any(d => d.ServiceType == typeof(IDeploymentStore))
            .Should().BeFalse("AddMcpPromotionSurface must not register any store fallbacks");
    }

    [UnitTest]
    public void AddMcpPromotionSurface_WithCanonicalPersistenceAlreadyRegistered_ResolvesSurfaceFromCanonicalStores()
    {
        var canonicalPublishedServices = Substitute.For<IPublishedServiceStore>();
        var canonicalDeployments = Substitute.For<IDeploymentStore>();

        var services = BuildBaseServices();
        services.AddSingleton(canonicalPublishedServices);
        services.AddSingleton(canonicalDeployments);
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());
        services.AddMcpPromotionSurface();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IPublishedServiceStore>().Should().BeSameAs(canonicalPublishedServices);
        provider.GetRequiredService<IDeploymentStore>().Should().BeSameAs(canonicalDeployments);
        provider.GetServices<IMcpResource>().OfType<PublishedServiceResource>().Should().ContainSingle();
        provider.GetServices<IMcpResource>().OfType<DeploymentResource>().Should().ContainSingle();
    }

    [UnitTest]
    public async Task AddMcpDataAccessSurface_WithoutASystemDatabase_PublishesLocalNotifications()
    {
        var services = BuildBaseServices();
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();
        var sessions = provider.GetRequiredService<McpSessionManager>();
        var sessionId = sessions.CreateSession();
        sessions.TryGetReader(sessionId, out var reader).Should().BeTrue();
        var publisher = provider.GetRequiredService<IMcpNotificationPublisher>();

        using var status = JsonDocument.Parse("""{"jobId":"local-job"}""");
        (await publisher.PublishMessage(sessionId, "info", "honua.jobs", status.RootElement)).Should().BeTrue();
        reader.TryRead(out var message).Should().BeTrue();
        message.Should().Contain("notifications/message");
        (await publisher.BroadcastResourcesListChanged()).Should().Be(1);
        reader.TryRead(out var broadcast).Should().BeTrue();
        broadcast.Should().Contain("notifications/resources/list_changed");
        (await publisher.PublishMessage("unknown-session", "info", "honua.jobs", status.RootElement)).Should().BeFalse();
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_WithSceneCatalogReaderButWithoutSceneCatalogFlag_DoesNotRegisterSceneTools()
    {
        var services = BuildBaseServices();
        services.AddScoped(_ => Substitute.For<Honua.Core.Features.Scene.Abstractions.ISceneCatalogReader>());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Capabilities:Experimental:serve.3d-tiles-scene:Enabled"] = "true"
            })
            .Build();

        services.AddMcpDataAccessSurface(config);

        RegisteredToolHandlers(services)
            .Should().NotContain(new[]
            {
                typeof(Honua.Ai.Protocols.Mcp.SceneTools.SceneListTool),
                typeof(Honua.Ai.Protocols.Mcp.SceneTools.SceneGetTool),
                typeof(Honua.Ai.Protocols.Mcp.SceneTools.SceneResolveTool)
            });
    }

    [UnitTest]
    public void AddMcpDataAccessSurface_WithSceneCatalogReaderAndSceneCatalogFlag_RegistersSceneTools()
    {
        var services = BuildBaseServices();
        services.AddScoped(_ => Substitute.For<Honua.Core.Features.Scene.Abstractions.ISceneCatalogReader>());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Capabilities:Experimental:scene.catalog:Enabled"] = "true"
            })
            .Build();

        services.AddMcpDataAccessSurface(config);

        RegisteredToolHandlers(services)
            .Should().Contain(new[]
            {
                typeof(Honua.Ai.Protocols.Mcp.SceneTools.SceneListTool),
                typeof(Honua.Ai.Protocols.Mcp.SceneTools.SceneGetTool),
                typeof(Honua.Ai.Protocols.Mcp.SceneTools.SceneResolveTool)
            });
    }

    [UnitTest]
    public async Task AddMcpDataAccessSurface_WiresProvenanceReceiptsAndAgentNotesEndToEnd()
    {
        var services = BuildDiEndToEndServices();
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IMcpProvenanceReceiptStore>().Should().BeOfType<InMemoryMcpProvenanceReceiptStore>();
        var resources = provider.GetServices<IMcpResource>().ToArray();
        resources.Should().Contain(r => r is ProvenanceReceiptResource);
        resources.Should().Contain(r => r is LayerAgentNoteResource);
        resources.Should().Contain(r => r is OperationAgentNoteResource);

        var surface = provider.GetRequiredService<McpDataAccessSurface>();
        var check = new McpRegistryBindingStartupCheck(
            surface,
            provider.GetRequiredService<ICapabilityRegistry>(),
            Options.Create(new CapabilityRegistryBindingOptions { RegistryBinding = true }));
        await check.StartAsync(CancellationToken.None);

        await AssertQueryEmitsReadableReceiptAsync(surface, provider);
        await AssertAgentNotesReadableAsync(surface, provider);
    }

    private static async Task AssertQueryEmitsReadableReceiptAsync(McpDataAccessSurface surface, IServiceProvider provider)
    {
        var queryResp = await surface.DispatchAsync(
            BuildDiCallerContext(provider, "tenant-a"),
            ParseRpc("""{"jsonrpc":"2.0","id":"q-1","method":"tools/call","params":{"name":"honua_query_features","arguments":{"serviceId":"svc-parcels","serviceLayerIndex":0,"limit":5,"returnGeometry":false}}}"""),
            CancellationToken.None);
        queryResp!.Error.Should().BeNull();
        var queryResult = queryResp.Result!.Value;
        queryResult.GetProperty("isError").GetBoolean().Should().BeFalse(queryResult.GetRawText());
        var structured = queryResult.GetProperty("structuredContent");
        var receiptId = structured.GetProperty(McpAnswerProvenanceConstants.PropertyName).GetProperty("receipt_id").GetString()!;
        receiptId.Should().StartWith("rcpt_");

        var receiptResp = await surface.DispatchAsync(
            BuildDiCallerContext(provider, "tenant-a"),
            ReadResourceRpc("r-1", McpResourceUris.ProvenanceReceiptUri(receiptId)),
            CancellationToken.None);
        receiptResp!.Error.Should().BeNull();
        receiptResp.Result!.Value.GetProperty("contents")[1].GetProperty("text").GetString()!.Should().Contain(receiptId);
    }

    private static async Task AssertAgentNotesReadableAsync(McpDataAccessSurface surface, IServiceProvider provider)
    {
        var layerNoteResp = await surface.DispatchAsync(
            BuildDiCallerContext(provider, "tenant-a"),
            ReadResourceRpc("l-1", McpResourceUris.LayerAgentNoteUri("pub-parcels")),
            CancellationToken.None);
        layerNoteResp!.Error.Should().BeNull();
        layerNoteResp.Result!.Value.GetProperty("contents")[1].GetProperty("text").GetString()!.Should().Contain("pub-parcels");

        var opId = new BuiltInProcessCatalog().ListProcesses()[0].ProcessId;
        var opNoteResp = await surface.DispatchAsync(
            BuildDiCallerContext(provider, "tenant-a"),
            ReadResourceRpc("o-1", McpResourceUris.OperationAgentNoteUri(opId)),
            CancellationToken.None);
        opNoteResp!.Error.Should().BeNull();
        opNoteResp.Result!.Value.GetProperty("contents")[1].GetProperty("text").GetString()!.Should().Contain(opId);
    }

    private static McpJsonRpcRequest ReadResourceRpc(string id, string uri)
        => ParseRpc($$"""{"jsonrpc":"2.0","id":"{{id}}","method":"resources/read","params":{"uri":"{{uri}}" } }""");

    private static ServiceCollection BuildDiEndToEndServices()
    {
        var services = BuildBaseServices();
        services.AddSingleton<IProcessCatalog>(new BuiltInProcessCatalog());
        services.AddSingleton(Substitute.For<IOperatorAuthorizationEvaluator>());
        services.AddSingleton(BuildDiGraphProvider());
        services.AddSingleton(BuildDiFeatureReader());
        services.AddSingleton(Substitute.For<IGeometryService>());
        services.AddSingleton(Substitute.For<IFilterExpressionService>());
        services.AddSingleton(BuildDiAccessEvaluator());
        return services;
    }

    private static IMetadataV2GraphProvider BuildDiGraphProvider()
    {
        var graph = BuildDiParcelsGraph();
        var provider = Substitute.For<IMetadataV2GraphProvider>();
        provider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow));
        return provider;
    }

    private static MetadataV2Graph BuildDiParcelsGraph()
    {
        static MetadataV2ObjectMetadata Meta(string id) => new() { Id = id, Name = "parcels", Tenant = "tenant-a" };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = Meta("bind-parcels"),
            ResourceId = "res-parcels",
            StorageLayerId = 42,
            Locator = "public.parcels",
        };
        var resource = new MetadataV2Object
        {
            Metadata = Meta("res-parcels"),
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = [binding.Metadata.Id],
            PrimaryStorageBindingId = binding.Metadata.Id,
            SchemaFields = [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false }],
        };
        var service = new MetadataV2Service { Metadata = Meta("svc-parcels"), Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures] };
        var publication = new MetadataV2Layer
        {
            Metadata = Meta("pub-parcels"),
            ResourceId = resource.Metadata.Id,
            ServiceId = service.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = 0,
        };
        return new MetadataV2Graph { Revision = 1, Resources = [resource], StorageBindings = [binding], Services = [service], Publications = [publication] };
    }

    private static IFeatureReader BuildDiFeatureReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        var feature = new Feature
        {
            Id = 1,
            Geometry = null,
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("objectid", 1),
        };
        reader.QueryAsync(42, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature> { Items = [feature], HasMoreResults = false, TotalCount = 1 });
        reader.CountAsync(42, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(1L);
        return reader;
    }

    private static IAccessPolicyEvaluator BuildDiAccessEvaluator()
    {
        var allowed = Honua.Core.Features.Security.Domain.AccessDecision.Allowed();
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(allowed);
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Task.FromResult(allowed));
        return evaluator;
    }

    private static DefaultHttpContext BuildDiCallerContext(IServiceProvider provider, string tenantId)
    {
        var tenantContext = new RequestTenantContext();
        tenantContext.Set(tenantId, TenantContextSource.Claim);
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "alice"),
                new Claim(ClaimTypes.Name, "alice"),
                new Claim(CanonicalSecurityActor.EffectiveTenantClaim, tenantId),
            ],
            authenticationType: "TestAuth");
        identity.FindFirst(CanonicalSecurityActor.EffectiveTenantClaim)!
            .Properties[CanonicalSecurityActor.FrameworkOwnedClaimProperty] = bool.TrueString;
        var scope = new ServiceCollection()
            .AddSingleton<ITenantContext>(tenantContext)
            .BuildServiceProvider();
        return new DefaultHttpContext
        {
            RequestServices = new DiCompositeServiceProvider(scope, provider),
            User = new ClaimsPrincipal(identity),
        };
    }

    private static McpJsonRpcRequest ParseRpc(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Deserialize(McpJsonContext.Default.McpJsonRpcRequest)!;
    }

    private sealed class DiCompositeServiceProvider(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => primary.GetService(serviceType) ?? fallback.GetService(serviceType);
    }

}
