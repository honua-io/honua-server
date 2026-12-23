// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerNumericLayerAuthorizationTests
{
    private const int StorageLayerId = 7;

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ValidateLayerAsync_OpenFeaturePublication_AuthorizesTheRasterResource()
    {
        var graph = BuildCollidingGraph(
            featurePolicy: new AccessPolicy { AllowAnonymous = true },
            rasterPolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["imagery-reader"] });
        var resolver = CreateResolver(graph);

        var anonymousContext = CreateContext();
        var anonymous = await resolver.ValidateLayerAsync(
            StorageLayerId, anonymousContext, AuthorizationOperation.Query, CancellationToken.None);
        anonymous.ErrorResult.Should().NotBeNull();
        anonymous.PublicationId.Should().BeNull();
        await AssertGeoServicesErrorAsync(anonymousContext, anonymous.ErrorResult!, 499);

        var wrongRoleContext = CreateContext(new Claim(ClaimTypes.Role, "cartography-reader"));
        var wrongRole = await resolver.ValidateLayerAsync(
            StorageLayerId,
            wrongRoleContext,
            AuthorizationOperation.Query,
            CancellationToken.None);
        wrongRole.ErrorResult.Should().NotBeNull();
        wrongRole.PublicationId.Should().BeNull();
        await AssertGeoServicesErrorAsync(wrongRoleContext, wrongRole.ErrorResult!, StatusCodes.Status403Forbidden);

        var entitled = await resolver.ValidateLayerAsync(
            StorageLayerId,
            CreateContext(new Claim(ClaimTypes.Role, "imagery-reader")),
            AuthorizationOperation.Query,
            CancellationToken.None);
        entitled.ErrorResult.Should().BeNull();
        entitled.LayerId.Should().Be(StorageLayerId);
        entitled.PublicationId.Should().Be("pub-raster");
        entitled.ServiceId.Should().Be("svc-imagery");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ValidateLayerAsync_RestrictedFeaturePublication_DoesNotHideAnOpenRaster()
    {
        var graph = BuildCollidingGraph(
            featurePolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["cartography-reader"] },
            rasterPolicy: new AccessPolicy { AllowAnonymous = true });
        var resolver = CreateResolver(graph);

        var resolution = await resolver.ValidateLayerAsync(
            StorageLayerId, CreateContext(), AuthorizationOperation.Query, CancellationToken.None);

        resolution.ErrorResult.Should().BeNull();
        resolution.PublicationId.Should().Be("pub-raster");
        resolution.LayerId.Should().Be(StorageLayerId);
    }

    [UnitTheory]
    [InlineData("numeric", null, false)]
    [InlineData("numeric", "tenant-a", false)]
    [InlineData("numeric", "tenant-b", true)]
    [InlineData("default", null, false)]
    [InlineData("default", "tenant-a", false)]
    [InlineData("default", "tenant-b", true)]
    [InlineData("publication", null, false)]
    [InlineData("publication", "tenant-a", false)]
    [InlineData("publication", "tenant-b", true)]
    public async Task ResolveLayer_PublicationTenant_EnforcesVisibility(string route, string? tenant, bool allowed)
    {
        var graph = BuildCollidingGraph(new AccessPolicy { AllowAnonymous = true }, new AccessPolicy { AllowAnonymous = true });
        var snapshot = await graph.GetCurrentAsync();
        graph.SetGraph(snapshot.Graph with
        {
            Publications = snapshot.Graph.Publications.Select(p => p.Metadata.Id == "pub-raster"
                ? p with { Metadata = p.Metadata with { Tenant = "tenant-b" } }
                : p).ToArray()
        });
        var resolver = CreateResolver(graph);
        var context = CreateContext(tenant: tenant);
        var result = route switch
        {
            "numeric" => await resolver.ValidateLayerAsync(StorageLayerId, context, AuthorizationOperation.Query, CancellationToken.None),
            "default" => await resolver.ResolveFirstAccessibleLayerAsync("zzz-imagery", context, AuthorizationOperation.Query, CancellationToken.None),
            _ => await resolver.ValidatePublicationAsync("svc-imagery", "pub-raster", StorageLayerId, StorageLayerId,
                context, AuthorizationOperation.Query, CancellationToken.None)
        };
        if (allowed)
        {
            result.ErrorResult.Should().BeNull();
            result.PublicationId.Should().Be("pub-raster");
        }
        else
        {
            result.PublicationId.Should().BeNull();
            result.ErrorResult.Should().NotBeNull();
            await AssertGeoServicesErrorAsync(context, result.ErrorResult!, StatusCodes.Status404NotFound);
        }
    }

    [UnitTest]
    public async Task ValidateLayerAsync_HiddenPrimary_UsesVisiblePublication()
    {
        var graph = BuildCollidingGraph(new AccessPolicy { AllowAnonymous = true }, new AccessPolicy { AllowAnonymous = true });
        var snapshot = await graph.GetCurrentAsync();
        var hidden = snapshot.Graph.Publications.Single(p => p.Metadata.Id == "pub-raster") with { IsPrimary = true };
        hidden = hidden with { Metadata = hidden.Metadata with { Tenant = "tenant-b" } };
        var visible = hidden with
        {
            Metadata = hidden.Metadata with { Id = "visible-raster", Tenant = null },
            IsPrimary = false,
            LayerIndex = 8
        };
        graph.SetGraph(snapshot.Graph with { Publications = [snapshot.Graph.Publications[0], hidden, visible] });
        var result = await CreateResolver(graph).ValidateLayerAsync(StorageLayerId, CreateContext(tenant: "tenant-a"),
            AuthorizationOperation.Query, CancellationToken.None);
        result.ErrorResult.Should().BeNull();
        result.PublicationId.Should().Be("visible-raster");
    }

    [UnitTest]
    public async Task FindByStorageLayerId_BoundPublicationBecameTenantScoped_DoesNotRebind()
    {
        var graph = BuildCollidingGraph(new AccessPolicy { AllowAnonymous = true }, new AccessPolicy { AllowAnonymous = true });
        var context = CreateContext(tenant: "tenant-a");
        var resolution = await CreateResolver(graph).ValidateLayerAsync(StorageLayerId, context,
            AuthorizationOperation.Query, CancellationToken.None);
        ImageServerV2Lookups.RecordRouteBinding(context, resolution, AuthorizationOperation.Query);
        var snapshot = await graph.GetCurrentAsync();
        graph.SetGraph(snapshot.Graph with
        {
            Publications = snapshot.Graph.Publications.Select(p => p.Metadata.Id == "pub-raster"
                ? p with { Metadata = p.Metadata with { Tenant = "tenant-b" } }
                : p).ToArray()
        });
        var resolved = ImageServerV2Lookups.FindByStorageLayerId(await graph.GetCurrentAsync(), StorageLayerId, context);
        resolved.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("numeric")]
    [InlineData("default")]
    [InlineData("publication")]
    public async Task ResolveLayer_ImageServerDisabledOnTheLayer_IsNotFound(string route)
    {
        var graph = BuildCollidingGraph(new AccessPolicy { AllowAnonymous = true }, new AccessPolicy { AllowAnonymous = true });
        var snapshot = await graph.GetCurrentAsync();
        graph.SetGraph(snapshot.Graph with
        {
            Publications = [.. snapshot.Graph.Publications.Select(static layer => layer with { DisabledProtocols = [ServiceProtocols.ImageServer] })]
        });
        var resolver = CreateResolver(graph);
        var context = CreateContext();

        var result = route switch
        {
            "numeric" => await resolver.ValidateLayerAsync(StorageLayerId, context, AuthorizationOperation.Query, CancellationToken.None),
            "default" => await resolver.ResolveFirstAccessibleLayerAsync("zzz-imagery", context, AuthorizationOperation.Query, CancellationToken.None),
            _ => await resolver.ValidatePublicationAsync("svc-imagery", "pub-raster", StorageLayerId, StorageLayerId,
                context, AuthorizationOperation.Query, CancellationToken.None)
        };

        result.PublicationId.Should().BeNull();
        await AssertGeoServicesErrorAsync(context, result.ErrorResult!, StatusCodes.Status404NotFound);
        ImageServerV2Lookups.FindByPublicationId(await graph.GetCurrentAsync(), "pub-raster", context).Should().BeNull();
    }

    private static MetadataV2ImageServerLayerResolver CreateResolver(TestMetadataV2GraphProvider graph)
        => new(new ResourceValidator(graph), graph, Substitute.For<IRasterStore>());

    private static TestMetadataV2GraphProvider BuildCollidingGraph(AccessPolicy featurePolicy, AccessPolicy rasterPolicy)
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-features", "features", MetadataV2ObjectType.FeatureDataset, accessPolicy: featurePolicy)
            .AddStorageBinding("binding-features", "res-features", "features", storageLayerId: StorageLayerId)
            .AddService(
                "svc-features",
                "aaa-features",
                protocols: [ServiceProtocols.ImageServer, ServiceProtocols.FeatureServer])
            .AddPublication(
                "pub-features",
                "svc-features",
                "res-features",
                storageBindingId: "binding-features",
                layerIndex: StorageLayerId,
                publicationType: MetadataV2LayerType.EsriFeatureLayer,
                isPrimary: true)
            .AddResource("res-raster", "imagery", MetadataV2ObjectType.RasterDataset, accessPolicy: rasterPolicy)
            .AddStorageBinding("binding-raster", "res-raster", "rasters", storageLayerId: StorageLayerId)
            .AddService("svc-imagery", "zzz-imagery", protocols: [ServiceProtocols.ImageServer])
            .AddPublication(
                "pub-raster",
                "svc-imagery",
                "res-raster",
                storageBindingId: "binding-raster",
                layerIndex: StorageLayerId,
                publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();

    private static DefaultHttpContext CreateContext(Claim? role = null, string? tenant = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddValidationServices();
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenant);
        services.AddSingleton(tenantContext);
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            Response = { Body = new MemoryStream() }
        };
        context.Request.Path = "/rest/services/7/ImageServer";
        if (role is not null)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([role], authenticationType: "test"));
        }

        return context;
    }
}
