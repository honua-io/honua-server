// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Validation;

[Protocol(ProtocolNames.TestQuality)]
public sealed class LayerValidationHelpersStorageCollisionTests
{
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_SharedStorageIdAcrossProtocols_PrefersRequiredProtocolOverExactIndex()
    {
        var graph = BuildSharedStorageProtocolGraph();
        var context = BuildHttpContext(graph);

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 10,
            LayerValidationHelpers.ValidationProtocol.OData,
            AccessScope.Read,
            requiredProtocol: ServiceProtocols.OData);

        result.IsValid.Should().BeTrue();
        result.Service!.Metadata.Id.Should().Be("svc-odata");
        result.Publication!.Metadata.Id.Should().Be("pub-odata");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_SharedStorageIdWriteOperation_SelectsWritableResourceOverReadOnlyResource()
    {
        var graph = BuildSharedStorageWriteGraph();
        var context = BuildHttpContext(graph);

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 10,
            AuthorizationOperation.Update,
            AccessScope.Write,
            requiredProtocol: ServiceProtocols.OData);

        result.IsValid.Should().BeTrue();
        result.Resource!.Metadata.Id.Should().Be("res-writable");
    }

    [Theory]
    [InlineData("svc-open", null, "pub-exact")]
    [InlineData("svc-restricted", null, "pub-open")]
    [InlineData("svc-open", ServiceProtocols.OData, "pub-open")]
    [InlineData("svc-open", ServiceProtocols.Wms, "pub-exact")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerWithAccessV2_OneResourceAcrossPublications_PrefersReadableExactIndex(
        string exactServiceId, string? disabledProtocol, string expectedPublication)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-open", "open", protocols: [ServiceProtocols.OData])
            .AddService("svc-restricted", "restricted", protocols: [ServiceProtocols.OData])
            .AddResource("res", "parcels")
            .AddStorageBinding("bind", "res", "public.parcels", storageLayerId: 10)
            .AddPublication("pub-open", "svc-open", "res", null, 0, "bind", null, MetadataV2LayerType.ODataEntitySet)
            .AddPublication("pub-exact", exactServiceId, "res", null, 10, "bind", null, MetadataV2LayerType.ODataEntitySet)
            .Build();
        var context = BuildHttpContext(AllowAnonymousOnAllResources(graph) with
        {
            Services = graph.Services.Select(service => service with
            {
                AccessPolicy = new AccessPolicy { AllowAnonymous = service.Metadata.Id == "svc-open" },
            }).ToArray(),
            Publications = graph.Publications.Select(publication =>
                publication.Metadata.Id == "pub-exact" && disabledProtocol is not null
                    ? publication with { DisabledProtocols = [disabledProtocol] }
                    : publication).ToArray(),
        });

        var result = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId: 10,
            LayerValidationHelpers.ValidationProtocol.OData,
            AccessScope.Read,
            requiredProtocol: ServiceProtocols.OData);

        result.IsValid.Should().BeTrue();
        result.Publication!.Metadata.Id.Should().Be(expectedPublication);
    }

    private static MetadataV2Graph BuildSharedStorageProtocolGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-ogc", "ogc-only", protocols: [ServiceProtocols.OgcFeatures])
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData])
            .AddResource("res-ogc", "ogc-resource")
            .AddResource("res-odata", "odata-resource")
            .AddStorageBinding("bind-ogc", "res-ogc", "public.ogc", storageLayerId: 10)
            .AddStorageBinding("bind-odata", "res-odata", "public.odata", storageLayerId: 10)
            .AddPublication("pub-ogc", "svc-ogc", "res-ogc", null, 10, "bind-ogc", null, MetadataV2LayerType.OgcCollection)
            .AddPublication("pub-odata", "svc-odata", "res-odata", null, 0, "bind-odata", null, MetadataV2LayerType.ODataEntitySet)
            .Build();
        return AllowAnonymousOnAllResources(graph);
    }

    private static MetadataV2Graph BuildSharedStorageWriteGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData])
            .AddResource("res-readonly", "readonly-resource")
            .AddResource("res-writable", "writable-resource")
            .AddStorageBinding("bind-readonly", "res-readonly", "public.readonly", storageLayerId: 10)
            .AddStorageBinding("bind-writable", "res-writable", "public.writable", storageLayerId: 10)
            .AddPublication("pub-readonly", "svc-odata", "res-readonly", null, 10, "bind-readonly", null, MetadataV2LayerType.ODataEntitySet)
            .AddPublication("pub-writable", "svc-odata", "res-writable", null, 0, "bind-writable", null, MetadataV2LayerType.ODataEntitySet)
            .Build();
        return graph with
        {
            Resources = graph.Resources.Select(resource => resource.Metadata.Id == "res-readonly"
                ? resource with { AccessPolicy = new AccessPolicy { AllowAnonymous = true, AllowAnonymousWrite = false } }
                : resource with { AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowAnonymousWrite = true } }).ToArray(),
        };
    }

    private static MetadataV2Graph AllowAnonymousOnAllResources(MetadataV2Graph graph) => graph with
    {
        Resources = graph.Resources
            .Select(resource => resource with { AccessPolicy = new AccessPolicy { AllowAnonymous = true } })
            .ToArray(),
    };

    private static DefaultHttpContext BuildHttpContext(MetadataV2Graph graph)
    {
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessScope>())
            .Returns(call =>
            {
                var policy = call.ArgAt<AccessPolicy?>(1);
                var servicePolicy = call.ArgAt<AccessPolicy?>(2);
                var scope = call.ArgAt<AccessScope>(3);
                var allowed = scope == AccessScope.Write
                    ? policy?.AllowAnonymousWrite == true
                    : policy?.AllowAnonymous == true && servicePolicy?.AllowAnonymous != false;
                return allowed ? AccessDecision.Allowed() : AccessDecision.Forbidden("Denied");
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(evaluator);
        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity()),
        };
    }
}
