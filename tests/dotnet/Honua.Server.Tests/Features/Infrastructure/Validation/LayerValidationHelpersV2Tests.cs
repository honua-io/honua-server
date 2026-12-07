// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Validation;

[Protocol(Honua.TestKit.Constants.ProtocolNames.TestQuality)]
public sealed class LayerValidationHelpersV2Tests
{
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_TwoServicesWithLayerZero_ResolvesByStorageIdAndReturnsConflictOnZero()
    {
        var context = BuildTwoServiceLayerZeroContext();

        var storageA = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context, layerId: 10, LayerValidationHelpers.ValidationProtocol.ProblemJson, AccessScope.Read);
        storageA.IsValid.Should().BeTrue();
        storageA.Resource!.Metadata.Id.Should().Be("res-a");

        var storageB = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context, layerId: 11, LayerValidationHelpers.ValidationProtocol.OData, AccessScope.Read, ServiceProtocols.OData);
        storageB.IsValid.Should().BeTrue();
        storageB.Resource!.Metadata.Id.Should().Be("res-b");

        var ambiguousTiles = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context, layerId: 0, LayerValidationHelpers.ValidationProtocol.ProblemJson, AccessScope.Read);
        ambiguousTiles.IsValid.Should().BeFalse();
        ambiguousTiles.ErrorResult.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);

        var ambiguousDefault = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context, layerId: 0, AccessScope.Read);
        ambiguousDefault.IsValid.Should().BeFalse();
        ambiguousDefault.ErrorResult.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollectionWithAccessV2_TwoServicesWithLayerZero_ResolvesByStorageIdAndReturnsNotFoundOnZero()
    {
        var context = BuildTwoServiceLayerZeroContext();

        var storageA = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, "10", AccessScope.Read, ServiceProtocols.OgcFeatures, preferAdvertisedCollectionId: true);
        storageA.IsValid.Should().BeTrue();
        storageA.Resource!.Metadata.Id.Should().Be("res-a");

        var missing = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, "0", AccessScope.Read, ServiceProtocols.OgcFeatures, preferAdvertisedCollectionId: true);
        missing.IsValid.Should().BeFalse();
        missing.ErrorResult.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var snapshot = await context.RequestServices
            .GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(CancellationToken.None);
        var primaryByResource = LayerValidationHelpers.BuildPrimaryServiceMapByResourceV2(snapshot, ServiceProtocols.OData);
        primaryByResource.Should().ContainKeys("res-a", "res-b");
        primaryByResource["res-a"].Metadata.Id.Should().Be("svc-a");
        primaryByResource["res-b"].Metadata.Id.Should().Be("svc-b");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollectionWithAccessV2_DeletedOrDisabledStorageId_ReturnsNotFoundEvenWhenAnotherLayerHasThatIndex()
    {
        var context = BuildDeletedOrDisabledCollectionContext();

        // Disabled storage layer 1 must 404 rather than resolve public layer 4 (whose service index is 1).
        var disabled = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, "1", AccessScope.Read, ServiceProtocols.OgcFeatures, preferAdvertisedCollectionId: true);
        disabled.IsValid.Should().BeFalse();
        disabled.ErrorResult.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);

        // Deleted storage layer 2 must 404 rather than resolve public layer 4 (whose service index is 2).
        var deleted = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, "2", AccessScope.Read, ServiceProtocols.OgcFeatures, preferAdvertisedCollectionId: true);
        deleted.IsValid.Should().BeFalse();
        deleted.ErrorResult.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);

        // Storage layer 4 still resolves by its own advertised storage id.
        var active = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, "4", AccessScope.Read, ServiceProtocols.OgcFeatures, preferAdvertisedCollectionId: true);
        active.IsValid.Should().BeTrue();
        active.Resource!.Metadata.Id.Should().Be("res-new");
    }

    private static DefaultHttpContext BuildDeletedOrDisabledCollectionContext()
    {
        var publicPolicy = new AccessPolicy { AllowAnonymous = true };
        var privatePolicy = new AccessPolicy { AllowAnonymous = false };
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-private", "svc-private", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
            .AddService("svc-public", "svc-public", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
            .AddResource("res-disabled", "private_layer")
            .AddResource("res-new", "public_layer")
            .AddStorageBinding("bind-1", "res-disabled", "public.private_layer", storageLayerId: 1)
            .AddStorageBinding("bind-4", "res-new", "public.public_layer", storageLayerId: 4)
            .AddPublication("pub-disabled", "svc-private", "res-disabled", null, 0, "bind-1", null, MetadataV2LayerType.EsriFeatureLayer)
            .AddPublication("pub-public-1", "svc-public", "res-new", null, 1, "bind-4", null, MetadataV2LayerType.EsriFeatureLayer)
            .AddPublication("pub-public-2", "svc-public", "res-new", null, 2, "bind-4", null, MetadataV2LayerType.EsriFeatureLayer)
            .Build();
        graph = graph with
        {
            Services = [graph.Services[0] with { AccessPolicy = privatePolicy }, graph.Services[1] with { AccessPolicy = publicPolicy }],
            Resources =
            [
                graph.Resources[0] with
                {
                    AccessPolicy = privatePolicy,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired }
                },
                graph.Resources[1] with { AccessPolicy = publicPolicy },
            ],
            Publications =
            [
                graph.Publications[0] with { Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired } },
                graph.Publications[1],
                graph.Publications[2],
            ],
        };
        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        return new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task AdvertisedCollectionId_NumericServiceIndex_UsesStorageLayerIdAndResolvesUniquely()
    {
        var policy = new AccessPolicy { AllowAnonymous = true };
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
            .AddResource("res-a", "parcels_a")
            .AddResource("res-b", "roads_b")
            .AddStorageBinding("bind-1", "res-a", "public.parcels_a", storageLayerId: 1)
            .AddStorageBinding("bind-2", "res-b", "public.roads_b", storageLayerId: 2)
            .AddPublication("pub-0", "svc-a", "res-a", null, 0, "bind-1", null, MetadataV2LayerType.EsriFeatureLayer)
            .AddPublication("pub-1", "svc-a", "res-b", null, 1, "bind-2", null, MetadataV2LayerType.EsriFeatureLayer)
            .Build();
        graph = graph with
        {
            Services = graph.Services.Select(s => s with { AccessPolicy = policy }).ToArray(),
            Resources = graph.Resources.Select(r => r with { AccessPolicy = policy }).ToArray(),
        };
        var snapshot = new MetadataV2GraphSnapshot(graph, "\"ogc-advertised\"", DateTimeOffset.UtcNow);
        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        var firstAdvertised = LayerValidationHelpers.AdvertisedCollectionId(snapshot, graph.Publications[0], graph.Resources[0]);
        var secondAdvertised = LayerValidationHelpers.AdvertisedCollectionId(snapshot, graph.Publications[1], graph.Resources[1]);
        firstAdvertised.Should().Be("1");
        secondAdvertised.Should().Be("2");

        var resolvedFirst = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, firstAdvertised!, AccessScope.Read, ServiceProtocols.OgcFeatures, preferAdvertisedCollectionId: true);
        var resolvedSecond = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, secondAdvertised!, AccessScope.Read, ServiceProtocols.OgcFeatures, preferAdvertisedCollectionId: true);
        resolvedFirst.Resource!.Metadata.Id.Should().Be("res-a");
        resolvedSecond.Resource!.Metadata.Id.Should().Be("res-b");
    }

    private static DefaultHttpContext BuildTwoServiceLayerZeroContext()
    {
        var policy = new AccessPolicy { AllowAnonymous = true };
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures, ServiceProtocols.OData])
            .AddService("svc-b", "svc-b", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures, ServiceProtocols.OData])
            .AddResource("res-a", "parcels_a")
            .AddResource("res-b", "roads_b")
            .AddStorageBinding("bind-a", "res-a", "public.parcels_a", storageLayerId: 10)
            .AddStorageBinding("bind-b", "res-b", "public.roads_b", storageLayerId: 11)
            .AddPublication("pub-a-0", "svc-a", "res-a", null, 0, "bind-a", null, MetadataV2LayerType.EsriFeatureLayer)
            .AddPublication("pub-b-0", "svc-b", "res-b", null, 0, "bind-b", null, MetadataV2LayerType.EsriFeatureLayer)
            .Build();
        graph = graph with
        {
            Services = graph.Services.Select(s => s with { AccessPolicy = policy }).ToArray(),
            Resources = graph.Resources.Select(r => r with { AccessPolicy = policy }).ToArray(),
        };

        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        return new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_PublicationMatch_ReturnsTriple()
    {
        var (context, _) = BuildContext(allowAnonymous: true);

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 0);

        result.IsValid.Should().BeTrue();
        result.Publication.Should().NotBeNull();
        result.Publication!.LayerIndex.Should().Be(0);
        result.Resource.Should().NotBeNull();
        result.Service.Should().NotBeNull();
        result.ErrorResult.Should().BeNull();
        result.Snapshot.Should().NotBeNull();
        ValidatedMetadataSnapshot.Find(context, result.Resource!).Should().BeSameAs(result.Snapshot);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_MissingLayer_ReturnsNotFound()
    {
        var (context, _) = BuildContext(allowAnonymous: true);

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 999);

        result.IsValid.Should().BeFalse();
        result.Publication.Should().BeNull();
        result.ErrorResult.Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_DeniedAccess_ReturnsForbidden()
    {
        var (context, _) = BuildContext(allowAnonymous: false);

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 0);

        result.IsValid.Should().BeFalse();
        result.ErrorResult.Should().NotBeNull();
        context.Features.Get<ValidatedMetadataSnapshot>().Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_RequiredProtocolMismatch_ReturnsNotFound()
    {
        var (context, _) = BuildContext(allowAnonymous: true);

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 0,
            scope: AccessScope.Read,
            requiredProtocol: ServiceProtocols.ImageServer);

        result.IsValid.Should().BeFalse();
        result.ErrorResult.Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollectionWithAccessV2_PublicationMatch_ReturnsTriple()
    {
        var (context, _) = BuildContext(allowAnonymous: true);

        var result = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            collectionId: "test-collection");

        result.IsValid.Should().BeTrue();
        result.Publication.Should().NotBeNull();
        result.Resource.Should().NotBeNull();
        result.Snapshot.Should().NotBeNull();
        ValidatedMetadataSnapshot.Find(context, result.Resource!).Should().BeSameAs(result.Snapshot);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollectionWithAccessV2_MissingCollection_ReturnsNotFound()
    {
        var (context, _) = BuildContext(allowAnonymous: true);

        var result = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            collectionId: "does-not-exist");

        result.IsValid.Should().BeFalse();
        result.ErrorResult.Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_TenantScopedLayerHiddenFromUnauthenticatedDefaultTenant_ChallengesInsteadOfNotFound()
    {
        // The deployed pipeline gives a request without a valid credential the default
        // "public" tenant, which cannot see tenant-a's layer. The receipt candidate answered
        // 404 "Layer 10 not found" there.
        var context = BuildTenantScopedContext(requestTenant: "public", authenticatedTenant: null);

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 0,
            LayerValidationHelpers.ValidationProtocol.OData);

        result.IsValid.Should().BeFalse();
        result.Publication.Should().BeNull("a hidden layer's metadata must not reach the caller");
        await result.ErrorResult!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        context.Response.Headers.WWWAuthenticate.ToString().Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_TenantScopedLayerHiddenFromAuthenticatedOtherTenant_KeepsNotFound()
    {
        var context = BuildTenantScopedContext(requestTenant: "tenant-b", authenticatedTenant: "tenant-b");

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 0,
            LayerValidationHelpers.ValidationProtocol.OData);

        result.IsValid.Should().BeFalse();
        await result.ErrorResult!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound, "another tenant's principal keeps tenant concealment");
        context.Response.Headers.WWWAuthenticate.ToString().Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_TenantHiddenLayerWithoutRequiredProtocol_KeepsNotFoundWithoutChallenge()
    {
        var context = BuildTenantScopedContext(requestTenant: "public", authenticatedTenant: null);

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 0,
            LayerValidationHelpers.ValidationProtocol.OData,
            requiredProtocol: ServiceProtocols.ImageServer);

        result.IsValid.Should().BeFalse();
        await result.ErrorResult!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(
            StatusCodes.Status404NotFound,
            "authenticating cannot open a protocol the layer's service does not serve, so the layer is not disclosed");
        context.Response.Headers.WWWAuthenticate.ToString().Should().BeEmpty();
    }

    [Theory]
    [InlineData("query")]
    [InlineData("esri-header")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_TenantHiddenLayerWithPortalTokenTransport_ChallengesBearer(string transport)
    {
        var context = BuildTenantScopedContext(requestTenant: "public", authenticatedTenant: null);
        if (transport == "query")
        {
            context.Request.QueryString = new QueryString("?token=expired-portal-token");
        }
        else
        {
            context.Request.Headers["X-Esri-Authorization"] = "Bearer expired-portal-token";
        }

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 0,
            LayerValidationHelpers.ValidationProtocol.OData);

        await result.ErrorResult!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        context.Response.Headers.WWWAuthenticate.ToString().Should().Be(
            "Bearer",
            "the challenge names the credential family the caller attempted");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ResolveCanonicalWriteService_SecondaryPublication_ReturnsThePrimaryService()
    {
        var (context, graph) = BuildCanonicalContext();
        var secondary = graph.Publications.Single(publication => publication.Metadata.Id == "pub-secondary");

        var canonical = await LayerValidationHelpers.ResolveCanonicalWriteServiceAsync(
            context, new LayerValidationHelpers.CanonicalWriteSource(secondary, graph.Resources[0]), CancellationToken.None);

        canonical.Should().NotBeNull("a write through a secondary publication must also clear the canonical service");
        canonical!.Value.Service!.Metadata.Id.Should().Be("svc-primary");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ResolveCanonicalWriteService_PrimaryPublication_ReturnsNull()
    {
        var (context, graph) = BuildCanonicalContext();
        var primary = graph.Publications.Single(publication => publication.Metadata.Id == "pub-primary");

        var canonical = await LayerValidationHelpers.ResolveCanonicalWriteServiceAsync(
            context, new LayerValidationHelpers.CanonicalWriteSource(primary, graph.Resources[0]), CancellationToken.None);

        canonical.Should().BeNull("the canonical publication's own service check already covers it");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public async Task ResolveCanonicalWriteService_NoPrimaryPublication_ReturnsNull()
    {
        var (context, graph) = BuildContext(allowAnonymous: true);

        var canonical = await LayerValidationHelpers.ResolveCanonicalWriteServiceAsync(
            context, new LayerValidationHelpers.CanonicalWriteSource(graph.Publications[0], graph.Resources[0]), CancellationToken.None);

        canonical.Should().BeNull("a resource without a primary publication has no canonical service to enforce");
    }

    [Theory]
    [InlineData(null, "challenge")]
    [InlineData("reader", "forbidden")]
    [InlineData("editor", "allowed")]
    [InlineData("anonymous", "allowed")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.ApplyEdits)]
    public async Task EvaluateCanonicalServiceWriteAccess_UsesCanonicalPolicy(
        string? role, string expected)
    {
        var (context, graph) = BuildCanonicalContext(new AccessPolicy
        {
            AllowAnonymousWrite = role == "anonymous",
            AllowedWriteRoles = ["editor"]
        });
        if (role is not null and not "anonymous")
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "Test"));
        }

        var secondary = graph.Publications.Single(publication => publication.Metadata.Id == "pub-secondary");
        var decision = await LayerValidationHelpers.EvaluateCanonicalServiceWriteAccessAsync(
            context,
            (new LayerValidationHelpers.CanonicalWriteSource(secondary, graph.Resources[0]),
                Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Insert),
            CancellationToken.None);

        decision.IsAllowed.Should().Be(expected == "allowed");
        decision.RequiresAuthentication.Should().Be(expected == "challenge");
    }

    private static (HttpContext Context, MetadataV2Graph Graph) BuildCanonicalContext(AccessPolicy? canonicalPolicy = null)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-primary", "primary-service", protocols: [ServiceProtocols.OgcFeatures])
            .AddService("svc-secondary", "secondary-service", protocols: [ServiceProtocols.OgcFeatures])
            .AddResource("res-shared", "shared-resource")
            .AddPublication(
                "pub-primary",
                "svc-primary",
                "res-shared",
                layerIndex: 0,
                serviceLocalId: "shared",
                isPrimary: true)
            .AddPublication(
                "pub-secondary",
                "svc-secondary",
                "res-shared",
                layerIndex: 0,
                serviceLocalId: "shared")
            .Build();

        graph = graph with
        {
            Services = graph.Services.Select(service => service.Metadata.Id == "svc-primary"
                ? service with { AccessPolicy = canonicalPolicy }
                : service).ToImmutableArray()
        };

        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.User = new ClaimsPrincipal(new ClaimsIdentity());
        return (context, graph);
    }

    private static HttpContext BuildTenantScopedContext(string requestTenant, string? authenticatedTenant)
    {
        var (context, graph) = BuildContext(allowAnonymous: false);
        var resource = graph.Resources[0];
        graph = graph with { Resources = [resource with { Metadata = resource.Metadata with { Tenant = "tenant-a" } }] };

        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(requestTenant);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(context.RequestServices.GetRequiredService<IAccessPolicyEvaluator>());
        services.AddSingleton(tenant);
        context.RequestServices = services.BuildServiceProvider();
        context.Request.Path = "/odata/Features(0)";
        context.Response.Body = new MemoryStream();
        if (authenticatedTenant is not null)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", authenticatedTenant)], "PortalToken"));
        }

        return context;
    }

    private static (HttpContext Context, MetadataV2Graph Graph) BuildContext(bool allowAnonymous)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-test", "test-service", protocols: [ServiceProtocols.OgcFeatures])
            .AddResource("res-test", "test-resource")
            .AddPublication(
                "pub-test",
                "svc-test",
                "res-test",
                layerIndex: 0,
                serviceLocalId: "test-collection",
                publicationType: MetadataV2LayerType.OgcCollection)
            .Build();

        // Apply access policy to the resource.
        var resource = graph.Resources[0] with
        {
            AccessPolicy = new AccessPolicy { AllowAnonymous = allowAnonymous },
        };
        graph = graph with { Resources = [resource] };

        var graphProvider = new TestMetadataV2GraphProvider(graph);
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<AccessPolicy?>(),
                Arg.Any<AccessPolicy?>(),
                Arg.Any<AccessScope>())
            .Returns(call =>
            {
                var layerPolicy = call.ArgAt<AccessPolicy?>(1);
                var servicePolicy = call.ArgAt<AccessPolicy?>(2);
                if (layerPolicy?.AllowAnonymous == true || servicePolicy?.AllowAnonymous == true)
                {
                    return AccessDecision.Allowed();
                }
                var principal = call.ArgAt<ClaimsPrincipal>(0);
                return principal.Identity?.IsAuthenticated == true
                    ? AccessDecision.Allowed()
                    : AccessDecision.RequiresAuth();
            });

        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(evaluator);
        var serviceProvider = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = serviceProvider };
        context.User = new ClaimsPrincipal(new ClaimsIdentity());
        return (context, graph);
    }

}
